using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Features.IndexSamples;

/// <summary>
/// Resolves the sample tables of one track into a <see cref="TrackIndex"/> in a single streaming pass over the chunks:
/// stsc says how many samples each chunk holds, stco/co64 where it starts, stsz/stz2 how big each sample is, stts/ctts
/// when it is decoded and shown, stss which ones are sync samples. Nothing is judged here beyond what the tables say
/// about each other (order, ranges, counts that do not add up); a table that cannot be followed is reported and the
/// samples that could be placed are still indexed. Memory stays bounded for any input: samples are capped per track
/// and per file, the sync map is a bitmap, and every cursor reads through a small buffer.
/// </summary>
internal sealed class SampleIndexBuilder
{
    public const string Stage = "index";
    public const string Scope = "sample-tables";
    private const int PollMask = 4096 - 1;

    private readonly TrackModel track;
    private readonly IMediaSource source;
    private readonly AnalysisBudget budget;
    private readonly FindingSink findings;
    private readonly IndexLimits limits;
    private readonly SampleQuota quota;
    private readonly bool fragmented;

    private DeltaStream? deltas;
    private OffsetStream? offsets;
    private long placed;
    private ulong placedBytes;
    private long zeroSize;
    private long minCts = long.MaxValue;
    private long maxCtsEnd = long.MinValue;
    private long dtsEnd;
    private long stssOutOfOrder;
    private long stssOutOfRange;
    private ulong excessCapacity;
    private string? stopReason;
    private string? stopDetail;
    private bool cut;

    private SampleIndexBuilder(TrackModel track, IMediaSource source, AnalysisBudget budget, FindingSink findings,
        IndexLimits limits, SampleQuota quota, bool fragmented)
    {
        this.track = track;
        this.source = source;
        this.budget = budget;
        this.findings = findings;
        this.limits = limits;
        this.quota = quota;
        this.fragmented = fragmented;
    }

    /// <param name="fragmented">True when the movie has mvex/moof: empty tables are then expected, not damage, and the fragment samples are appended later.</param>
    public static TrackIndexResult Build(TrackModel track, IMediaSource source, AnalysisBudget budget, FindingSink findings,
        IndexLimits limits, SampleQuota quota, bool fragmented) =>
        new SampleIndexBuilder(track, source, budget, findings, limits, quota, fragmented).Run();

    private TrackIndexResult Run()
    {
        var tables = track.Tables;
        var sizes = tables.Sizes;
        var stsc = tables.Stsc;
        var chunkOffsets = tables.ChunkOffsets;
        var declared = sizes?.DeclaredCount ?? 0;
        var index = new TrackIndex(track.TimeScale, declared, budget);

        // In a fragmented movie the tables of moov are normally empty (or absent): every sample is described by the
        // track runs of the fragments, which FragmentIndexer appends to this index afterwards.
        if (fragmented && declared == 0 && (chunkOffsets?.DeclaredCount ?? 0) == 0)
        {
            // Empty size and chunk tables are expected, but time tables that list samples moov does not have are not:
            // they are totalled and compared like in any other track.
            if ((tables.Stts?.DeclaredCount ?? 0) > 0 || (tables.Ctts?.DeclaredCount ?? 0) > 0)
            {
                DrainTotals();
                CompareCounts(sizes, tables);
            }
            return Result(index, tables, Coverage(index, declared));
        }

        ReportMissing(tables);
        var canPlace = sizes is not null && stsc is not null && chunkOffsets is not null;
        if (!canPlace)
            Incomplete("tables-missing", "A table needed to locate the samples (stsz/stz2, stsc or stco/co64) is absent, so no sample could be indexed.");
        var wanted = canPlace ? Math.Min(sizes!.AvailableCount, limits.MaxSamplesPerTrack) : 0;
        var granted = quota.Take(wanted);
        ulong[]? syncBits = null;
        try
        {
            if (wanted > 0 && granted == 0) Incomplete("sample-cap", "The per-file sample limit was already used up by earlier tracks.");
            else if (granted > 0 && ScanStss(tables.Stss, granted, declared, out syncBits))
            {
                if (tables.Stts is { } stts) deltas = new DeltaStream(new PairCursor(source, stts, budget), budget, SampleLimit());
                if (tables.Ctts is { } ctts) offsets = new OffsetStream(new PairCursor(source, ctts, budget), ctts.Version, SampleLimit());
                PlaceSamples(index, sizes!, stsc!, chunkOffsets!, syncBits, granted);
            }
            if (!cut)
            {
                DrainTotals();
                CompareCounts(sizes, tables);
            }
        }
        finally
        {
            quota.Return(granted - index.Count);
            if (syncBits is not null) budget.ReleaseState(syncBits.Length * 8L);
        }
        return Result(index, tables, Coverage(index, declared));
    }

