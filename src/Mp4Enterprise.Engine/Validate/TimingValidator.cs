using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Validate;

/// <summary>
/// Judges the times of a movie: sample durations and composition offsets, edit lists, and whether the duration fields
/// of mvhd, tkhd and mdhd agree with each other and with the samples. Per-sample checks read the index; the rest read
/// the totals gathered while it was built, so they stay valid when the index is cut short by a cap.
/// </summary>
internal static class TimingValidator
{
    public const string Scope = "timing";
    private const int PollMask = 4096 - 1;
    private const uint HugeDelta = 1u << 31;
    private const int RingSize = 16;
    private const int MaxOffsetSeconds = 10;
    private const double StartInfoSeconds = 0.1;
    private const double StartWarningSeconds = 1.0;
    private const long ToleranceTicks = 2;
    // Muxers disagree about whether the delay at the start of a track belongs to its duration, by about a frame.
    private const uint RoundingDivisor = 10;
    private static readonly UInt128 TwoPow32 = (UInt128)1 << 32;

    public static IReadOnlyList<CoverageEntry> Run(ValidationContext context, FindingSink sink)
    {
        var coverage = new List<CoverageEntry>(context.Index.Tracks.Count + 1);
        foreach (var result in context.Index.Tracks) coverage.Add(ValidateTrack(context, result, sink));
        coverage.Add(ValidateMovie(context, sink));
        return coverage;
    }

    private static CoverageEntry ValidateTrack(ValidationContext context, TrackIndexResult result, FindingSink sink)
    {
        var track = result.Track;
        var ordinal = track.Ordinal;
        var indexed = result.Coverage;
        if (indexed.State == CoverageState.Skipped)
            return new CoverageEntry(ValidateStage.Name, ordinal, Scope, CoverageState.Skipped, indexed.Reason) { Detail = indexed.Detail };

        var timedMedia = track.IsVideo || track.IsAudio;
        var compareDurations = !context.Movie.IsFragmented && result.TotalsComplete;

        ReportTableFacts(result, timedMedia, sink);
        var cut = ScanSamples(context, result, timedMedia, sink);
        ReportEdits(context, result, sink);
        if (compareDurations) ReportDurations(context, result, sink);

        if (cut)
            return Partial(ordinal, context.Budget.ExhaustedReason ?? "time-budget", "The analysis budget ran out while the sample times were being checked.");
        if (indexed.State == CoverageState.Partial)
        {
            var left = result.TotalsComplete ? "" : " The duration comparisons were left out because the sample tables were not read to the end.";
            var scope = result.Index.Count == 0
                ? "No sample could be indexed, so only the table-level checks were made."
                : $"Checked the times of the {Fmt.Dec(result.Index.Count)} samples that were indexed.";
            return Partial(ordinal, indexed.Reason, $"{scope}{left} {indexed.Detail}".TrimEnd());
        }
        return CoverageEntry.Complete(ValidateStage.Name, ordinal, Scope);
    }

    private static CoverageEntry Partial(int track, string reason, string detail) =>
        new(ValidateStage.Name, track, Scope, CoverageState.Partial, reason) { Detail = detail };

