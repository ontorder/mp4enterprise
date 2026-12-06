using Mp4Enterprise.Engine.Features.ExternalTools;

namespace Mp4Enterprise.Adapters.FFmpeg;

/// <summary>
/// The FFmpeg implementation of the engine's probe and decode ports. Creating it reads and runs nothing: the engine
/// identifies each executable (hash, version banner, build configuration, decodable codecs) inside the analysis, under
/// the analysis's own time limits, and from then on the file is held open against modification until this is disposed.
/// An executable that cannot be identified is unavailable, with a reason, and is never run on media. Nothing is searched
/// for: only the paths given are used, and no FFmpeg binary ships with this application.
/// </summary>
public sealed class FfmpegTools : IDisposable
{
    private readonly FfprobeBackend? ffprobe;
    private readonly FfmpegDecodeBackend? ffmpeg;

    private FfmpegTools(FfmpegToolPath? ffprobe, FfmpegToolPath? ffmpeg)
    {
        this.ffprobe = ffprobe is null ? null : new FfprobeBackend(ffprobe);
        this.ffmpeg = ffmpeg is null ? null : new FfmpegDecodeBackend(ffmpeg);
    }

    public IProbeBackend? Prober => ffprobe;
    public IDecodeBackend? Decoder => ffmpeg;

    public static FfmpegTools Open(FfmpegToolPath? ffprobe, FfmpegToolPath? ffmpeg) => new(ffprobe, ffmpeg);

    public void Dispose()
    {
        ffprobe?.Dispose();
        ffmpeg?.Dispose();
    }
}

/// <summary>What both backends share: the configured path and the one identification of the executable behind it.</summary>
internal abstract class FfmpegBackend(string role, FfmpegToolPath tool) : IExternalTool, IDisposable
{
    private readonly object sync = new();
    private PinnedTool? pinned;

    public string Role => role;
    public string Path => tool.Path;

    public ToolAvailability Identify(TimeSpan timeout, TimeSpan stallTimeout, CancellationToken token)
    {
        lock (sync) return (pinned ??= ToolIdentification.Identify(role, tool, timeout, stallTimeout, token)).Availability;
    }

    /// <summary>The identified executable. A tool that was not identified, or turned out unavailable, is never run.</summary>
    protected PinnedTool Identified
    {
        get
        {
            lock (sync)
                return pinned is { Availability.Available: true } usable ? usable : throw new InvalidOperationException($"{role} has not been identified as a usable tool.");
        }
    }

    public void Dispose()
    {
        lock (sync) pinned?.Dispose();
    }
}
