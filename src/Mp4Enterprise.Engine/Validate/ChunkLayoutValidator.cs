using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Validate;

/// <summary>
/// Looks at all tracks together: whether two chunks (or fragment runs) occupy the same bytes, and how much of mdat no sample refers to.
/// Chunk extents of all tracks are collected, sorted by position and swept once; the memory they need is charged to the
/// analysis budget, so a hostile table cannot exhaust it.
/// </summary>
internal static class ChunkLayoutValidator
{
    public const string Scope = "chunk-layout";
    private const int PollMask = 4096 - 1;
    private const long MinUnreferencedBytes = 4096;
    private const long ExtentBytes = 24;

    private struct Extent
    {
        public long Start;
        public long End;
        public int Track;
        public int Chunk;
    }

    private sealed class ByStart : IComparer<Extent>
    {
        public static readonly ByStart Instance = new();

        public int Compare(Extent x, Extent y)
        {
            var byStart = x.Start.CompareTo(y.Start);
            return byStart != 0 ? byStart : x.End.CompareTo(y.End);
        }
    }

    public static CoverageEntry Run(ValidationContext context, FindingSink sink, MdatRanges mdats)
    {
        var budget = context.Budget;
        var movie = context.Movie;
        var tracks = context.Index.Tracks;

        var usable = tracks.Where(t => t.Coverage.State != CoverageState.Skipped && t.Index.Count > 0).ToList();
        if (usable.Count == 0)
            return tracks.Any(t => t.Coverage.State == CoverageState.Partial)
                    || context.Index.Coverage.Any(c => c.Scope == FragmentIndexer.Scope && c.State == CoverageState.Partial)
                ? new CoverageEntry(ValidateStage.Name, 0, Scope, CoverageState.Partial, "index-incomplete")
                {
                    Detail = "No sample could be indexed, although the sample tables or track runs declare some, so the layout of the media data was not checked."
                }
                : CoverageEntry.Complete(ValidateStage.Name, 0, Scope);

        long wanted = 0;
        long externalChunks = 0;
        long unknownEntryChunks = 0;
        foreach (var result in usable)
        {
            var external = context.ExternalDescriptions(result.Track);
            for (var c = 0; c < result.Index.ChunkCount; c++)
            {
                if ((c & PollMask) == 0 && budget.ShouldStop()) return Cut(budget);
                if (!TryExtent(result, c, external, 0, out _, out var isExternal))
                {
                    if (isExternal) externalChunks++;
                    else if ((result.Index.Chunk(c).Assumed & RunAssumptions.Description) != 0) unknownEntryChunks++;
                    continue;
                }
                wanted++;
            }
        }

        var reserved = wanted * ExtentBytes;
        if (!budget.TryReserveState(reserved))
            return new CoverageEntry(ValidateStage.Name, 0, Scope, CoverageState.Partial, "state-budget")
            {
                Detail = "There was not enough analysis memory to compare the chunks of all tracks."
            };
        try
        {
            var extents = new Extent[wanted];
            var count = 0;
            foreach (var result in usable)
            {
                var external = context.ExternalDescriptions(result.Track);
                for (var c = 0; c < result.Index.ChunkCount; c++)
                {
                    if ((c & PollMask) == 0 && budget.ShouldStop()) return Cut(budget);
                    if (TryExtent(result, c, external, result.Track.Ordinal, out var extent, out _)) extents[count++] = extent;
                }
            }
            Array.Sort(extents, 0, count, ByStart.Instance);

            var merged = new List<(long Start, long End)>();
            var cut = SweepOverlaps(context, sink, extents.AsSpan(0, count), merged);
            if (cut) return Cut(budget);

            var allComplete = tracks.All(t => t.Coverage.State == CoverageState.Complete)
                && context.Index.Coverage.All(c => c.Scope != FragmentIndexer.Scope || c.State != CoverageState.Partial);
            if (!allComplete)
                return new CoverageEntry(ValidateStage.Name, 0, Scope, CoverageState.Partial, "index-incomplete")
                {
                    Detail = "Some samples were not indexed, so the unreferenced media data cannot be told reliably."
                };
            if (unknownEntryChunks > 0)
                return new CoverageEntry(ValidateStage.Name, 0, Scope, CoverageState.Partial, "sample-entry-unknown")
                {
                    Detail = $"{Fmt.Dec(unknownEntryChunks)} track runs have no declared sample entry, so whether their data is in this file is unknown; they were left out."
                };
            if (externalChunks > 0)
                return new CoverageEntry(ValidateStage.Name, 0, Scope, CoverageState.Partial, "external-data")
                {
                    Detail = $"{Fmt.Dec(externalChunks)} chunks refer to data outside this file and were left out."
                };

            ReportUnreferenced(sink, mdats, merged, movie.IsFragmented);
            return CoverageEntry.Complete(ValidateStage.Name, 0, Scope);
        }
        finally
        {
            budget.ReleaseState(reserved);
        }
    }

    private static CoverageEntry Cut(Common.AnalysisBudget budget) =>
        new(ValidateStage.Name, 0, Scope, CoverageState.Partial, budget.ExhaustedReason ?? "time-budget")
        {
            Detail = "The analysis budget ran out while the chunks were being compared."
        };

