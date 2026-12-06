using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mp4Enterprise.Engine.Features.ExternalTools;

namespace Mp4Enterprise.Adapters.FFmpeg;

/// <summary>Where a tool is and, optionally, the SHA-256 its bytes must have. A pinned hash that does not match makes the tool unavailable.</summary>
public sealed record FfmpegToolPath(string Path, string? ExpectedSha256 = null);

/// <summary>
/// An executable whose bytes were hashed and which is held open against modification for as long as it is used, so the
/// build that was identified is the build that runs. <see cref="DecodableCodecs"/> is null when the build did not list its codecs.
/// </summary>
internal sealed class PinnedTool(ToolAvailability availability, FileStream? hold, IReadOnlySet<string>? decodableCodecs) : IDisposable
{
    public ToolAvailability Availability { get; } = availability;
    public IReadOnlySet<string>? DecodableCodecs { get; } = decodableCodecs;
    public void Dispose() => hold?.Dispose();
}

/// <summary>
/// Establishes which build a configured executable is before it is trusted with a file: the bytes (SHA-256), the tool's
/// own version banner, its build configuration and library versions and, for ffmpeg, the codecs it can decode. A path
/// that is missing, is not the expected program or does not match its pinned hash yields an unavailable tool with a reason.
/// All of it happens within the time the caller allows: hashing and both queries share one allowance, and a tool that
/// does not answer inside it is unavailable.
/// </summary>
internal static partial class ToolIdentification
{
    private const long MaxExecutableBytes = 2L << 30;

    /// <summary>Variables that would make an FFmpeg tool write a report file or colour its log; removed or fixed for every run.</summary>
    public static IReadOnlyDictionary<string, string?> Environment { get; } = new Dictionary<string, string?>
    {
        ["FFREPORT"] = null,
        ["AV_LOG_FORCE_COLOR"] = null,
        ["AV_LOG_FORCE_NOCOLOR"] = "1"
    };

    [GeneratedRegex(@"^(?<program>[A-Za-z0-9_\-]{1,32}) version (?<version>\S{1,128})")]
    private static partial Regex Banner();

    [GeneratedRegex(@"^(?<name>lib[a-z0-9]{2,20})\s+(?<a>\d+)\.\s*(?<b>\d+)\.\s*(?<c>\d+)\s*/")]
    private static partial Regex Library();

    public static PinnedTool Identify(string role, FfmpegToolPath tool, TimeSpan timeout, TimeSpan stallTimeout, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        PinnedTool Unavailable(string reason, string? detail = null, FileStream? hold = null)
        {
            hold?.Dispose();
            return new PinnedTool(new ToolAvailability(role, tool.Path, null, reason, detail), null, null);
        }
        PinnedTool TooSlow(string what, FileStream? hold) => Unavailable("tool-timeout",
            $"{what} within the {timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s allowed for identifying the tool.", hold);

        if (token.IsCancellationRequested) return Unavailable("cancelled");

        if (string.IsNullOrWhiteSpace(tool.Path) || !Path.IsPathFullyQualified(tool.Path))
            return Unavailable("tool-path-invalid", "The path must be absolute.");
        var path = Path.GetFullPath(tool.Path);
        FileStream hold;
        try
        {
            hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Unavailable("tool-not-found");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Unavailable("tool-unreadable", ToolProcess.Clean(exception.Message));
        }

        string sha256;
        try
        {
            if (hold.Length > MaxExecutableBytes) return Unavailable("tool-unreadable", "The executable is larger than this adapter hashes.", hold);
            sha256 = Hash(hold, clock, timeout, token);
        }
        catch (OperationCanceledException) { return Unavailable("cancelled", null, hold); }
        catch (TimeoutException) { return TooSlow("The executable could not be read and hashed", hold); }
        catch (IOException exception) { return Unavailable("tool-unreadable", ToolProcess.Clean(exception.Message), hold); }

        if (tool.ExpectedSha256 is { } expected && !string.Equals(expected, sha256, StringComparison.OrdinalIgnoreCase))
            return Unavailable("tool-identity-mismatch", $"The executable's SHA-256 is {sha256}, not the pinned {expected.ToLowerInvariant()}.", hold);

        var version = new LineCollector(64);
        if (clock.Elapsed >= timeout) return TooSlow("The executable was not asked for its version", hold);
        var run = ToolProcess.Run(Launch(path, ["-version"], timeout - clock.Elapsed, stallTimeout), version, token);
        if (run.End == ToolEnd.Cancelled) return Unavailable("cancelled", null, hold);
        if (run.End is ToolEnd.TimedOut or ToolEnd.Stalled) return TooSlow($"'{Path.GetFileName(path)} -version' did not answer", hold);
        if (!run.ExitedZero)
            return Unavailable("tool-version-failed", $"'{Path.GetFileName(path)} -version' {Describe(run)}.", hold);
        var banner = version.Lines.Count > 0 ? Banner().Match(version.Lines[0]) : Match.Empty;
        if (!banner.Success || !string.Equals(banner.Groups["program"].Value, role, StringComparison.Ordinal))
            return Unavailable("tool-unrecognized",
                $"Its version banner does not identify it as {role}: \"{(version.Lines.Count > 0 ? version.Lines[0] : "")}\".", hold);

        var libraries = new List<string>();
        string? configuration = null;
        foreach (var line in version.Lines.Skip(1))
        {
            if (line.StartsWith("configuration:", StringComparison.Ordinal)) configuration ??= ToolProcess.Clean(line["configuration:".Length..].Trim(), 8192);
            else if (Library().Match(line) is { Success: true } library)
                libraries.Add($"{library.Groups["name"].Value} {library.Groups["a"].Value}.{library.Groups["b"].Value}.{library.Groups["c"].Value}");
        }

        IReadOnlySet<string>? codecs = null;
        var capabilities = new List<string>();
        if (role == "ffmpeg")
        {
            codecs = DecodableCodecs(path, timeout - clock.Elapsed, stallTimeout, token, out var cancelled);
            if (cancelled) return Unavailable("cancelled", null, hold);
            capabilities.Add(codecs is null ? "codec-list-unavailable" : "decodable-codecs:" + codecs.Count.ToString(CultureInfo.InvariantCulture));
        }
        var identity = new ToolIdentity(role, path, hold.Length, sha256, ToolProcess.Clean(version.Lines[0]), banner.Groups["version"].Value)
        {
            Configuration = configuration,
            Libraries = libraries,
            Capabilities = capabilities
        };
        return new PinnedTool(new ToolAvailability(role, path, identity), hold, codecs);
    }

