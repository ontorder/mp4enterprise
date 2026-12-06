using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine.Features.ExternalTools;

// The ports of the external-tools slice. The engine owns them; an adapter (FFmpeg today) implements them and normalizes
// the vendor's output into these records. Nothing here is a native fact about the file: every value is what one named
// build of one tool reported, and it is stored and shown as such.

/// <summary>
/// What was established about an executable before it was run on media: where it is, exactly which bytes it is, and what
/// it says about itself. <see cref="VersionLine"/> and <see cref="Configuration"/> are the tool's own words.
/// </summary>
public sealed record ToolIdentity(string Program, string Path, long Length, string Sha256, string VersionLine, string Version)
{
    public string? Configuration { get; init; }
    public IReadOnlyList<string> Libraries { get; init; } = [];
    /// <summary>What the adapter verified this build can do, in the adapter's own short terms.</summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];
}

/// <summary>
/// Whether a tool can be used. When <see cref="Identity"/> is null the tool is unavailable, <see cref="Reason"/> is a stable
/// code (tool-not-found, tool-identity-mismatch, tool-unrecognized, ...) and the actions that need it do not run.
/// </summary>
public sealed record ToolAvailability(string Role, string Path, ToolIdentity? Identity, string? Reason = null, string? Detail = null)
{
    public bool Available => Identity is not null;
}

/// <summary>How a tool process ended. Only <see cref="Exited"/> carries an exit code; every other value means it was stopped or never ran.</summary>
public enum ToolEnd
{
    /// <summary>The process ended by itself.</summary>
    Exited,
    /// <summary>The run exceeded its time allowance and was terminated.</summary>
    TimedOut,
    /// <summary>The process stayed alive without making progress for the stall allowance and was terminated.</summary>
    Stalled,
    /// <summary>The caller cancelled; the process was terminated.</summary>
    Cancelled,
    /// <summary>The process produced more output than the adapter accepts and was terminated.</summary>
    OutputLimit,
    /// <summary>The process could not be started or contained.</summary>
    StartFailed,
    /// <summary>
    /// The process ended by itself, but its output could not be read to the end because something it started still held
    /// the pipes. What was left behind was terminated. Whatever the exit code was, the output is not known to be complete.
    /// </summary>
    OutputIncomplete
}

/// <summary>
/// The record of one process run: exactly what was launched, how it ended and how much it wrote. <see cref="StderrKept"/>
/// holds the first lines only (bounded, made safe for display); <see cref="StderrLines"/> counts all of them.
/// An exit code of zero is one observation about the run, not a verdict about the media.
/// </summary>
public sealed record ToolRun(string Program, IReadOnlyList<string> Arguments, ToolEnd End, int? ExitCode, TimeSpan Elapsed)
{
    public long StdoutBytes { get; init; }
    public long StderrBytes { get; init; }
    public long StderrLines { get; init; }
    public IReadOnlyList<string> StderrKept { get; init; } = [];
    public string? Detail { get; init; }

    /// <summary>The process ended by itself with exit code zero.</summary>
    public bool ExitedZero => End == ToolEnd.Exited && ExitCode == 0;
    /// <summary>The exit code is a Windows exception status (access violation, stack overflow, ...), not a code the tool chose.</summary>
    public bool Crashed => End == ToolEnd.Exited && ExitCode is { } code && unchecked((uint)code) >= 0xC0000000;
}