    private void ReportMissing(SampleTableRefs tables)
    {
        if (track.StblBoxIndex < 0) return;
        var subject = EntityKey.Box(track.StblBoxIndex);
        void Missing(bool absent, string boxes, string consequence)
        {
            if (absent)
                findings.Report(TableRules.Missing, subject, $"The sample table of track {track.Ordinal} has no {boxes} box; {consequence}.");
        }
        Missing(tables.Stts is null, "stts", "the samples have no decoding times");
        Missing(tables.Sizes is null, "stsz or stz2", "the sample sizes are unknown, so no sample can be located");
        Missing(tables.Stsc is null, "stsc", "it is unknown how many samples each chunk holds, so no sample can be located");
        Missing(tables.ChunkOffsets is null, "stco or co64", "the chunks cannot be located in the file");
    }

    /// <summary>Reads stss into a bitmap of sync samples (null when the track has no stss: every sample is then a sync sample). Entries may be unsorted, duplicated or out of range; they are flagged, not trusted for order.</summary>
    private bool ScanStss(TableRef? stss, long granted, long declared, out ulong[]? bits)
    {
        bits = null;
        if (stss is null) return true;
        var words = (granted + 63) / 64;
        if (!budget.TryReserveState(words * 8))
        {
            Stop("state-budget", "There was not enough analysis memory to map the sync samples.");
            return false;
        }
        bits = new ulong[words];
        var reader = TableStreams.Open(source, stss, stss.AvailableCount * 4, budget);
        var subject = EntityKey.Box(stss.BoxIndex);
        uint previous = 0;
        for (long i = 0; i < stss.AvailableCount; i++)
        {
            if ((i & PollMask) == 0 && budget.ShouldStop())
            {
                Stop(budget.ExhaustedReason ?? "time-budget", "Reading the sync sample table was cut short.");
                return false;
            }
            if (!reader.TryReadU32(out var number)) break;
            var offset = stss.EntriesOffset + i * 4;
            if (number == 0 || number > declared)
            {
                stssOutOfRange++;
                if (findings.Hit(TableRules.StssRange, subject))
                    findings.Example(TableRules.StssRange, subject,
                        $"stss entry {Fmt.Dec(i + 1)} lists sample {Fmt.Dec(number)}, but the track has {Fmt.Dec(declared)} samples (numbering starts at 1).", offset);
                continue;
            }
            if (number <= previous)
            {
                stssOutOfOrder++;
                if (findings.Hit(TableRules.StssOrder, subject))
                    findings.Example(TableRules.StssOrder, subject,
                        $"stss entry {Fmt.Dec(i + 1)} lists sample {Fmt.Dec(number)} after sample {Fmt.Dec(previous)}.", offset);
            }
            previous = number;
            if (number <= granted) bits[(number - 1) >> 6] |= 1UL << (int)((number - 1) & 63);
        }
        return true;
    }