    private static ToolLaunch Launch(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, TimeSpan stallTimeout) => new()
    {
        Executable = executable,
        Arguments = arguments,
        Timeout = timeout,
        StallTimeout = stallTimeout < timeout ? stallTimeout : timeout,
        MaxStdoutBytes = 4L << 20,
        MaxStderrBytes = 1L << 20,
        MaxLineBytes = 16 * 1024,
        Environment = Environment
    };

    /// <summary>The codec names this build lists with decoding support, or null when the list could not be read in the time that was left.</summary>
    private static HashSet<string>? DecodableCodecs(string path, TimeSpan timeout, TimeSpan stallTimeout, CancellationToken token, out bool cancelled)
    {
        cancelled = false;
        if (timeout <= TimeSpan.Zero) return null;
        var lines = new LineCollector(4096);
        var run = ToolProcess.Run(Launch(path, ["-hide_banner", "-codecs"], timeout, stallTimeout), lines, token);
        cancelled = run.End == ToolEnd.Cancelled;
        if (!run.ExitedZero) return null;
        var codecs = new HashSet<string>(StringComparer.Ordinal);
        var body = false;
        foreach (var line in lines.Lines)
        {
            // " DEV.LS h264   H.264 / AVC ..." after a line of dashes; the first flag is D when the codec can be decoded.
            if (!body) { body = line.TrimStart().StartsWith("---", StringComparison.Ordinal); continue; }
            var text = line.TrimStart();
            var space = text.IndexOf(' ');
            if (space != 6 || text[0] != 'D') continue;
            var rest = text[7..].TrimStart();
            var end = rest.IndexOf(' ');
            var name = end < 0 ? rest : rest[..end];
            if (name.Length is > 0 and <= 64) codecs.Add(name);
        }
        return body ? codecs : null;
    }

    private static string Hash(FileStream stream, Stopwatch clock, TimeSpan timeout, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            if (clock.Elapsed >= timeout) throw new TimeoutException();
            hash.AppendData(buffer, 0, read);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static string Describe(ToolRun run) => run.End switch
    {
        ToolEnd.Exited => $"exited with code {run.ExitCode?.ToString(CultureInfo.InvariantCulture)}",
        ToolEnd.StartFailed => "could not be started" + (run.Detail is { Length: > 0 } detail ? $" ({detail})" : ""),
        ToolEnd.TimedOut or ToolEnd.Stalled => "did not answer in time",
        ToolEnd.OutputLimit => "wrote more output than a version query may",
        ToolEnd.OutputIncomplete => "exited but left its output open",
        _ => "was cancelled"
    };

    /// <summary>Keeps the first stdout lines of a short query; any output counts as progress.</summary>
    private sealed class LineCollector(int max) : IToolOutput
    {
        public List<string> Lines { get; } = [];
        public bool StopRequested => false;

        public bool Stdout(ReadOnlySpan<byte> line)
        {
            if (Lines.Count < max) Lines.Add(ToolProcess.Clean(Encoding.UTF8.GetString(line), 8192));
            return true;
        }

        public void Stderr(string line) { }
    }
}