    /// <summary>Checks that need only the totals read off stts and ctts.</summary>
    private static void ReportTableFacts(TrackIndexResult result, bool timedMedia, FindingSink sink)
    {
        var track = result.Track;
        var stats = result.Stats;
        var scale = track.TimeScale;

        if (timedMedia && stats.SttsAppliedMaxDelta >= HugeDelta && track.Tables.Stts is { } stts)
            sink.Report(TimeRules.HugeDelta, EntityKey.Box(stts.BoxIndex),
                $"A sample of the {track.Name} lasts {Fmt.Dec(stats.SttsAppliedMaxDelta)} ticks ({Fmt.Seconds(stats.SttsAppliedMaxDelta, scale)}); a value that large is a corrupt entry, not a frame duration.",
                evidence: [new("max-delta", Fmt.Dec(stats.SttsAppliedMaxDelta)), new("time-scale", Fmt.Dec(scale))]);

        // Only the offsets of samples the track has are judged; surplus ctts entries are reported by the count mismatch alone.
        if (stats.CttsAppliedWrappedSamples > 0 && track.Tables.Ctts is { } wrapped)
            sink.Report(TimeRules.CttsV0Signed, EntityKey.Box(wrapped.BoxIndex),
                $"{Fmt.Dec(stats.CttsAppliedWrappedSamples)} samples of this version 0 composition offset table have an offset of 2^31 or more; they were read as negative numbers (the smallest is {Fmt.Dec(stats.CttsAppliedMin)} ticks, {Fmt.Seconds(stats.CttsAppliedMin, scale)}).",
                evidence: [new("wrapped-samples", Fmt.Dec(stats.CttsAppliedWrappedSamples)), new("smallest-offset", Fmt.Dec(stats.CttsAppliedMin))]);

        if (stats.CttsVersion >= 1 && stats.CttsAppliedNegativeSamples > 0 && track.Tables.Ctts is { } negative)
            sink.Report(TimeRules.NegativeCompositionOffset, EntityKey.Box(negative.BoxIndex),
                $"{Fmt.Dec(stats.CttsAppliedNegativeSamples)} samples have a negative composition offset, down to {Fmt.Dec(stats.CttsAppliedMin)} ticks ({Fmt.Seconds(stats.CttsAppliedMin, scale)}).",
                evidence: [new("negative-samples", Fmt.Dec(stats.CttsAppliedNegativeSamples)), new("smallest-offset", Fmt.Dec(stats.CttsAppliedMin))]);
    }

    /// <summary>The per-sample checks. True when the analysis budget cut the scan short.</summary>
    private static bool ScanSamples(ValidationContext context, TrackIndexResult result, bool timedMedia, FindingSink sink)
    {
        var index = result.Index;
        var stats = result.Stats;
        var count = index.Count;
        if (count == 0 || !timedMedia) return false;

        var track = result.Track;
        var scale = track.TimeScale;
        // The last sample is exempt because many muxers leave its duration at 0, and samples stts does not reach only carry the 0 that was filled in.
        var zeroLimit = (int)Math.Min((ulong)(count - 1), stats.TimedSamples);
        var checkZero = stats.ZeroDurationSamples > 0 && zeroLimit > 0;
        var largeLimit = (long)MaxOffsetSeconds * scale;
        var checkLarge = stats.HasCompositionOffsets && scale > 0 && Math.Max(Math.Abs((long)stats.CompositionMin), Math.Abs((long)stats.CompositionMax)) > largeLimit;
        // With one constant offset, equal composition times can only come from equal decoding times, which the zero-duration rule covers.
        var checkDuplicate = stats.HasCompositionOffsets && stats.CompositionMin != stats.CompositionMax;
        if (!checkZero && !checkLarge && !checkDuplicate) return false;

        Span<long> ringCts = stackalloc long[RingSize];
        Span<long> ringDts = stackalloc long[RingSize];
        Span<int> ringSample = stackalloc int[RingSize];
        var ringCount = 0;
        var ringNext = 0;
        var budget = context.Budget;
        var ordinal = track.Ordinal;

        for (var i = 0; i < count; i++)
        {
            if ((i & PollMask) == 0 && budget.ShouldStop()) return true;
            var dts = index.Dts(i);

            if (checkZero && i < zeroLimit && index.Duration(i) == 0)
            {
                var subject = EntityKey.Sample(ordinal, i + 1);
                if (sink.Hit(TimeRules.ZeroDelta, subject))
                    sink.Example(TimeRules.ZeroDelta, subject,
                        $"Sample {Fmt.Dec(i + 1)} (at {Fmt.Clock(dts, scale)}) has a duration of 0, so the next sample has the same decoding time.",
                        index.Offset(i));
            }

            var offset = index.CompositionOffset(i);
            if (checkLarge && Math.Abs((long)offset) > largeLimit)
            {
                var subject = EntityKey.Sample(ordinal, i + 1);
                if (sink.Hit(TimeRules.CttsLarge, subject))
                    sink.Example(TimeRules.CttsLarge, subject,
                        $"Sample {Fmt.Dec(i + 1)} (decoded at {Fmt.Clock(dts, scale)}) has a composition offset of {Fmt.Dec(offset)} ticks ({Fmt.Seconds(offset, scale)}), so it would be presented that much away from where it is decoded.",
                        index.Offset(i), evidence: [new("composition-offset", Fmt.Dec(offset))]);
            }

            if (!checkDuplicate) continue;
            var cts = dts + offset;
            for (var k = 0; k < ringCount; k++)
            {
                if (ringCts[k] != cts || ringDts[k] == dts) continue;
                var subject = EntityKey.Sample(ordinal, i + 1);
                if (sink.Hit(TimeRules.DuplicatePts, subject))
                    sink.Example(TimeRules.DuplicatePts, subject,
                        $"Sample {Fmt.Dec(i + 1)} is presented at {Fmt.Clock(cts, scale)}, the same time as sample {Fmt.Dec(ringSample[k] + 1)}, which is decoded at a different time ({Fmt.Clock(ringDts[k], scale)} against {Fmt.Clock(dts, scale)}).",
                        index.Offset(i));
                break;
            }
            ringCts[ringNext] = cts;
            ringDts[ringNext] = dts;
            ringSample[ringNext] = i;
            ringNext = (ringNext + 1) & (RingSize - 1);
            if (ringCount < RingSize) ringCount++;
        }
        return false;
    }