    private void PlaceSamples(TrackIndex index, TableRef sizesRef, TableRef stscRef, TableRef offsetsRef, ulong[]? syncBits, long granted)
    {
        var sizeCursor = new SizeCursor(source, sizesRef, budget);
        var stscCursor = new StscCursor(source, stscRef, budget);
        var offsetCursor = new OffsetCursor(source, offsetsRef, budget);
        var stscSubject = EntityKey.Box(stscRef.BoxIndex);
        var descriptionCount = track.Entries.Count;
        var chunkCount = Math.Min(offsetsRef.AvailableCount, limits.MaxChunksPerTrack);

        var haveCurrent = false;
        StscEntry current = default;
        var haveNext = stscCursor.TryNext(out var next);
        long stscRead = haveNext ? 1 : 0;
        long dts = 0;
        var sizesExhausted = false;
        var chunksDone = true;

        for (long chunk = 1; chunk <= chunkCount; chunk++)
        {
            if ((chunk & PollMask) == 0 && budget.ShouldStop())
            {
                Stop(budget.ExhaustedReason ?? "time-budget", "Placing the samples was cut short.");
                chunksDone = false;
                break;
            }
            if (!offsetCursor.TryNext(out var chunkOffset)) break;

            while (haveNext && (!haveCurrent || next.FirstChunk <= chunk))
            {
                var entry = next;
                var entryNumber = stscRead;
                haveNext = stscCursor.TryNext(out next);
                if (haveNext) stscRead++;
                var entryOffset = stscRef.EntriesOffset + (entryNumber - 1) * 12;
                if (!haveCurrent)
                {
                    if (entry.FirstChunk != 1)
                        findings.Report(TableRules.StscOrder, stscSubject,
                            $"The first stsc entry starts at chunk {Fmt.Dec(entry.FirstChunk)} instead of chunk 1; it was applied from chunk 1.", entryOffset);
                }
                else if (entry.FirstChunk <= current.FirstChunk)
                {
                    findings.Report(TableRules.StscOrder, stscSubject,
                        $"stsc entry {Fmt.Dec(entryNumber)} starts at chunk {Fmt.Dec(entry.FirstChunk)}, which is not after the previous entry (chunk {Fmt.Dec(current.FirstChunk)}); the entry was ignored.", entryOffset);
                    continue;
                }
                current = entry;
                haveCurrent = true;
                if (entry.SamplesPerChunk == 0)
                    findings.Report(TableRules.StscZeroRun, stscSubject,
                        $"stsc entry {Fmt.Dec(entryNumber)} (from chunk {Fmt.Dec(entry.FirstChunk)}) declares 0 samples per chunk.", entryOffset + 4);
                if (descriptionCount > 0 && (entry.DescriptionIndex == 0 || entry.DescriptionIndex > descriptionCount))
                    findings.Report(TableRules.StscDescriptionIndex, stscSubject,
                        $"stsc entry {Fmt.Dec(entryNumber)} selects sample description {Fmt.Dec(entry.DescriptionIndex)}, but stsd holds {Fmt.Dec(descriptionCount)}.", entryOffset + 8);
            }
            if (!haveCurrent) break;

            var description = (ushort)Math.Min(current.DescriptionIndex, ushort.MaxValue);
            var chunkStart = chunkOffset > long.MaxValue ? long.MaxValue : (long)chunkOffset;
            var position = chunkStart;
            var firstInChunk = index.Count;
            var placedInChunk = 0;

            // The chunk's entry is secured before its samples: a sample never names a chunk that could not be recorded.
            if (!index.TryReserveChunk())
            {
                Stop("state-budget", "There was not enough analysis memory to index every chunk.");
                chunksDone = false;
                break;
            }

            if (sizesExhausted) excessCapacity += current.SamplesPerChunk;
            else
            {
                for (uint k = 0; k < current.SamplesPerChunk; k++)
                {
                    if (!sizeCursor.TryNext(out var size))
                    {
                        sizesExhausted = true;
                        excessCapacity += current.SamplesPerChunk - k;
                        break;
                    }
                    if (index.Count >= granted)
                    {
                        Incomplete("sample-cap", $"Only the first {Fmt.Dec(granted)} samples of the track were indexed.");
                        break;
                    }
                    var delta = deltas?.Next() ?? 0;
                    var composition = offsets?.Next() ?? 0;
                    var sync = syncBits is null || ((syncBits[index.Count >> 6] >> (index.Count & 63)) & 1) != 0;
                    if (!index.TryAppend(position, size, dts, composition, delta, sync, (int)(chunk - 1), description))
                    {
                        Stop("state-budget", "There was not enough analysis memory to index every sample.");
                        break;
                    }
                    placedBytes += size;
                    if (size == 0) zeroSize++;
                    var cts = dts + composition;
                    if (cts < minCts) minCts = cts;
                    if (cts + delta > maxCtsEnd) maxCtsEnd = cts + delta;
                    dts += delta;
                    dtsEnd = dts;
                    position = position > long.MaxValue - size ? long.MaxValue : position + size;
                    placedInChunk++;
                    if ((index.Count & PollMask) == 0 && budget.ShouldStop())
                    {
                        Stop(budget.ExhaustedReason ?? "time-budget", "Placing the samples was cut short.");
                        break;
                    }
                }
            }

            if (!index.AddChunk(chunkStart, firstInChunk, placedInChunk, description) && stopReason is null)
                Stop("state-budget", "There was not enough analysis memory to index every chunk.");
            if (stopReason is not null)
            {
                chunksDone = false;
                break;
            }
        }
        placed = index.Count;

        if (!chunksDone) return;
        if (chunkCount < offsetsRef.AvailableCount)
        {
            Incomplete("chunk-cap", $"Only the first {Fmt.Dec(chunkCount)} chunks were indexed.");
            return;
        }
        if (haveNext && chunkCount > 0)
        {
            long extra = 1;
            while (stscCursor.TryNext(out _)) extra++;
            findings.Report(TableRules.StscChunkRange, stscSubject,
                $"{Fmt.Dec(extra)} stsc entr{(extra == 1 ? "y starts" : "ies start")} after the last chunk ({Fmt.Dec(chunkCount)}) and never apply.");
        }
        var unplaced = sizeCursor.Remaining;
        if (unplaced > 0)
        {
            Incomplete("samples-unplaced", $"{Fmt.Dec(unplaced)} samples have a size but no position in the file.");
            findings.Report(TableRules.StscSampleMismatch, EntityKey.Track(track.Ordinal),
                $"The chunk tables place {Fmt.Dec(placed)} of the {Fmt.Dec(sizesRef.AvailableCount)} samples that {Name(sizesRef.Type)} lists; {Fmt.Dec(unplaced)} have no position in the file.",
                severity: Severity.Error,
                evidence: [new("placed", Fmt.Dec(placed)), new("sizes", Fmt.Dec(sizesRef.AvailableCount)), new("chunks", Fmt.Dec(chunkCount))]);
        }
        else if (excessCapacity > 0)
            findings.Report(TableRules.StscSampleMismatch, EntityKey.Track(track.Ordinal),
                $"The chunk tables have room for {Fmt.Dec(excessCapacity)} more samples than {Name(sizesRef.Type)} lists; the surplus has no size and was ignored.",
                severity: Severity.Warning,
                evidence: [new("placed", Fmt.Dec(placed)), new("surplus", Fmt.Dec(excessCapacity))]);
    }

