using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Features.ExternalTools;
using Mp4Enterprise.Engine.Features.IndexSamples;

namespace Mp4Enterprise.Engine.Features.OpenMedia;

/// <summary>
/// What one analysis may consume and how deeply it looks. Every field has a bound, so a hostile or simply huge file
/// ends as a partial result that names the limit it hit, never as a hang or an out-of-memory failure.
/// </summary>
internal sealed record AnalysisOptions
{
    public static AnalysisOptions Default { get; } = new();

    public BitstreamMode Bitstream { get; init; } = BitstreamMode.Light;
    /// <summary>Wall-clock allowance for the whole analysis.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>Most source bytes the whole analysis may read.</summary>
    public long MaxReadBytes { get; init; } = long.MaxValue;
    /// <summary>Most bytes of analysis state (the sample index, per-sample observations) held in memory at once.</summary>
    public long MaxStateBytes { get; init; } = 1L << 30;
    /// <summary>A light bitstream scan charges each sample at most 8 KiB, so this bounds how many samples of a long track are visited.</summary>
    public long LightBytesPerTrack { get; init; } = 256L << 20;
    public IndexLimits Index { get; init; } = IndexLimits.Default;
    /// <summary>External probe and decode checks to run after the native analysis; null runs none.</summary>
    public ExternalToolsPlan? External { get; init; }
}

/// <summary>What the file looked like when it was opened. Details re-read bytes on demand, so a file that changed afterwards must be refused rather than described wrongly.</summary>
internal sealed record FileIdentity(string Path, long Length, DateTime LastWriteUtc)
{
    public static FileIdentity Capture(string path)
    {
        var info = new FileInfo(path);
        return new FileIdentity(info.FullName, info.Length, info.LastWriteTimeUtc);
    }

    /// <summary>Null while the file on disk is the one that was analysed; otherwise a stable reason code.</summary>
    public string? Verify()
    {
        try
        {
            var info = new FileInfo(Path);
            if (!info.Exists) return "source-missing";
            return info.Length == Length && info.LastWriteTimeUtc == LastWriteUtc ? null : "source-changed";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "source-unavailable";
        }
    }
}

internal enum StageEventKind : byte { Started, Progress, Finished }

/// <summary>A step of the analysis as the caller sees it, for status lines and the log. <see cref="Fraction"/> is 0..1 and only meaningful for <see cref="StageEventKind.Progress"/>.</summary>
internal sealed record StageEvent(string Stage, int Track, StageEventKind Kind, string Message, double Fraction = 0);