    private static void ReportEdits(ValidationContext context, TrackIndexResult result, FindingSink sink)
    {
        var track = result.Track;
        var edits = track.Edits;
        if (edits is null || edits.Entries.Count == 0) return;

        var elst = context.Tree[edits.BoxIndex];
        var subject = EntityKey.Box(edits.BoxIndex);
        var entrySize = edits.Version == 1 ? 20 : 12;
        var mediaTimeAt = edits.Version == 1 ? 8 : 4;
        var stats = result.Stats;
        var scale = track.TimeScale;
        // MaxCtsEnd only describes the whole track when every sample was indexed, fragment runs included.
        var canTellEnd = result.Coverage.State == CoverageState.Complete && stats.PlacedSamples > 0 && scale > 0;

        for (var i = 0; i < edits.Entries.Count; i++)
        {
            var entry = edits.Entries[i];
            var number = Fmt.Dec(i + 1);
            var entryAt = elst.PayloadOffset + 8 + (long)i * entrySize;

            if (entry.MediaTime < -1)
            {
                sink.Report(TimeRules.EditMediaTimeNegative, subject,
                    $"Edit {number} of the {track.Name} has a media time of {Fmt.Dec(entry.MediaTime)}; only -1 (an empty edit) is defined for a negative value.",
                    entryAt + mediaTimeAt, fieldPath: "elst.entries.media_time", evidence: [new("media-time", Fmt.Dec(entry.MediaTime))]);
                continue;
            }
            if (entry.IsEmpty) continue;

            if (canTellEnd && entry.MediaTime >= stats.MaxCtsEnd)
                sink.Report(TimeRules.EditMediaBeyondEnd, subject,
                    $"Edit {number} of the {track.Name} starts at media time {Fmt.Dec(entry.MediaTime)} ({Fmt.Seconds(entry.MediaTime, scale)}), but the samples of the track end at {Fmt.Dec(stats.MaxCtsEnd)} ({Fmt.Seconds(stats.MaxCtsEnd, scale)}), so it presents no media.",
                    entryAt + mediaTimeAt, fieldPath: "elst.entries.media_time",
                    evidence: [new("media-time", Fmt.Dec(entry.MediaTime)), new("media-end", Fmt.Dec(stats.MaxCtsEnd))]);

            if (entry.RateInteger != 1 || entry.RateFraction != 0)
                sink.Report(TimeRules.EditNonUnitRate, subject,
                    entry.RateInteger == 0 && entry.RateFraction == 0
                        ? $"Edit {number} of the {track.Name} has a media rate of 0: it holds one moment of the media still for its whole duration."
                        : $"Edit {number} of the {track.Name} plays the media at a rate of {Fmt.Num(entry.Rate, "0.####")} instead of 1.",
                    entryAt + (edits.Version == 1 ? 16 : 8), fieldPath: "elst.entries.media_rate",
                    evidence: [new("rate", Fmt.Num(entry.Rate, "0.####"))]);
        }
    }