    /// <summary>Reads the rest of stts/ctts so their totals cover every entry, not only the samples that could be placed.</summary>
    private void DrainTotals()
    {
        if (deltas is null && track.Tables.Stts is { } stts) deltas = new DeltaStream(new PairCursor(source, stts, budget), budget, SampleLimit());
        if (offsets is null && track.Tables.Ctts is { } ctts) offsets = new OffsetStream(new PairCursor(source, ctts, budget), ctts.Version, SampleLimit());
        if (deltas is not null && !deltas.Drain()) Stop(budget.ExhaustedReason ?? "time-budget", "Reading the decoding time table was cut short.");
        if (offsets is not null && !offsets.Drain(budget)) Stop(budget.ExhaustedReason ?? "time-budget", "Reading the composition offset table was cut short.");
    }

    /// <summary>
    /// How many samples the track has for stts and ctts to describe: the count of the size table (declared, or stored when that
    /// is larger). Entries beyond it are surplus. A classic track without a size table has no count to hold them against, so
    /// nothing is surplus; the moov of a fragmented track without one has no samples.
    /// </summary>
    private ulong SampleLimit() => track.Tables.Sizes is { } sizes
        ? (ulong)Math.Max(Math.Max(sizes.DeclaredCount, sizes.AvailableCount), 0)
        : fragmented ? 0 : ulong.MaxValue;

