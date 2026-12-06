using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Mp4Enterprise.Engine.Features.ExternalTools;

namespace Mp4Enterprise.Adapters.FFmpeg;

/// <summary>
/// Decodes one stream with ffmpeg into the null muxer and reports what the decoder logged. Decoding uses the tool's
/// defaults (error concealment on, no hardware acceleration requested); nothing is written anywhere. The log is read at
/// info level with level tags because FFmpeg announces concealment only there. A run that logs nothing has shown that
/// this build accepted the data, not that the data is intact.
/// </summary>
internal sealed class FfmpegDecodeBackend(FfmpegToolPath tool) : FfmpegBackend("ffmpeg", tool), IDecodeBackend
{
    public bool? CanDecode(string codecName) => Identified.DecodableCodecs?.Contains(codecName);

    public static IReadOnlyList<string> Arguments(DecodeRequest request)
    {
        List<string> arguments =
        [
            "-nostdin", "-hide_banner", "-nostats", "-loglevel", "level+info", "-max_error_rate", "1",
            "-f", "mov", "-protocol_whitelist", "file", "-ignore_editlist", "1"
        ];
        // The start is a timestamp of the stream, so the tool must not add the file's own start time to it.
        if (request.StartSeconds is { } start) arguments.AddRange(["-seek_timestamp", "1", "-ss", Seconds(start)]);
        if (request.DurationSeconds is { } duration) arguments.AddRange(["-t", Seconds(duration)]);
        arguments.AddRange(
        [
            "-i", "file:" + request.Path,
            "-map", "0:" + request.StreamIndex.ToString(CultureInfo.InvariantCulture),
            "-progress", "pipe:1",
            "-f", "null", "-"
        ]);
        return arguments;
    }

    public DecodeOutcome Decode(DecodeRequest request, CancellationToken token)
    {
        var identity = Identified.Availability.Identity!;
        if (request.StreamIndex < 0) throw new ArgumentOutOfRangeException(nameof(request));
        var reader = new DecodeOutputReader();
        var run = ToolProcess.Run(new ToolLaunch
        {
            Executable = identity.Path,
            Arguments = Arguments(request),
            Timeout = request.Timeout,
            StallTimeout = request.StallTimeout,
            MaxLineBytes = 2048,
            MaxStdoutBytes = 64L << 20,
            // At info level the log opens with a banner that repeats text stored in the file; the run record keeps what the tool complained about.
            KeepStderr = static line => FfmpegLogLine.Parse(line).Level is not ("info" or "verbose" or "debug" or "trace"),
            Environment = ToolIdentification.Environment
        }, reader, token);
        return reader.Outcome(run);
    }

    private static string Seconds(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}

/// <summary>
/// Follows a decode run: the key=value blocks ffmpeg writes to the progress pipe, and its log on stderr. Progress means
/// that the frame count or the output time moved; a block that repeats the previous numbers is a heartbeat, not progress.
/// </summary>
internal sealed class DecodeOutputReader : IToolOutput
{
    private const int MaxPatterns = 64;
    private readonly object sync = new();
    private readonly Dictionary<(DecodeMessageKind Kind, string Level, string Component, string Text, bool OutputSide), (string Example, long Count)> patterns = [];
    private long? frames, outTime;
    private bool ended;
    private long errors, warnings, concealment, outputSide, other, notListed;

    public bool StopRequested => false;

    public bool Stdout(ReadOnlySpan<byte> line)
    {
        var equals = line.IndexOf((byte)'=');
        if (equals <= 0) return false;
        var name = line[..equals];
        var value = line[(equals + 1)..].Trim((byte)' ');
        var moved = false;
        lock (sync)
        {
            if (name.SequenceEqual("frame"u8)) moved = Advance(ref frames, value);
            else if (name.SequenceEqual("out_time_us"u8)) moved = Advance(ref outTime, value);
            else if (name.SequenceEqual("progress"u8)) ended = value.SequenceEqual("end"u8);
        }
        return moved;
    }

    private static bool Advance(ref long? current, ReadOnlySpan<byte> value)
    {
        if (!Utf8Parser.TryParse(value, out long number, out var consumed) || consumed != value.Length) return false;
        var moved = current != number;
        current = number;
        return moved;
    }