    /// <summary>mdhd against the sum of stts, and tkhd against the edits (or the samples when there are none).</summary>
    private static void ReportDurations(ValidationContext context, TrackIndexResult result, FindingSink sink)
    {
        var track = result.Track;
        var stats = result.Stats;
        var tree = context.Tree;

        // Durations are compared with what the track's own samples add up to; stts entries beyond its samples are reported by
        // the index (table.stts-count-mismatch) and are not media.
        if (track.Media is { TimeScale: > 0 } media && stats.HasStts && stats.SttsAppliedSamples > 0)
        {
            var scale = media.TimeScale;
            var sum = stats.SttsAppliedDuration;
            var at = DurationOffset(tree, media.BoxIndex, 16, 24, media.Version);
            if (media.Duration == 0 || media.DurationUnknown)
            {
                if (sum > 0)
                    sink.Report(TimeRules.DurationMdhdVsStts, EntityKey.Box(media.BoxIndex),
                        $"The media duration in mdhd of the {track.Name} is {(media.Duration == 0 ? "0" : "all ones")}, which means unknown, while its samples last {Fmt.Seconds128(sum, scale)}. Players work the length out from the samples.",
                        at, Severity.Info, "mdhd.duration", [new("mdhd-duration", Fmt.Dec(media.Duration)), new("stts-duration", Fmt.Dec128(sum))]);
            }
            else
            {
                var declared = (UInt128)media.Duration;
                var samples = (UInt128)stats.SttsAppliedSamples;
                var average = (sum + samples - 1) / samples;
                var tolerance = UInt128.Max((UInt128)ToleranceTicks, average);
                var difference = declared > sum ? declared - sum : sum - declared;
                if (difference > tolerance)
                {
                    sink.Report(TimeRules.DurationMdhdVsStts, EntityKey.Box(media.BoxIndex),
                        $"The media duration in mdhd of the {track.Name} is {Fmt.Dec(media.Duration)} ticks ({Fmt.Seconds128(declared, scale)}), but the sample durations in stts add up to {Fmt.Dec128(sum)} ticks ({Fmt.Seconds128(sum, scale)}); they differ by {Fmt.Seconds128(difference, scale)}.{OverflowHint(sum, difference)}",
                        at, fieldPath: "mdhd.duration", evidence: [new("mdhd-duration", Fmt.Dec(media.Duration)), new("stts-duration", Fmt.Dec128(sum))]);
                }
            }
        }

        CompareTrackDuration(context, result, sink);
    }