    private void CompareCounts(TableRef? sizes, SampleTableRefs tables)
    {
        // Without a size table a classic track has nothing to compare with (its absence is reported); in a fragmented movie
        // moov then simply holds no sample.
        if (sizes is null && !fragmented) return;
        // A total that matches either the declared or the stored size count is consistent with one reading of a cut
        // size table, whose own finding already explains the difference.
        var declared = (ulong)Math.Max(sizes?.DeclaredCount ?? 0, 0);
        var stored = (ulong)Math.Max(sizes?.AvailableCount ?? 0, 0);

        if (tables.Stts is { BoxCut: false, CountExceedsPayload: false } stts && deltas is not null && deltas.Samples != declared && deltas.Samples != stored)
        {
            var fewer = deltas.Samples < stored;
            var gap = fewer ? stored - deltas.Samples : deltas.Samples - stored;
            findings.Report(TableRules.SttsCountMismatch, EntityKey.Box(stts.BoxIndex),
                fewer
                    ? $"stts accounts for {Fmt.Dec(deltas.Samples)} samples but the track has {Fmt.Dec(stored)}; the last {Fmt.Dec(gap)} have no duration (0 was used)."
                    : $"stts accounts for {Fmt.Dec(deltas.Samples)} samples but the track has {Fmt.Dec(stored)}; the entries for the extra {Fmt.Dec(gap)} ({Fmt.Dec128(deltas.Duration - deltas.AppliedDuration)} of the table's {Fmt.Dec128(deltas.Duration)} ticks) are not counted in the duration of the track.",
                severity: fewer && gap > 1 ? Severity.Error : Severity.Warning,
                evidence: [new("stts-samples", Fmt.Dec(deltas.Samples)), new("track-samples", Fmt.Dec(stored)),
                    new("stts-duration", Fmt.Dec128(deltas.Duration)), new("applied-duration", Fmt.Dec128(deltas.AppliedDuration))]);
        }
        if (tables.Ctts is { BoxCut: false, CountExceedsPayload: false } ctts && offsets is not null && offsets.Samples != declared && offsets.Samples != stored)
        {
            var fewer = offsets.Samples < stored;
            var gap = fewer ? stored - offsets.Samples : offsets.Samples - stored;
            findings.Report(TableRules.CttsCountMismatch, EntityKey.Box(ctts.BoxIndex),
                fewer
                    ? $"ctts accounts for {Fmt.Dec(offsets.Samples)} samples but the track has {Fmt.Dec(stored)}; the last {Fmt.Dec(gap)} were given a composition offset of 0."
                    : $"ctts accounts for {Fmt.Dec(offsets.Samples)} samples but the track has {Fmt.Dec(stored)}; the entries for the extra {Fmt.Dec(gap)} (offsets from {Fmt.Dec(offsets.SurplusMin)} to {Fmt.Dec(offsets.SurplusMax)} ticks) describe no sample and take no part in the checks of the track's composition times.",
                severity: fewer ? Severity.Warning : Severity.Info,
                evidence: fewer
                    ? [new("ctts-samples", Fmt.Dec(offsets.Samples)), new("track-samples", Fmt.Dec(stored))]
                    : [new("ctts-samples", Fmt.Dec(offsets.Samples)), new("track-samples", Fmt.Dec(stored)),
                        new("surplus-smallest-offset", Fmt.Dec(offsets.SurplusMin)), new("surplus-largest-offset", Fmt.Dec(offsets.SurplusMax)),
                        new("surplus-negative-samples", Fmt.Dec(offsets.Negative - offsets.AppliedNegative))]);
        }
    }

