using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Features.IndexSamples;

/// <summary>
/// Where the samples of a track sit in time, from the sample tables and the edit list. Seconds are derived from tick
/// ratios and are meant for display and for thresholds; exact comparisons use the tick values in <see cref="TableStats"/>.
/// <see cref="PresentationStart"/> is null when it cannot be told (no samples, a zero timescale, a damaged edit list
/// or edits that never reach the media).
/// </summary>
internal sealed record TrackTimeline(
    int Track,
    bool HasSamples,
    double MediaStart,
    double MediaEnd,
    double MediaDuration,
    bool HasEdits,
    bool EditsUsable,
    UInt128 EditTicks,
    double? PresentationStart)
{
    public static TrackTimeline Build(TrackIndexResult result, uint movieTimeScale)
    {
        var track = result.Track;
        var stats = result.Stats;
        var scale = track.TimeScale;
        var edits = track.Edits;
        var hasEdits = edits is { Entries.Count: > 0 };
        var usable = hasEdits && !edits!.Incomplete && movieTimeScale > 0;

        UInt128 editTicks = 0;
        if (hasEdits)
            foreach (var entry in edits!.Entries) editTicks += entry.SegmentDuration;

        if (scale == 0 || stats.PlacedSamples == 0)
            return new TrackTimeline(track.Ordinal, false, 0, 0, 0, hasEdits, usable, editTicks, null);

        var mediaStart = (double)stats.MinCts / scale;
        var mediaEnd = (double)stats.MaxCtsEnd / scale;
        var mediaDuration = (double)stats.TotalDuration / scale;

        double? start = null;
        if (!hasEdits) start = mediaStart;
        else if (usable)
        {
            var leading = 0.0;
            foreach (var entry in edits!.Entries)
            {
                if (entry.IsEmpty)
                {
                    leading += (double)entry.SegmentDuration / movieTimeScale;
                    continue;
                }
                var lead = Math.Max(0, stats.MinCts - entry.MediaTime);
                start = leading + (double)lead / scale;
                break;
            }
        }
        return new TrackTimeline(track.Ordinal, true, mediaStart, mediaEnd, mediaDuration, hasEdits, usable, editTicks, start);
    }
}