    private static void CompareTrackDuration(ValidationContext context, TrackIndexResult result, FindingSink sink)
    {
        var track = result.Track;
        var stats = result.Stats;
        var movieScale = context.Movie.TimeScale;
        if (track.Header is not { } header || movieScale == 0) return;

        var timeline = context.Index.TimelineOf(track.Ordinal);
        UInt128 expected, tolerance;
        string basis;
        if (timeline is { HasEdits: true })
        {
            if (!timeline.EditsUsable) return;
            expected = timeline.EditTicks;
            tolerance = (UInt128)ToleranceTicks;
            basis = "its edits add up to";
        }
        else
        {
            var mediaScale = track.TimeScale;
            if (mediaScale == 0 || !stats.HasStts || stats.SttsAppliedSamples == 0) return;
            var samples = (UInt128)stats.SttsAppliedSamples;
            var average = (stats.SttsAppliedDuration + samples - 1) / samples;
            if (!TryRescale(stats.SttsAppliedDuration, movieScale, mediaScale, out expected)) return;
            if (!TryRescale(average, movieScale, mediaScale, out var oneSample)) return;
            tolerance = UInt128.Max((UInt128)ToleranceTicks, oneSample + 1);
            basis = "its sample durations convert to";
        }

        var at = DurationOffset(context.Tree, header.BoxIndex, 20, 28, header.Version);
        var unknown = header.Duration == 0 || header.Duration == (header.Version == 1 ? ulong.MaxValue : uint.MaxValue);
        if (unknown)
        {
            if (expected > 0)
                sink.Report(TimeRules.DurationTkhdVsEdits, EntityKey.Box(header.BoxIndex),
                    $"The track duration in tkhd of the {track.Name} is {(header.Duration == 0 ? "0" : "all ones")}, which means unknown, while {basis} {Fmt.Seconds128(expected, movieScale)}.",
                    at, Severity.Info, "tkhd.duration", [new("tkhd-duration", Fmt.Dec(header.Duration)), new("expected", Fmt.Dec128(expected))]);
            return;
        }

        var declared = (UInt128)header.Duration;
        var difference = declared > expected ? declared - expected : expected - declared;
        if (difference <= tolerance) return;
        // Keep small muxer discrepancies visible without treating them as proof of broken sample timing.
        var severity = difference <= movieScale / RoundingDivisor ? Severity.Info : Severity.Warning;
        sink.Report(TimeRules.DurationTkhdVsEdits, EntityKey.Box(header.BoxIndex),
            $"The track duration in tkhd of the {track.Name} is {Fmt.Dec(header.Duration)} ticks ({Fmt.Seconds128(declared, movieScale)}), but {basis} {Fmt.Dec128(expected)} ticks ({Fmt.Seconds128(expected, movieScale)}) in the movie timescale.{OverflowHint(expected, difference)}",
            at, severity, "tkhd.duration", [new("tkhd-duration", Fmt.Dec(header.Duration)), new("expected", Fmt.Dec128(expected))]);
    }

    /// <summary>A duration that lost a multiple of 2^32 was most likely a 64-bit value written into a 32-bit field.</summary>
    private static string OverflowHint(UInt128 expected, UInt128 difference) =>
        expected >= TwoPow32 && difference % TwoPow32 == 0
            ? " The difference is a multiple of 2^32, which points to a 64-bit duration stored in 32 bits."
            : "";

    /// <summary>Relations between tracks: the movie duration against the longest track, and where audio and video start.</summary>
    private static CoverageEntry ValidateMovie(ValidationContext context, FindingSink sink)
    {
        if (context.Movie.IsFragmented)
        {
            // Not a gap in the inspection: these fields do not describe the fragments, so there is nothing to compare.
            ReportAvStart(context, sink);
            return new CoverageEntry(ValidateStage.Name, 0, Scope, CoverageState.Skipped, "fragmented", false)
            {
                Detail = "The duration fields of a fragmented movie legitimately hold 0 or only the part in moov, so the movie, track and media durations were not compared; the fragment durations are checked against mehd instead. Where audio and video start was compared."
            };
        }

        CompareMovieDuration(context, sink);
        ReportAvStart(context, sink);
        return CoverageEntry.Complete(ValidateStage.Name, 0, Scope);
    }

