using System.Buffers.Text;
using System.Text;
using Mp4Enterprise.Engine.Features.ExternalTools;

namespace Mp4Enterprise.Adapters.FFmpeg;

/// <summary>
/// Reads stream, format and packet records from ffprobe. The file is opened as ISO BMFF only, through the file protocol
/// only and with edit lists ignored, so the packets are the samples of the tables in file order of each track and no
/// reference inside the file can send the tool elsewhere. Output is requested in ffprobe's "default" writer, whose
/// sections are explicit and nest, and only for entries whose values the tool generates itself.
/// </summary>
internal sealed class FfprobeBackend(FfmpegToolPath tool) : FfmpegBackend("ffprobe", tool), IProbeBackend
{
    private const string StreamEntries =
        "stream=index,id,codec_type,codec_name,profile,width,height,pix_fmt,sample_rate,channels,time_base,start_pts,duration_ts,nb_frames" +
        ":format=format_name,nb_streams,start_time,duration";
    private const string PacketEntries = "packet=stream_index,pts,dts,duration,size,pos,flags";

    public static IReadOnlyList<string> Arguments(string path, bool packets) =>
    [
        "-hide_banner", "-v", "error",
        "-f", "mov", "-protocol_whitelist", "file", "-ignore_editlist", "1",
        "-show_entries", packets ? PacketEntries : StreamEntries,
        "-of", "default=nw=0:nk=0",
        "file:" + path
    ];

    public ProbeOutcome Probe(ProbeRequest request, IProbeObserver observer, CancellationToken token)
    {
        var identity = Identified.Availability.Identity!;
        var parser = new ProbeOutputParser(observer, request.Packets ? request.MaxPackets : 0);
        var run = ToolProcess.Run(new ToolLaunch
        {
            Executable = identity.Path,
            Arguments = Arguments(request.Path, request.Packets),
            Timeout = request.Timeout,
            StallTimeout = request.StallTimeout,
            MaxLineBytes = 1024,
            Environment = ToolIdentification.Environment
        }, parser, token);
        return new ProbeOutcome(run, parser.Records, parser.IgnoredLines, parser.PacketLimitReached) { EndedInsideRecord = parser.InsideRecord };
    }
}

/// <summary>
/// Turns ffprobe's "default" writer output into records, one line at a time and without keeping more than the record
/// being read. Only a STREAM, PACKET or FORMAT section at the top level is a record: the same section names nested in a
/// program or a stream group describe the same streams again and are skipped, as is every line that is not understood.
/// </summary>
internal sealed class ProbeOutputParser(IProbeObserver observer, long maxPackets) : IToolOutput
{
    private enum Section : byte { Other, Stream, Packet, Format }

    private const int MaxDepth = 16;
    private readonly Section[] open = new Section[MaxDepth];
    private int depth;
    private int overflow;
    private long packets;

    // The record being read. Fields a section does not print stay null.
    private int? index;
    private string? id, codecType, codecName, profile, pixelFormat, formatName, startTime, duration;
    private int? width, height, sampleRate, channels, streamCount;
    private long? timeBaseNumerator, timeBaseDenominator, startPts, durationTs, frames;
    private long? pts, dts, packetDuration, size, position;
    private bool key, discard, corrupt;

    public long Records { get; private set; }
    public long IgnoredLines { get; private set; }
    public bool PacketLimitReached { get; private set; }
    /// <summary>A section is still open: the output stopped before the record it was printing was complete.</summary>
    public bool InsideRecord => depth > 0 || overflow > 0;
    public bool StopRequested => PacketLimitReached;

    public void Stderr(string line) { }

    public bool Stdout(ReadOnlySpan<byte> line)
    {
        if (PacketLimitReached || line.Length == 0) return false;
        if (line[0] == (byte)'[' && line[^1] == (byte)']' && IsSectionName(line[1..^1])) return Tag(line[1..^1]);
        // The writer prints nothing outside a section, so anything there is not its output.
        if (depth == 0) { IgnoredLines++; return false; }
        if (depth != 1 || overflow > 0 || open[0] == Section.Other) return false;
        var equals = line.IndexOf((byte)'=');
        if (equals <= 0) { IgnoredLines++; return false; }
        Field(open[0], line[..equals], line[(equals + 1)..]);
        return false;
    }