    private static bool TryExtent(TrackIndexResult result, int chunk, bool[] external, int ordinal, out Extent extent, out bool isExternal)
    {
        extent = default;
        isExternal = false;
        var index = result.Index;
        var info = index.Chunk(chunk);
        if (info.SampleCount <= 0) return false;
        if (info.DescriptionIndex < external.Length && external[info.DescriptionIndex])
        {
            isExternal = true;
            return false;
        }
        // Without a declared sample entry the data reference is unknown: the run may not be stored in this file.
        if ((info.Assumed & RunAssumptions.Description) != 0) return false;
        var last = info.FirstSample + info.SampleCount - 1;
        var size = index.Size(last);
        var tail = index.Offset(last);
        var end = tail > long.MaxValue - size ? long.MaxValue : tail + size;
        if (end <= info.Offset) return false;
        extent = new Extent { Start = info.Offset, End = end, Track = ordinal, Chunk = chunk + 1 };
        return true;
    }

    /// <summary>Reports chunks that start before an earlier chunk has ended and collects the merged covered intervals. True when the budget cut the sweep short.</summary>
    private static bool SweepOverlaps(ValidationContext context, FindingSink sink, ReadOnlySpan<Extent> extents, List<(long Start, long End)> merged)
    {
        var budget = context.Budget;
        var maxEnd = long.MinValue;
        var owner = -1;
        long start = 0, end = 0;
        for (var i = 0; i < extents.Length; i++)
        {
            if ((i & PollMask) == 0 && budget.ShouldStop()) return true;
            var extent = extents[i];
            if (i > 0 && extent.Start < maxEnd)
            {
                var subject = EntityKey.Chunk(extent.Track, extent.Chunk);
                if (sink.Hit(TableRules.ChunkOverlap, subject))
                {
                    var other = extents[owner];
                    var overlap = Math.Min(extent.End, maxEnd) - extent.Start;
                    sink.Example(TableRules.ChunkOverlap, subject,
                        $"Chunk {Fmt.Dec(extent.Chunk)} of track {Fmt.Dec(extent.Track)} (bytes {Fmt.Dec(extent.Start)} to {Fmt.Dec(extent.End)}) overlaps chunk {Fmt.Dec(other.Chunk)} of track {Fmt.Dec(other.Track)} (bytes {Fmt.Dec(other.Start)} to {Fmt.Dec(other.End)}) by {Fmt.Dec(overlap)} bytes.",
                        extent.Start,
                        evidence: [new("overlap-bytes", Fmt.Dec(overlap)), new("other-track", Fmt.Dec(other.Track)), new("other-chunk", Fmt.Dec(other.Chunk))]);
                }
            }
            if (extent.End > maxEnd)
            {
                maxEnd = extent.End;
                owner = i;
            }

            if (i == 0)
            {
                start = extent.Start;
                end = extent.End;
            }
            else if (extent.Start <= end) end = Math.Max(end, extent.End);
            else
            {
                merged.Add((start, end));
                start = extent.Start;
                end = extent.End;
            }
        }
        if (extents.Length > 0) merged.Add((start, end));
        return false;
    }

    /// <summary>Totals the parts of mdat that lie outside every sample and reports them when they are large enough to matter.</summary>
    private static void ReportUnreferenced(FindingSink sink, MdatRanges mdats, List<(long Start, long End)> covered, bool fragmented)
    {
        if (mdats.Count == 0 || mdats.TotalBytes <= 0) return;
        long total = 0, largest = 0, largestAt = 0, gaps = 0, tail = 0;
        var first = 0;
        for (var r = 0; r < mdats.Count; r++)
        {
            var start = mdats.Start(r);
            var end = mdats.End(r);
            var cursor = start;
            while (first < covered.Count && covered[first].End <= start) first++;
            for (var k = first; k < covered.Count && covered[k].Start < end; k++)
            {
                if (covered[k].Start > cursor) Gap(cursor, Math.Min(covered[k].Start, end));
                cursor = Math.Max(cursor, covered[k].End);
                if (cursor >= end) break;
            }
            if (cursor < end)
            {
                Gap(cursor, end);
                if (r == mdats.Count - 1) tail = end - cursor;
            }
        }

        void Gap(long from, long to)
        {
            var size = to - from;
            if (size <= 0) return;
            total += size;
            gaps++;
            if (size > largest)
            {
                largest = size;
                largestAt = from;
            }
        }

        if (total < MinUnreferencedBytes || total * 100 < mdats.TotalBytes) return;
        var percent = total * 100.0 / mdats.TotalBytes;
        var tailText = tail >= MinUnreferencedBytes && !fragmented
            ? $" The last {Fmt.Size(tail)} follow the final sample the tables describe, as in a recording whose movie box was written before it ended."
            : "";
        sink.Report(TableRules.UnreferencedMdat, EntityKey.Gap(largestAt),
            $"{Fmt.Size(total)} of the media data ({Fmt.Num(percent, "0.#")}%) is not referenced by any sample, in {Fmt.Dec(gaps)} area{(gaps == 1 ? "" : "s")}; the largest is {Fmt.Size(largest)} at offset {Fmt.Dec(largestAt)}.{tailText}",
            largestAt,
            evidence: [new("unreferenced-bytes", Fmt.Dec(total)), new("areas", Fmt.Dec(gaps)), new("largest-bytes", Fmt.Dec(largest)), new("tail-bytes", Fmt.Dec(tail))]);
    }
}
