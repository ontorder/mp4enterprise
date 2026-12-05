using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Features.IndexSamples;

/// <summary>
/// Hard ceilings on what the index will hold, so a corrupt or hostile table can neither exhaust memory nor run
/// away. Hitting one yields partial coverage that names the cap, never an exception.
/// </summary>
internal sealed record IndexLimits(int MaxSamplesPerTrack = 5_000_000, long MaxSamplesPerFile = 8_000_000, int MaxChunksPerTrack = 8_000_000)
{
    public static IndexLimits Default { get; } = new();
}

/// <summary>The per-file sample allowance shared by all tracks of one job. A track reserves what it may use and returns what it did not.</summary>
internal sealed class SampleQuota(long total)
{
    private long remaining = total;

    public long Remaining => Interlocked.Read(ref remaining);

    /// <summary>Grants up to <paramref name="wanted"/> samples (possibly fewer, possibly none).</summary>
    public long Take(long wanted)
    {
        while (true)
        {
            var current = Interlocked.Read(ref remaining);
            var granted = Math.Min(Math.Max(wanted, 0), current);
            if (Interlocked.CompareExchange(ref remaining, current - granted, current) == current) return granted;
        }
    }

    public void Return(long count)
    {
        if (count > 0) Interlocked.Add(ref remaining, count);
    }
}

/// <summary>
/// Totals read off the sample tables while the index was built. They cover every entry the tables hold, including
/// samples that could not be placed in the file, so duration and count checks do not depend on the index being complete.
/// Times are in media timescale ticks.
/// </summary>
internal sealed record TableStats
{
    public long DeclaredSamples { get; init; }
    public long AvailableSamples { get; init; }
    public long PlacedSamples { get; init; }
    public long ChunkOffsetEntries { get; init; }
    public long StscEntries { get; init; }
    public ulong PlacedBytes { get; init; }
    public long ZeroSizeSamples { get; init; }

    public bool HasStts { get; init; }
    public long SttsEntries { get; init; }
    public ulong SttsSamples { get; init; }
    public UInt128 SttsDuration { get; init; }
    public ulong SttsZeroDeltaSamples { get; init; }
    public uint SttsMaxDelta { get; init; }

    public bool HasCtts { get; init; }
    public byte CttsVersion { get; init; }
    public long CttsEntries { get; init; }
    public ulong CttsSamples { get; init; }
    public int CttsMin { get; init; }
    public int CttsMax { get; init; }
    public ulong CttsNegativeSamples { get; init; }
    public ulong CttsWrappedSamples { get; init; }

    public bool HasStss { get; init; }
    public long StssEntries { get; init; }
    public long StssOutOfOrder { get; init; }
    public long StssOutOfRange { get; init; }

    /// <summary>Smallest composition time among the placed samples (dts + offset).</summary>
    public long MinCts { get; init; }
    /// <summary>Latest composition end (cts + duration) among the placed samples.</summary>
    public long MaxCtsEnd { get; init; }
    /// <summary>Decode time just after the last placed sample.</summary>
    public long DtsEnd { get; init; }

    // ---- movie fragments (zero for a track without fragment runs) ----

    /// <summary>Track fragments (traf) of this track that were read.</summary>
    public long Fragments { get; init; }
    /// <summary>Track runs (trun) whose samples were indexed.</summary>
    public long FragmentRuns { get; init; }
    /// <summary>Samples indexed from track runs; they follow the samples of the moov tables.</summary>
    public long FragmentSamples { get; init; }
    /// <summary>Sum of the durations of the indexed fragment samples (ticks).</summary>
    public UInt128 FragmentDuration { get; init; }
    public ulong FragmentZeroDurationSamples { get; init; }
    /// <summary>At least one indexed run carried composition offsets.</summary>
    public bool FragmentHasComposition { get; init; }
    public int FragmentCompositionMin { get; init; }
    public int FragmentCompositionMax { get; init; }
    /// <summary>At least one indexed fragment sample came from a run without composition offsets, so its offset is an implicit 0.</summary>
    public bool FragmentImplicitZero { get; init; }
    /// <summary>Every indexed fragment sample had sample flags (from trun, tfhd or trex), so its sync state is declared rather than assumed.</summary>
    public bool FragmentFlagsKnown { get; init; }

    // ---- moov tables and fragments together ----

    /// <summary>Samples that carry a duration: those stts accounts for plus the indexed fragment samples.</summary>
    public ulong TimedSamples => SttsSamples + (ulong)Math.Max(FragmentSamples, 0);
    /// <summary>Sum of all sample durations (stts plus fragment runs), in media ticks.</summary>
    public UInt128 TotalDuration => SttsDuration + FragmentDuration;
    public ulong ZeroDurationSamples => SttsZeroDeltaSamples + FragmentZeroDurationSamples;
    public bool HasCompositionOffsets => HasCtts || FragmentHasComposition;
    /// <summary>
    /// Smallest composition offset of the track. Samples without one (moov samples without ctts, fragment runs without the field)
    /// count as 0 once any sample has an offset, so a mix of explicit and implicit offsets is judged like any other range.
    /// </summary>
    public int CompositionMin => CompositionRange().Min;
    public int CompositionMax => CompositionRange().Max;

    private (int Min, int Max) CompositionRange()
    {
        if (!HasCompositionOffsets) return (0, 0);
        int min = int.MaxValue, max = int.MinValue;
        if (HasCtts) { min = CttsMin; max = CttsMax; }
        if (FragmentHasComposition) { min = Math.Min(min, FragmentCompositionMin); max = Math.Max(max, FragmentCompositionMax); }
        if (FragmentImplicitZero || (!HasCtts && SttsSamples > 0)) { min = Math.Min(min, 0); max = Math.Max(max, 0); }
        return (min, max);
    }
}

/// <summary>What the index stage produced for one track. <see cref="Index"/> is always usable (possibly empty); <see cref="Coverage"/> says how complete it is.</summary>
internal sealed record TrackIndexResult(TrackModel Track, TrackIndex Index, TableStats Stats, CoverageEntry Coverage)
{
    /// <summary>
    /// False when a budget cut the stage short while the tables were still being read, so the sums in <see cref="Stats"/> are
    /// lower bounds. Caps and unplaceable samples leave the sums intact.
    /// </summary>
    public bool TotalsComplete => Coverage.State != CoverageState.Partial || Coverage.Reason is not ("state-budget" or "time-budget" or "read-budget");
}