    public void Stderr(string line)
    {
        var parsed = FfmpegLogLine.Parse(line);
        lock (sync)
        {
            DecodeMessageKind kind;
            if (parsed.IsConcealment) kind = DecodeMessageKind.Concealment;
            else if (parsed.Level is "error" or "fatal" or "panic") kind = DecodeMessageKind.Error;
            else if (parsed.Level == "warning") kind = DecodeMessageKind.Warning;
            else { other++; return; }

            if (parsed.OutputSide) outputSide++;
            else if (kind == DecodeMessageKind.Concealment) concealment++;
            else if (kind == DecodeMessageKind.Error) errors++;
            else warnings++;

            var key = (kind, parsed.Level, parsed.Component, parsed.Pattern, parsed.OutputSide);
            if (patterns.TryGetValue(key, out var entry)) patterns[key] = (entry.Example, entry.Count + 1);
            else if (patterns.Count < MaxPatterns) patterns[key] = (parsed.Message, 1);
            else notListed++;
        }
    }

    public DecodeOutcome Outcome(ToolRun run)
    {
        lock (sync)
        {
            return new DecodeOutcome(run)
            {
                ReachedEnd = ended,
                Frames = frames,
                OutTimeMicroseconds = outTime,
                Errors = errors,
                Warnings = warnings,
                Concealment = concealment,
                OutputSideLines = outputSide,
                OtherLines = other,
                LinesNotListed = notListed,
                Messages = patterns.OrderByDescending(p => p.Value.Count).ThenBy(p => p.Key.Text, StringComparer.Ordinal)
                    .Select(p => new DecodeMessage(p.Key.Kind, p.Key.Level, p.Key.Component, p.Key.Text, p.Value.Example, p.Value.Count, p.Key.OutputSide))
                    .ToArray()
            };
        }
    }
}

/// <summary>
/// One line of an FFmpeg log written with the "level" flag: "[component @ address] [level] message", where the component
/// part can be missing or doubled. <see cref="Pattern"/> is the message with numbers masked, so lines that differ only in
/// a position or a count group together.
/// </summary>
internal readonly record struct FfmpegLogLine(string Level, string Component, string Message, string Pattern, bool OutputSide, bool IsConcealment)
{
    private static readonly string[] Levels = ["quiet", "panic", "fatal", "error", "warning", "info", "verbose", "debug", "trace"];
    // Everything after the decoder: filters, encoders, output streams and the muxer.
    private static readonly string[] OutputComponents = ["null", "out#", "vost#", "aost#", "sost#", "dost#", "enc:", "mux", "vf#", "af#", "fc#"];

    public static FfmpegLogLine Parse(string line)
    {
        var level = "";
        var component = "";
        var outputSide = false;
        var rest = line.AsSpan();
        for (var groups = 0; groups < 4 && rest.Length > 2 && rest[0] == '['; groups++)
        {
            var close = rest.IndexOf(']');
            if (close < 0 || close > 200) break;
            var inside = rest[1..close];
            var isLevel = false;
            foreach (var candidate in Levels)
                if (inside.SequenceEqual(candidate)) { level = candidate; isLevel = true; break; }
            if (!isLevel)
            {
                var at = inside.IndexOf(" @ ");
                var name = (at < 0 ? inside : inside[..at]).ToString();
                if (component.Length == 0) component = name;
                foreach (var prefix in OutputComponents)
                    if (name.StartsWith(prefix, StringComparison.Ordinal)) outputSide = true;
            }
            rest = rest[(close + 1)..].TrimStart(' ');
            if (isLevel) break;
        }
        var message = rest.ToString().Trim();
        if (message.Length > 300) message = message[..300] + "...";
        var concealment = message.Contains("concealing", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("corrupt decoded frame", StringComparison.OrdinalIgnoreCase);
        return new FfmpegLogLine(level, component.Length == 0 ? "ffmpeg" : component, message, Mask(message), outputSide, concealment);
    }

    /// <summary>Replaces every run of digits (and hexadecimal numbers) with one '#'.</summary>
    private static string Mask(string message)
    {
        var builder = new StringBuilder(Math.Min(message.Length, 200));
        for (var i = 0; i < message.Length && builder.Length < 200; i++)
        {
            var c = message[i];
            if (!char.IsAsciiDigit(c)) { builder.Append(c); continue; }
            var hex = c == '0' && i + 1 < message.Length && message[i + 1] is 'x' or 'X';
            if (hex) i += 2;
            while (i < message.Length && (char.IsAsciiDigit(message[i]) || hex && char.IsAsciiHexDigit(message[i]))) i++;
            i--;
            builder.Append('#');
        }
        return builder.ToString();
    }
}
