namespace Mp4Enterprise.Engine.Formats.IsoBmff;

/// <summary>A run of samples stored contiguously in the file (one entry of stsc/stco expanded). Offsets are absolute file offsets.</summary>
internal readonly record struct ChunkInfo(long Offset, int FirstSample, int SampleCount, ushort DescriptionIndex);

/// <summary>
/// Read-only view of one track's sample table as resolved from stts/ctts/stsz/stsc/stco/stss. Samples are
/// addressed by zero-based index in decode order; every user-visible number is index + 1. The index is immutable
/// once published: stages that learn something later (bitstream scan, statistics) add their own layers and never
/// edit it. Positions that may be wrong in a damaged file (offsets past EOF, zero sizes) are reported as stored;
/// judging them is the validators' job, not the index's.
/// </summary>
internal interface ITrackIndex
{
    /// <summary>Samples actually present in the index.</summary>
    int Count { get; }
    /// <summary>Sample count declared by stsz; larger than <see cref="Count"/> when the table was cut short or capped.</summary>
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
    int ChunkOf(int sample);
    ushort DescriptionIndex(int sample);

    int ChunkCount { get; }
    ChunkInfo Chunk(int chunk);

    long Cts(int sample) => Dts(sample) + CompositionOffset(sample);

    /// <summary>Last sample whose DTS is at or before <paramref name="dts"/>, or -1 when the track is empty or starts later.</summary>
    int FindByDts(long dts);
}