    /// <summary>Section names are upper-case words such as STREAM or SIDE_DATA, with a leading slash when they close.</summary>
    private static bool IsSectionName(ReadOnlySpan<byte> name)
    {
        if (name.Length > 0 && name[0] == (byte)'/') name = name[1..];
        if (name.Length is 0 or > 64) return false;
        foreach (var c in name)
            if (c is not (>= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9' or (byte)'_')) return false;
        return true;
    }

    /// <summary>Opens or closes a section. Returns true when a record was completed, which is the tool's sign of progress.</summary>
    private bool Tag(ReadOnlySpan<byte> name)
    {
        if (name.Length > 0 && name[0] == (byte)'/')
        {
            if (overflow > 0) { overflow--; return false; }
            if (depth == 0) { IgnoredLines++; return false; }
            depth--;
            return depth == 0 && Emit(open[0]);
        }
        if (depth == MaxDepth) { overflow++; return false; }
        var section = depth > 0 ? Section.Other
            : name.SequenceEqual("PACKET"u8) ? Section.Packet
            : name.SequenceEqual("STREAM"u8) ? Section.Stream
            : name.SequenceEqual("FORMAT"u8) ? Section.Format : Section.Other;
        open[depth++] = section;
        if (depth == 1) Reset();
        return false;
    }

    private void Reset()
    {
        index = null;
        id = codecType = codecName = profile = pixelFormat = formatName = startTime = duration = null;
        width = height = sampleRate = channels = streamCount = null;
        timeBaseNumerator = timeBaseDenominator = startPts = durationTs = frames = null;
        pts = dts = packetDuration = size = position = null;
        key = discard = corrupt = false;
    }

    private void Field(Section section, ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        if (section == Section.Packet)
        {
            if (name.SequenceEqual("stream_index"u8)) index = Int(value);
            else if (name.SequenceEqual("pts"u8)) pts = Long(value);
            else if (name.SequenceEqual("dts"u8)) dts = Long(value);
            else if (name.SequenceEqual("duration"u8)) packetDuration = Long(value);
            else if (name.SequenceEqual("size"u8)) size = Long(value);
            else if (name.SequenceEqual("pos"u8)) position = Long(value);
            else if (name.SequenceEqual("flags"u8))
            {
                key = value.Length > 0 && value[0] == (byte)'K';
                discard = value.Length > 1 && value[1] == (byte)'D';
                corrupt = value.Length > 2 && value[2] == (byte)'C';
            }
        }
        else if (section == Section.Stream)
        {
            if (name.SequenceEqual("index"u8)) index = Int(value);
            else if (name.SequenceEqual("id"u8)) id = Text(value);
            else if (name.SequenceEqual("codec_type"u8)) codecType = Text(value);
            else if (name.SequenceEqual("codec_name"u8)) codecName = Text(value);
            else if (name.SequenceEqual("profile"u8)) profile = Text(value);
            else if (name.SequenceEqual("width"u8)) width = Int(value);
            else if (name.SequenceEqual("height"u8)) height = Int(value);
            else if (name.SequenceEqual("pix_fmt"u8)) pixelFormat = Text(value);
            else if (name.SequenceEqual("sample_rate"u8)) sampleRate = Int(value);
            else if (name.SequenceEqual("channels"u8)) channels = Int(value);
            else if (name.SequenceEqual("start_pts"u8)) startPts = Long(value);
            else if (name.SequenceEqual("duration_ts"u8)) durationTs = Long(value);
            else if (name.SequenceEqual("nb_frames"u8)) frames = Long(value);
            else if (name.SequenceEqual("time_base"u8))
            {
                var slash = value.IndexOf((byte)'/');
                if (slash > 0)
                {
                    timeBaseNumerator = Long(value[..slash]);
                    timeBaseDenominator = Long(value[(slash + 1)..]);
                }
            }
        }
        else
        {
            if (name.SequenceEqual("format_name"u8)) formatName = Text(value);
            else if (name.SequenceEqual("nb_streams"u8)) streamCount = Int(value);
            else if (name.SequenceEqual("start_time"u8)) startTime = Text(value);
            else if (name.SequenceEqual("duration"u8)) duration = Text(value);
        }
    }

    private bool Emit(Section section)
    {
        switch (section)
        {
            case Section.Packet:
                if (index is not { } stream) { IgnoredLines++; return false; }
                if (packets >= maxPackets) { PacketLimitReached = true; return false; }
                packets++;
                observer.Packet(new ProbePacket(stream, pts, dts, packetDuration, size, position, key, discard, corrupt));
                break;
            case Section.Stream:
                if (index is not { } number) { IgnoredLines++; return false; }
                observer.Stream(new ProbeStream(number)
                {
                    Id = id,
                    CodecType = codecType,
                    CodecName = codecName,
                    Profile = profile,
                    Width = width,
                    Height = height,
                    PixelFormat = pixelFormat,
                    SampleRate = sampleRate,
                    Channels = channels,
                    TimeBaseNumerator = timeBaseNumerator,
                    TimeBaseDenominator = timeBaseDenominator,
                    StartPts = startPts,
                    DurationTs = durationTs,
                    Frames = frames
                });
                break;
            case Section.Format:
                observer.Format(new ProbeFormat(formatName, streamCount, startTime, duration));
                break;
            default:
                return false;
        }
        Records++;
        return true;
    }

    /// <summary>A whole decimal number, or null for "N/A", an empty value or anything else: an unprinted value is never turned into a number.</summary>
    private static long? Long(ReadOnlySpan<byte> value) =>
        Utf8Parser.TryParse(value, out long number, out var consumed) && consumed == value.Length ? number : null;

    private static int? Int(ReadOnlySpan<byte> value) => Long(value) is { } number and >= int.MinValue and <= int.MaxValue ? (int)number : null;

    /// <summary>A short printable value, or null for "N/A" and empty values.</summary>
    private static string? Text(ReadOnlySpan<byte> value)
    {
        if (value.Length == 0 || value.SequenceEqual("N/A"u8)) return null;
        return ToolProcess.Clean(Encoding.UTF8.GetString(value), 128);
    }
}
