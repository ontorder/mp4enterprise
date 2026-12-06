using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Validate;

/// <summary>
/// Judges where each track's samples sit in the file and what its sync table says about them. Works on the finished
/// index; table structure (order, ranges, counts) was judged when the index was built.
/// </summary>
internal static class SampleTableValidator
{
    public const string Scope = "sample-positions";
    private const int PollMask = 4096 - 1;
    private const long WrapDrop = 1L << 31;
    private const long FourGiB = 1L << 32;

    public static IReadOnlyList<CoverageEntry> Run(ValidationContext context, FindingSink sink, MdatRanges mdats)
    {
        var coverage = new List<CoverageEntry>(context.Index.Tracks.Count);
        foreach (var result in context.Index.Tracks) coverage.Add(ValidateTrack(context, result, mdats, sink));
        return coverage;
    }

    private static CoverageEntry ValidateTrack(ValidationContext context, TrackIndexResult result, MdatRanges mdats, FindingSink sink)
    {
        var track = result.Track;
        var ordinal = track.Ordinal;
        var index = result.Index;
        var indexed = result.Coverage;

        if (indexed.State == CoverageState.Skipped)
            return new CoverageEntry(ValidateStage.Name, ordinal, Scope, CoverageState.Skipped, indexed.Reason) { Detail = indexed.Detail };

        if (index.Count == 0)
        {
            ReportEmptyTrack(context, result, sink);
            return indexed.State == CoverageState.Complete
                ? CoverageEntry.Complete(ValidateStage.Name, ordinal, Scope)
                : new CoverageEntry(ValidateStage.Name, ordinal, Scope, CoverageState.Skipped, indexed.Reason)
                {
                    Detail = "No sample of this track could be placed, so there was nothing to check. " + indexed.Detail
                };
        }

        var external = context.ExternalDescriptions(track);
        var length = context.Source.Length;
        var timeScale = track.TimeScale;
        var zeroSeverity = track.IsVideo || track.IsAudio ? Severity.Warning : Severity.Info;
        var budget = context.Budget;
        var count = index.Count;
        var checkedSamples = 0;
        var externalSamples = 0L;
        var unknownEntrySamples = 0L;
        var cut = false;
        var previousFits = false;

        for (var i = 0; i < count; i++)
        {
            if ((i & PollMask) == 0 && budget.ShouldStop())
            {
                cut = true;
                break;
            }
            checkedSamples++;
            var number = i + 1;
            var size = index.Size(i);
            var subject = EntityKey.Sample(ordinal, number);
            if (size == 0)
            {
                if (sink.Hit(TableRules.SampleSizeZero, subject, zeroSeverity))
                    sink.Example(TableRules.SampleSizeZero, subject,
                        $"Sample {Fmt.Dec(number)} (at {Fmt.Clock(index.Dts(i), timeScale)}) has no bytes.", index.Offset(i), zeroSeverity);
                continue;
            }

            var description = index.DescriptionIndex(i);
            if (description < external.Length && external[description])
            {
                externalSamples++;
                continue;
            }
            // Without a declared sample entry the data reference is unknown: the bytes may not be in this file at all.
            if (description == 0 && (index.AssumptionsOf(i) & RunAssumptions.Description) != 0)
            {
                unknownEntrySamples++;
                continue;
            }

            var offset = index.Offset(i);
            if (offset > length - size)
            {
                if (sink.Hit(TableRules.OffsetPastEof, subject))
                {
                    var where = $"bytes {Fmt.Dec(offset)} to {Fmt.Dec(offset + size)}";
                    var message = previousFits
                        ? $"Sample {Fmt.Dec(number)} (at {Fmt.Clock(index.Dts(i), timeScale)}) is the first one that does not fit in the file: it is stored at {where}, but the file ends at byte {Fmt.Dec(length)}. Sample {Fmt.Dec(number - 1)} is the last complete one."
                        : $"Sample {Fmt.Dec(number)} (at {Fmt.Clock(index.Dts(i), timeScale)}) is stored at {where}, beyond the end of the file ({Fmt.Dec(length)} bytes).";
                    sink.Example(TableRules.OffsetPastEof, subject, message, offset,
                        evidence: [new("offset", Fmt.Dec(offset)), new("size", Fmt.Dec(size)), new("file-length", Fmt.Dec(length))]);
                }
                previousFits = false;
                continue;
            }
            previousFits = true;

            if (!mdats.Contains(offset, size) && sink.Hit(TableRules.OffsetOutsideMdat, subject))
                sink.Example(TableRules.OffsetOutsideMdat, subject, OutsideMessage(number, index.Dts(i), timeScale, offset, size, mdats), offset,
                    evidence: [new("offset", Fmt.Dec(offset)), new("size", Fmt.Dec(size))]);
        }

        if (!cut)
        {
            ReportSyncFacts(context, result, sink);
            ReportWrap(context, result, sink);
        }

        if (cut)
            return Partial(ordinal, budget.ExhaustedReason ?? "time-budget", $"Checked the positions of {Fmt.Dec(checkedSamples)} of {Fmt.Dec(count)} samples before the analysis budget ran out.");
        if (indexed.State == CoverageState.Partial)
            return Partial(ordinal, indexed.Reason, $"Checked the {Fmt.Dec(count)} samples that were indexed. {indexed.Detail}");
        if (unknownEntrySamples > 0)
            return Partial(ordinal, "sample-entry-unknown", $"{Fmt.Dec(unknownEntrySamples)} samples have no declared sample entry, so the data reference that says where their bytes are is unknown; their positions were not checked.");
        if (externalSamples > 0)
            return Partial(ordinal, "external-data", $"{Fmt.Dec(externalSamples)} samples refer to data outside this file, whose position cannot be checked here.");
        return CoverageEntry.Complete(ValidateStage.Name, ordinal, Scope);
    }

