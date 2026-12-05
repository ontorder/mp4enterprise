namespace Mp4Enterprise.Engine.Formats.IsoBmff;

/// <summary>
/// A run of samples stored contiguously in the file: one chunk of stsc/stco expanded, or one track run (trun) of a movie
/// fragment. Offsets are absolute file offsets. <see cref="RunBox"/> is the box index of the trun for a fragment run and -1
/// for a chunk described by the tables in moov. <see cref="Assumed"/> says which values of a fragment run were not declared by
/// the file (neither trun, tfhd nor trex) and were filled in by the index.
/// </summary>
internal readonly record struct ChunkInfo(long Offset, int FirstSample, int SampleCount, ushort DescriptionIndex, int RunBox = -1,
    RunAssumptions Assumed = RunAssumptions.None)
{
    public bool IsFragmentRun => RunBox >= 0;

    /// <summary>True when the sync state of a sample of this run was filled in rather than declared.</summary>
    public bool SyncAssumed(int sample) =>
        (Assumed & RunAssumptions.Flags) != 0 && !(sample == FirstSample && (Assumed & RunAssumptions.FirstFlagsDeclared) != 0);
}

/// <summary>Values of a fragment run that the file does not declare, so the index filled them in.</summary>
[Flags]
internal enum RunAssumptions : byte
{
    None = 0,
    /// <summary>No sample flags in trun, tfhd or trex: the samples are indexed as sync samples, which nothing in the file says.</summary>
    Flags = 1,
    /// <summary>The first sample's flags come from first_sample_flags, so only the following samples are assumed.</summary>
    FirstFlagsDeclared = 2,
    /// <summary>No sample_description_index in tfhd or trex: the first sample entry is used.</summary>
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
    /// <summary>True when stss lists the sample, or when the track has no stss (every sample is then a sync sample).</summary>
    bool IsSync(int sample);
    /// <summary>False when the sync state of a fragment sample was filled in because no sample flags apply to it (see <see cref="RunAssumptions.Flags"/>).</summary>
    bool IsSyncDeclared(int sample);
    int ChunkOf(int sample);
    ushort DescriptionIndex(int sample);

    int ChunkCount { get; }
    ChunkInfo Chunk(int chunk);

    long Cts(int sample) => Dts(sample) + CompositionOffset(sample);

    /// <summary>Last sample whose DTS is at or before <paramref name="dts"/>, or -1 when the track is empty or starts later.</summary>
    int FindByDts(long dts);
}