/// <summary>One stream as the probe reports it. Null means the tool printed no value (or "N/A"); nothing is filled in.</summary>
public sealed record ProbeStream(int Index)
{
    /// <summary>The stream id as printed (for MP4 the track_ID, usually in hexadecimal such as "0x1").</summary>
    public string? Id { get; init; }
    public string? CodecType { get; init; }
    public string? CodecName { get; init; }
    public string? Profile { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string? PixelFormat { get; init; }
    public int? SampleRate { get; init; }
    public int? Channels { get; init; }
    public long? TimeBaseNumerator { get; init; }
    public long? TimeBaseDenominator { get; init; }
    public long? StartPts { get; init; }
    public long? DurationTs { get; init; }
    public long? Frames { get; init; }
}

/// <summary>Container-level values as the probe printed them.</summary>
public sealed record ProbeFormat(string? FormatName, int? Streams, string? StartTime, string? Duration);

/// <summary>One demuxed packet as the probe reports it. Null means the tool printed no value.</summary>
public readonly record struct ProbePacket(int StreamIndex, long? Pts, long? Dts, long? Duration, long? Size, long? Position,
    bool Key, bool Discard, bool Corrupt);

/// <summary>Receives probe records as the tool prints them. Nothing is buffered for the caller: a packet not kept here is gone.</summary>
public interface IProbeObserver
{
    void Stream(ProbeStream stream);
    void Format(ProbeFormat format);
    void Packet(in ProbePacket packet);
}

/// <summary>One probe run. With <see cref="Packets"/> false only stream and format records are requested.</summary>
public sealed record ProbeRequest(string Path, bool Packets, TimeSpan Timeout, TimeSpan StallTimeout, long MaxPackets);

/// <summary>
/// How a probe run went. <see cref="IgnoredLines"/> counts output the adapter did not understand and
/// <see cref="EndedInsideRecord"/> says that the output stopped before a record was closed. Either means the records that
/// were delivered are not known to be all the tool had to say, even when it exited with code zero.
/// </summary>
public sealed record ProbeOutcome(ToolRun Run, long Records, long IgnoredLines, bool PacketLimitReached)
{
    public bool EndedInsideRecord { get; init; }
}

/// <summary>
/// An executable behind a port. Nothing is known about it until <see cref="Identify"/> has run, and nothing else of the
/// port may be used before that or when the answer is "unavailable".
/// </summary>
public interface IExternalTool
{
    /// <summary>The program this is expected to be ("ffprobe", "ffmpeg").</summary>
    string Role { get; }
    string Path { get; }
    /// <summary>
    /// Establishes which build the executable is. Everything this needs (reading the file, asking the tool about itself)
    /// must fit in <paramref name="timeout"/>; a tool that does not answer in time is unavailable. The first answer is
    /// final: later calls return it without doing anything.
    /// </summary>
    ToolAvailability Identify(TimeSpan timeout, TimeSpan stallTimeout, CancellationToken token);
}

/// <summary>Adds versioned observations of an external demuxer. It never replaces a native fact.</summary>
public interface IProbeBackend : IExternalTool
{
    ProbeOutcome Probe(ProbeRequest request, IProbeObserver observer, CancellationToken token);
}

/// <summary>
/// One decode run of one stream. Without <see cref="StartSeconds"/> the whole stream is decoded. With it, decoding covers
/// <see cref="DurationSeconds"/> from that timestamp, which is a time in the stream's own timeline (the one the probe's
/// start and duration are in), not an offset from wherever the file happens to start.
/// </summary>
public sealed record DecodeRequest(string Path, int StreamIndex, TimeSpan Timeout, TimeSpan StallTimeout)
{
    public double? StartSeconds { get; init; }
    public double? DurationSeconds { get; init; }
}

public enum DecodeMessageKind
{
    /// <summary>The tool logged it at error level or worse.</summary>
    Error,
    /// <summary>The tool logged it at warning level.</summary>
    Warning,
    /// <summary>The tool said, at any level, that it concealed damage or output a frame it marked corrupt.</summary>
    Concealment
}

/// <summary>
/// Lines of the tool's log that share one wording once numbers are masked. <see cref="OutputSide"/> marks messages of the
/// discarding output stage: consequences of the decode, not independent evidence about the file.
/// </summary>
public sealed record DecodeMessage(DecodeMessageKind Kind, string Level, string Component, string Text, string Example, long Count, bool OutputSide);

/// <summary>
/// What one decode run reported. Counts are exact; <see cref="Messages"/> is bounded and <see cref="LinesNotListed"/> says
/// how many counted lines have no entry in it. <see cref="ReachedEnd"/> means the tool said it finished the requested range,
/// not that what it decoded was correct.
/// </summary>
public sealed record DecodeOutcome(ToolRun Run)
{
    public bool ReachedEnd { get; init; }
    public long? Frames { get; init; }
    public long? OutTimeMicroseconds { get; init; }
    public long Errors { get; init; }
    public long Warnings { get; init; }
    public long Concealment { get; init; }
    public long OutputSideLines { get; init; }
    public long OtherLines { get; init; }
    public IReadOnlyList<DecodeMessage> Messages { get; init; } = [];
    public long LinesNotListed { get; init; }

    /// <summary>The tool reported at least one output frame or a positive output time. Without that, nothing is known to have been decoded.</summary>
    public bool ProducedOutput => Frames is > 0 || OutTimeMicroseconds is > 0;
}

/// <summary>Decodes a stream and reports what the decoder said. It produces no pixels for the engine and no verdict.</summary>
public interface IDecodeBackend : IExternalTool
{
    /// <summary>Whether this build can decode the codec the probe named; null when the build did not say.</summary>
    bool? CanDecode(string codecName);
    DecodeOutcome Decode(DecodeRequest request, CancellationToken token);
}

/// <summary>
/// What the caller asks of external tools for one analysis, with the backends that will do it. A mode without its backend
/// is reported as a requested check that could not run; it is never silently dropped.
/// </summary>
public sealed record ExternalToolsPlan
{
    public ProbeMode Probe { get; init; }
    public DecodeMode Decode { get; init; }
    public IProbeBackend? Prober { get; init; }
    public IDecodeBackend? Decoder { get; init; }
    /// <summary>Sampled decoding: how many windows per track.</summary>
    public int SampleWindows { get; init; } = 5;
    /// <summary>Sampled decoding: the length of each window.</summary>
    public double SampleWindowSeconds { get; init; } = 2;
    /// <summary>Longest a single tool run may take; the analysis time budget also applies.</summary>
    public TimeSpan ToolTimeout { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>Longest a tool may stay alive without progress.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public bool Requested => Probe != ProbeMode.Off || Decode != DecodeMode.Off;

    public void Validate()
    {
        if (!Enum.IsDefined(Probe) || !Enum.IsDefined(Decode)) throw new ArgumentException("Unsupported probe or decode mode.");
        if (SampleWindows is < 1 or > 64 || !(SampleWindowSeconds is >= 0.1 and <= 600))
            throw new ArgumentException("Sample windows are outside their supported bounds.");
        if (ToolTimeout < TimeSpan.FromSeconds(1) || ToolTimeout > TimeSpan.FromDays(1) ||
            StallTimeout < TimeSpan.FromSeconds(1) || StallTimeout > TimeSpan.FromHours(1))
            throw new ArgumentException("Tool time limits are outside their supported bounds.");
    }
}
