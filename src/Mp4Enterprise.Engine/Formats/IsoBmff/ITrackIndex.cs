namespace Mp4Enterprise.Engine.Formats.IsoBmff;

/// <summary>
/// A run of samples stored contiguously in the file: one chunk of stsc/stco expanded, or one track run (trun) of a movie
/// fragment. Offsets are absolute file offsets. <see cref="RunBox"/> is the box index of the trun for a fragment run and -1
/// for a chunk described by the tables in moov. <see cref="Assumed"/> says which values of a fragment run the file does not
/// declare (neither trun, tfhd nor trex); the index stores a neutral value for them, never a guess.
/// </summary>
internal readonly record struct ChunkInfo(long Offset, int FirstSample, int SampleCount, ushort DescriptionIndex, int RunBox = -1,
    RunAssumptions Assumed = RunAssumptions.None)
{
    public bool IsFragmentRun => RunBox >= 0;

    /// <summary>True when the file does not declare the sync state of a sample of this run.</summary>
    public bool SyncAssumed(int sample) =>
        (Assumed & RunAssumptions.Flags) != 0 && !(sample == FirstSample && (Assumed & RunAssumptions.FirstFlagsDeclared) != 0);
}

/// <summary>Values of a fragment run that the file does not declare.</summary>
[Flags]
internal enum RunAssumptions : byte
{
    None = 0,
    /// <summary>No sample flags in trun, tfhd or trex: the sync state of the samples is unknown. They are stored as not sync, and <see cref="ITrackIndex.IsSyncDeclared"/> is false for them.</summary>
    Flags = 1,
    /// <summary>The first sample's flags come from first_sample_flags, so only the following samples are assumed.</summary>
    FirstFlagsDeclared = 2,
    /// <summary>No sample_description_index in tfhd or trex: no sample entry is known to apply, and the description index is stored as 0.</summary>
    Description = 4
}

/// <summary>
/// Read-only view of one track's samples as resolved from stts/ctts/stsz/stsc/stco/stss and, in a fragmented file, from
/// the track runs of its movie fragments, which follow the samples of moov (if any) in decode order. Samples are
/// addressed by zero-based index in decode order; every user-visible number is index + 1. The index is immutable
/// once published: stages that learn something later (bitstream scan, statistics) add their own layers and never
/// edit it. Positions that may be wrong in a damaged file (offsets past EOF, zero sizes) are reported as stored;
/// judging them is the validators' job, not the index's.
/// </summary>
internal interface ITrackIndex
{
    /// <summary>Samples actually present in the index.</summary>
    int Count { get; }
    /// <summary>Sample count declared by stsz plus the sample counts of the indexed fragment track runs; larger than <see cref="Count"/> when a table or run was cut short or capped.</summary>
    long DeclaredCount { get; }
    uint TimeScale { get; }

    long Offset(int sample);
    uint Size(int sample);
    /// <summary>Decoding time in media timescale ticks from the cumulative stts deltas (not edit-list mapped).</summary>
    long Dts(int sample);
    /// <summary>ctts composition offset (signed; version 0 values above int.MaxValue are kept as read, wrapped).</summary>
    int CompositionOffset(int sample);
    uint Duration(int sample);
    /// <summary>
    /// True when stss lists the sample, or when the track has no stss (every sample is then a sync sample), or when the sample
    /// flags of a fragment say so. False for a fragment sample without sample flags: check <see cref="IsSyncDeclared"/> before
    /// presenting a false as "not a sync sample".
    /// </summary>
    bool IsSync(int sample);
    /// <summary>False when no sample flags apply to a fragment sample, so its sync state is unknown (see <see cref="RunAssumptions.Flags"/>).</summary>
    bool IsSyncDeclared(int sample);
    /// <summary>True when at least one sample has no declared sync state; structure derived from sync samples (groups of pictures) cannot be told for the track.</summary>
    bool HasUndeclaredSync { get; }
    int ChunkOf(int sample);
    /// <summary>Sample entry of the sample, counted from 1; 0 when a fragment declares none (see <see cref="RunAssumptions.Description"/>).</summary>
    ushort DescriptionIndex(int sample);

    int ChunkCount { get; }
    ChunkInfo Chunk(int chunk);
    /// <summary>What the file does not declare about the run of a sample (see <see cref="RunAssumptions"/>).</summary>
    RunAssumptions AssumptionsOf(int sample);

    long Cts(int sample) => Dts(sample) + CompositionOffset(sample);

    /// <summary>Last sample whose DTS is at or before <paramref name="dts"/>, or -1 when the track is empty or starts later.</summary>
    int FindByDts(long dts);
}