    private static void CompareMovieDuration(ValidationContext context, FindingSink sink)
    {
        var movie = context.Movie;
        if (movie.Header is not { } mvhd) return;

        ulong longest = 0;
        foreach (var track in movie.Tracks)
        {
            if (track.Header is not { } header) continue;
            if (header.Duration == 0 || header.Duration == (header.Version == 1 ? ulong.MaxValue : uint.MaxValue)) continue;
            longest = Math.Max(longest, header.Duration);
        }
        if (longest == 0) return;

        var at = DurationOffset(context.Tree, mvhd.BoxIndex, 16, 24, mvhd.Version);
        var scale = mvhd.TimeScale;
        var unknown = mvhd.Duration == 0 || mvhd.Duration == (mvhd.Version == 1 ? ulong.MaxValue : uint.MaxValue);
        if (unknown)
        {
            sink.Report(TimeRules.DurationMvhdVsTracks, EntityKey.Box(mvhd.BoxIndex),
                $"The movie duration in mvhd is {(mvhd.Duration == 0 ? "0" : "all ones")}, which means unknown, while the longest track lasts {Fmt.Seconds128(longest, scale)}.",
                at, fieldPath: "mvhd.duration", evidence: [new("mvhd-duration", Fmt.Dec(mvhd.Duration)), new("longest-track", Fmt.Dec(longest))]);
            return;
        }

        var difference = mvhd.Duration > longest ? mvhd.Duration - longest : longest - mvhd.Duration;
        if (difference <= (ulong)ToleranceTicks) return;
        sink.Report(TimeRules.DurationMvhdVsTracks, EntityKey.Box(mvhd.BoxIndex),
            $"The movie duration in mvhd is {Fmt.Dec(mvhd.Duration)} ticks ({Fmt.Seconds128(mvhd.Duration, scale)}), but the longest track lasts {Fmt.Dec(longest)} ticks ({Fmt.Seconds128(longest, scale)}).",
            at, fieldPath: "mvhd.duration", evidence: [new("mvhd-duration", Fmt.Dec(mvhd.Duration)), new("longest-track", Fmt.Dec(longest))]);
    }

    private static void ReportAvStart(ValidationContext context, FindingSink sink)
    {
        double? video = null, audio = null;
        foreach (var track in context.Movie.Tracks)
        {
            if (track.Header is { Enabled: false }) continue;
            var result = context.Index.ForTrack(track.Ordinal);
            var start = context.Index.TimelineOf(track.Ordinal)?.PresentationStart;
            if (result is null || start is null || result.Coverage.State != CoverageState.Complete) continue;
            if (track.IsVideo) video ??= start;
            else if (track.IsAudio) audio ??= start;
        }
        if (video is not { } v || audio is not { } a) return;

        var difference = a - v;
        var size = Math.Abs(difference);
        if (size < StartInfoSeconds) return;
        var severity = size >= StartWarningSeconds ? Severity.Warning : Severity.Info;
        var text = Fmt.Num(size);
        sink.Report(TimeRules.AvStartOffset, EntityKey.File,
            $"Once the edit lists are applied, the first audio sample is presented {text} s {(difference > 0 ? "after" : "before")} the first video frame (audio at {Fmt.Num(a)} s, video at {Fmt.Num(v)} s).",
            severity: severity,
            evidence: [new("audio-start", Fmt.Num(a, "0.######")), new("video-start", Fmt.Num(v, "0.######"))]);
    }

    private static long? DurationOffset(BoxTree tree, int boxIndex, int version0, int version1, byte version) =>
        boxIndex < 0 ? null : tree[boxIndex].PayloadOffset + (version == 1 ? version1 : version0);

    /// <summary>ticks × to / from, rounded to nearest; false when the product does not fit.</summary>
    private static bool TryRescale(UInt128 ticks, uint to, uint from, out UInt128 result)
    {
        result = 0;
        if (from == 0 || to == 0) return false;
        if (ticks > (UInt128.MaxValue - from) / to) return false;
        result = (ticks * to + from / 2) / from;
        return true;
    }
}