    private TrackIndexResult Result(TrackIndex index, SampleTableRefs tables, CoverageEntry coverage)
    {
        var stats = new TableStats
        {
            DeclaredSamples = tables.Sizes?.DeclaredCount ?? 0,
            AvailableSamples = tables.Sizes?.AvailableCount ?? 0,
            PlacedSamples = index.Count,
            ChunkOffsetEntries = tables.ChunkOffsets?.AvailableCount ?? 0,
            StscEntries = tables.Stsc?.AvailableCount ?? 0,
            PlacedBytes = placedBytes,
            ZeroSizeSamples = zeroSize,
            HasStts = tables.Stts is not null,
            SttsEntries = deltas?.Entries ?? 0,
            SttsSamples = deltas?.Samples ?? 0,
            SttsDuration = deltas?.Duration ?? 0,
            SttsZeroDeltaSamples = deltas?.ZeroSamples ?? 0,
            SttsMaxDelta = deltas?.MaxDelta ?? 0,
            SttsAppliedSamples = deltas?.AppliedSamples ?? 0,
            SttsAppliedDuration = deltas?.AppliedDuration ?? 0,
            SttsAppliedZeroDeltaSamples = deltas?.AppliedZeroSamples ?? 0,
            SttsAppliedMaxDelta = deltas?.AppliedMaxDelta ?? 0,
            HasCtts = tables.Ctts is not null,
            CttsVersion = tables.Ctts?.Version ?? 0,
            CttsEntries = offsets?.Entries ?? 0,
            CttsSamples = offsets?.Samples ?? 0,
            CttsMin = offsets?.Min ?? 0,
            CttsMax = offsets?.Max ?? 0,
            CttsNegativeSamples = offsets?.Negative ?? 0,
            CttsWrappedSamples = offsets?.Wrapped ?? 0,
            CttsAppliedSamples = offsets?.AppliedSamples ?? 0,
            CttsAppliedMin = offsets?.AppliedMin ?? 0,
            CttsAppliedMax = offsets?.AppliedMax ?? 0,
            CttsAppliedNegativeSamples = offsets?.AppliedNegative ?? 0,
            CttsAppliedWrappedSamples = offsets?.AppliedWrapped ?? 0,
            CttsSurplusMin = offsets?.SurplusMin ?? 0,
            CttsSurplusMax = offsets?.SurplusMax ?? 0,
            HasStss = tables.Stss is not null,
            StssEntries = tables.Stss?.AvailableCount ?? 0,
            StssOutOfOrder = stssOutOfOrder,
            StssOutOfRange = stssOutOfRange,
            MinCts = index.Count == 0 ? 0 : minCts,
            MaxCtsEnd = index.Count == 0 ? 0 : maxCtsEnd,
            DtsEnd = index.Count == 0 ? 0 : dtsEnd
        };
        return new TrackIndexResult(track, index, stats, coverage);
    }

    private CoverageEntry Coverage(TrackIndex index, long declared)
    {
        if (stopReason is null) return CoverageEntry.Complete(Stage, track.Ordinal, Scope);
        return new CoverageEntry(Stage, track.Ordinal, Scope, CoverageState.Partial, stopReason)
        {
            Detail = $"{stopDetail} Indexed {Fmt.Dec(index.Count)} of {Fmt.Dec(declared)} samples."
        };
    }

    /// <summary>Records that a budget cut reading short: the totals are incomplete, so no comparison that depends on them is made.</summary>
    private void Stop(string reason, string detail)
    {
        cut = true;
        Incomplete(reason, detail);
    }

    /// <summary>Records why the index is incomplete without invalidating the table totals (caps, missing or unplaceable samples).</summary>
    private void Incomplete(string reason, string detail)
    {
        stopReason ??= reason;
        stopDetail ??= detail;
    }

    private static string Name(uint type) => Fmt.FourCc(type);

    /// <summary>
    /// The stts deltas in order, handed out one sample at a time. It totals the table twice: raw (every entry, what the table says) and applied (only the
    /// first <paramref name="sampleLimit"/> samples, those the track has), so surplus entries stay visible without being
    /// taken for media duration.
    /// </summary>
    private sealed class DeltaStream(PairCursor cursor, AnalysisBudget budget, ulong sampleLimit)
    {
        private uint left;
        private uint value;

        public long Entries { get; private set; }
        public ulong Samples { get; private set; }
        public UInt128 Duration { get; private set; }
        public ulong ZeroSamples { get; private set; }
        public uint MaxDelta { get; private set; }
        public ulong AppliedSamples { get; private set; }
        public UInt128 AppliedDuration { get; private set; }
        public ulong AppliedZeroSamples { get; private set; }
        public uint AppliedMaxDelta { get; private set; }