    private static CoverageEntry Partial(int track, string reason, string detail) =>
        new(ValidateStage.Name, track, Scope, CoverageState.Partial, reason) { Detail = detail };

    private static string OutsideMessage(int number, long dts, uint timeScale, long offset, uint size, MdatRanges mdats)
    {
        var where = $"bytes {Fmt.Dec(offset)} to {Fmt.Dec(offset + size)}";
        var head = $"Sample {Fmt.Dec(number)} (at {Fmt.Clock(dts, timeScale)}) is stored at {where}, which is inside the file but not inside a media data box";
        if (mdats.Count == 0) return head + "; the file has no mdat box at all.";
        var shown = Math.Min(mdats.Count, 2);
        var ranges = string.Join(", ", Enumerable.Range(0, shown).Select(r => $"{Fmt.Dec(mdats.Start(r))} to {Fmt.Dec(mdats.End(r))}"));
        return $"{head} (mdat holds bytes {ranges}{(mdats.Count > shown ? ", ..." : "")}).";
    }

    /// <summary>A video or audio track whose size table is present but declares no samples.</summary>
    private static void ReportEmptyTrack(ValidationContext context, TrackIndexResult result, FindingSink sink)
    {
        var track = result.Track;
        if (context.Movie.IsFragmented || result.Index.Count > 0 || !(track.IsVideo || track.IsAudio)) return;
        if (track.Tables.Sizes is null || result.Stats.DeclaredSamples != 0) return;
        sink.Report(MovieRules.TrackNoSamples, EntityKey.Track(track.Ordinal),
            $"The {track.Name} lists no samples, so it plays nothing.");
    }

    private static void ReportSyncFacts(ValidationContext context, TrackIndexResult result, FindingSink sink)
    {
        var track = result.Track;
        var index = result.Index;
        var stats = result.Stats;
        // Sync state is declared by stss, or by the sample flags of the fragment runs; without either every sample counts as sync.
        var fromFragments = stats.FragmentSamples > 0 && stats.FragmentFlagsKnown && stats.PlacedSamples == stats.FragmentSamples;
        if (!track.IsVideo || !(stats.HasStss || fromFragments)) return;

        // An empty stss in the moov of a fragmented movie describes the (empty) moov part only.
        if (track.Tables.Stss is { DeclaredCount: 0 } stss && stats.FragmentSamples == 0)
        {
            if (index.Count > 1)
                sink.Report(TableRules.StssEmpty, EntityKey.Box(stss.BoxIndex),
                    $"The sync sample table (stss) of the {track.Name} has no entries although the track has {Fmt.Dec(index.Count)} samples.");
            return;
        }
        // A fragment sample without sample flags has no sync state: stored as not sync, but nothing says it is not one.
        if (index.IsSync(0) || !index.IsSyncDeclared(0)) return;
        if (TrackBoxes.HasRandomAccessGroups(context.Tree, context.Reader, track)) return;

        var firstSync = -1;
        var undeclared = -1;
        for (var i = 1; i < index.Count; i++)
        {
            if ((i & PollMask) == 0 && context.Budget.ShouldStop()) return;
            if (index.IsSync(i))
            {
                firstSync = i;
                break;
            }
            if (!index.IsSyncDeclared(i))
            {
                undeclared = i;
                break;
            }
        }
        var follow = firstSync >= 0
            ? $"the first sync sample is sample {Fmt.Dec(firstSync + 1)} (at {Fmt.Clock(index.Dts(firstSync), track.TimeScale)})"
            : undeclared >= 0
                ? $"no sample before sample {Fmt.Dec(undeclared + 1)} is one, and from there on the sync state is not declared"
                : "no sample of the track is a sync sample";
        sink.Report(TableRules.FirstSampleNotSync, EntityKey.Sample(track.Ordinal, 1),
            $"The first sample of the {track.Name} is not a sync sample; {follow}. Playback cannot start at the beginning.",
            index.Offset(0));
    }

    /// <summary>stco offsets cannot exceed 4 GiB; in a larger file a table that was truncated to 32 bits falls back to small values.</summary>
    private static void ReportWrap(ValidationContext context, TrackIndexResult result, FindingSink sink)
    {
        var track = result.Track;
        var index = result.Index;
        if (context.Source.Length < FourGiB || track.Tables.Stco is not { } stco || index.ChunkCount < 2) return;

        long wraps = 0, first = 0, before = 0, after = 0;
        long previous = index.Chunk(0).Offset;
        for (var chunk = 1; chunk < index.ChunkCount; chunk++)
        {
            if ((chunk & PollMask) == 0 && context.Budget.ShouldStop()) return;
            var current = index.Chunk(chunk).Offset;
            if (previous - current > WrapDrop)
            {
                if (wraps++ == 0) { first = chunk + 1; before = previous; after = current; }
            }
            previous = current;
        }
        if (wraps == 0) return;
        sink.Report(TableRules.StcoWrap, EntityKey.Box(stco.BoxIndex),
            $"In the {track.Name} the offset of chunk {Fmt.Dec(first)} drops from {Fmt.Dec(before)} to {Fmt.Dec(after)} in a file of {Fmt.Size(context.Source.Length)}; {Fmt.Dec(wraps)} such drop{(wraps == 1 ? "" : "s")} in total.",
            evidence: [new("first-chunk", Fmt.Dec(first)), new("drops", Fmt.Dec(wraps))]);
    }
}