        public uint Next()
        {
            while (left == 0)
                if (!ReadEntry()) return 0;
            left--;
            return value;
        }

        public bool Drain()
        {
            long steps = 0;
            while (ReadEntry())
                if ((++steps & PollMask) == 0 && budget.ShouldStop()) return false;
            return true;
        }

        private bool ReadEntry()
        {
            if (!cursor.TryNext(out var count, out var delta)) return false;
            Entries++;
            var applied = sampleLimit > Samples ? Math.Min(count, sampleLimit - Samples) : 0;
            Samples += count;
            Duration += (UInt128)count * delta;
            if (delta == 0) ZeroSamples += count;
            if (count > 0 && delta > MaxDelta) MaxDelta = delta;
            AppliedSamples += applied;
            AppliedDuration += (UInt128)applied * delta;
            if (delta == 0) AppliedZeroSamples += applied;
            if (applied > 0 && delta > AppliedMaxDelta) AppliedMaxDelta = delta;
            left = count;
            value = delta;
            return true;
        }
    }

    /// <summary>
    /// The composition offsets of ctts. Version 0 is unsigned and version 1 signed, but real writers store negative offsets in
    /// version 0, so both are read as signed and the wrapped ones are counted. Like the stts stream it totals the table raw
    /// (every entry) and applied (only the first <paramref name="sampleLimit"/> samples, those the track has); the range of
    /// the surplus entries is kept apart, so they can be inspected without being taken for offsets of samples.
    /// </summary>
    private sealed class OffsetStream(PairCursor cursor, byte version, ulong sampleLimit)
    {
        private uint left;
        private int value;
        private bool any;
        private bool anyApplied;
        private bool anySurplus;

        public long Entries { get; private set; }
        public ulong Samples { get; private set; }
        public int Min { get; private set; }
        public int Max { get; private set; }
        public ulong Negative { get; private set; }
        public ulong Wrapped { get; private set; }
        public ulong AppliedSamples { get; private set; }
        public int AppliedMin { get; private set; }
        public int AppliedMax { get; private set; }
        public ulong AppliedNegative { get; private set; }
        public ulong AppliedWrapped { get; private set; }
        public int SurplusMin { get; private set; }
        public int SurplusMax { get; private set; }

        public int Next()
        {
            while (left == 0)
                if (!ReadEntry()) return 0;
            left--;
            return value;
        }

        public bool Drain(AnalysisBudget budget)
        {
            long steps = 0;
            while (ReadEntry())
                if ((++steps & PollMask) == 0 && budget.ShouldStop()) return false;
            return true;
        }

        private bool ReadEntry()
        {
            if (!cursor.TryNext(out var count, out var raw)) return false;
            Entries++;
            var applied = sampleLimit > Samples ? Math.Min(count, sampleLimit - Samples) : 0;
            Samples += count;
            var offset = unchecked((int)raw);
            var wrapped = version == 0 && raw > int.MaxValue;
            if (count > 0)
            {
                if (!any) { Min = Max = offset; any = true; }
                else
                {
                    if (offset < Min) Min = offset;
                    if (offset > Max) Max = offset;
                }
                if (offset < 0) Negative += count;
                if (wrapped) Wrapped += count;
            }
            if (applied > 0)
            {
                if (!anyApplied) { AppliedMin = AppliedMax = offset; anyApplied = true; }
                else
                {
                    if (offset < AppliedMin) AppliedMin = offset;
                    if (offset > AppliedMax) AppliedMax = offset;
                }
                AppliedSamples += applied;
                if (offset < 0) AppliedNegative += applied;
                if (wrapped) AppliedWrapped += applied;
            }
            if (count > applied)
            {
                if (!anySurplus) { SurplusMin = SurplusMax = offset; anySurplus = true; }
                else
                {
                    if (offset < SurplusMin) SurplusMin = offset;
                    if (offset > SurplusMax) SurplusMax = offset;
                }
            }
            left = count;
            value = offset;
            return true;
        }
    }
}
