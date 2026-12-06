using Mp4Enterprise.Engine.Common;

namespace Mp4Enterprise.Engine.Formats.IsoBmff;

/// <summary>
/// Chunked, preallocation-free column store for one track's samples (about 35 bytes per sample): blocks of
/// 8192 entries are allocated on demand, never moved, and charged to the analysis budget, so a hostile sample
/// count cannot exhaust memory and appending never copies existing data.
/// Built once by the index stage through <see cref="TryAppend"/>/<see cref="AddChunk"/> (the moov tables first, then the
/// fragment runs), then treated as immutable.
/// </summary>
internal sealed class TrackIndex : ITrackIndex
{
    public const int BlockShift = 13;
    public const int BlockSize = 1 << BlockShift;
    private const int BlockMask = BlockSize - 1;
    private const int ChunkBlockShift = 12;
    private const int ChunkBlockSize = 1 << ChunkBlockShift;
    private const int ChunkBlockMask = ChunkBlockSize - 1;
    /// <summary>Bytes held by one block of sample columns.</summary>
    public const long SampleBlockBytes = BlockSize * (8L + 4 + 8 + 4 + 4 + 1 + 4 + 2);
    public const long ChunkBlockBytes = ChunkBlockSize * 32L;

    private readonly AnalysisBudget? budget;
    private readonly List<long[]> offsets = [];
    private readonly List<uint[]> sizes = [];
    private readonly List<long[]> dts = [];
    private readonly List<int[]> compositionOffsets = [];
    private readonly List<uint[]> durations = [];
    private readonly List<byte[]> flags = [];
    private readonly List<int[]> chunkOf = [];
    private readonly List<ushort[]> descriptions = [];
    private readonly List<ChunkInfo[]> chunks = [];

    public TrackIndex(uint timeScale, long declaredCount, AnalysisBudget? budget = null)
    {
        TimeScale = timeScale;
        DeclaredCount = declaredCount;
        this.budget = budget;
    }

    public int Count { get; private set; }
    public long DeclaredCount { get; private set; }
    public uint TimeScale { get; }
    public int ChunkCount { get; private set; }
    public bool HasUndeclaredSync { get; private set; }

    /// <summary>Appends the next sample; false means the state budget refused another block and the caller must stop and report partial coverage.</summary>
    public bool TryAppend(long offset, uint size, long decodeTime, int compositionOffset, uint duration, bool sync, int chunk, ushort descriptionIndex)
    {
        if ((Count & BlockMask) == 0)
        {
            if (budget is not null && !budget.TryReserveState(SampleBlockBytes)) return false;
            offsets.Add(new long[BlockSize]);
            sizes.Add(new uint[BlockSize]);
            dts.Add(new long[BlockSize]);
            compositionOffsets.Add(new int[BlockSize]);
            durations.Add(new uint[BlockSize]);
            flags.Add(new byte[BlockSize]);
            chunkOf.Add(new int[BlockSize]);
            descriptions.Add(new ushort[BlockSize]);
        }
        var block = Count >> BlockShift;
        var slot = Count & BlockMask;
        offsets[block][slot] = offset;
        sizes[block][slot] = size;
        dts[block][slot] = decodeTime;
        compositionOffsets[block][slot] = compositionOffset;
        durations[block][slot] = duration;
        flags[block][slot] = sync ? (byte)1 : (byte)0;
        chunkOf[block][slot] = chunk;
        descriptions[block][slot] = descriptionIndex;
        Count++;
        return true;
    }

    /// <summary>Adds the sample count a fragment track run declares, so <see cref="DeclaredCount"/> covers the fragments too.</summary>
    public void AddDeclared(long samples)
    {
        if (samples > 0) DeclaredCount = samples > long.MaxValue - DeclaredCount ? long.MaxValue : DeclaredCount + samples;
    }

    /// <summary>
    /// Makes room for the next chunk entry, so that the <see cref="AddChunk"/> that follows cannot fail. Call it before appending
    /// the samples of a chunk or run: a sample must never name a chunk that has no entry (the entry says where its values come
    /// from). False means the state budget refused the room; append no sample for that chunk and report partial coverage.
    /// </summary>
    public bool TryReserveChunk()
    {
        if (chunks.Count > ChunkCount >> ChunkBlockShift) return true;
        if (budget is not null && !budget.TryReserveState(ChunkBlockBytes)) return false;
        chunks.Add(new ChunkInfo[ChunkBlockSize]);
        return true;
    }

    /// <summary>What the file does not declare about a sample's run; nothing for a sample whose chunk has no entry.</summary>
    public RunAssumptions AssumptionsOf(int sample)
    {
        var chunk = ChunkOf(sample);
        return chunk >= 0 && chunk < ChunkCount ? Chunk(chunk).Assumed : RunAssumptions.None;
    }

    /// <param name="runBox">Box index of the trun a fragment run comes from; -1 for a chunk of the moov tables.</param>
    /// <param name="assumed">Values of a fragment run that were filled in rather than declared.</param>
    public bool AddChunk(long offset, int firstSample, int sampleCount, ushort descriptionIndex, int runBox = -1, RunAssumptions assumed = RunAssumptions.None)
    {
        if (!TryReserveChunk()) return false;
        chunks[ChunkCount >> ChunkBlockShift][ChunkCount & ChunkBlockMask] = new ChunkInfo(offset, firstSample, sampleCount, descriptionIndex, runBox, assumed);
        if ((assumed & RunAssumptions.Flags) != 0 && (sampleCount > 1 || (assumed & RunAssumptions.FirstFlagsDeclared) == 0)) HasUndeclaredSync = true;
        ChunkCount++;
        return true;
    }

    public long Offset(int sample) => offsets[sample >> BlockShift][sample & BlockMask];
    public uint Size(int sample) => sizes[sample >> BlockShift][sample & BlockMask];
    public long Dts(int sample) => dts[sample >> BlockShift][sample & BlockMask];
    public int CompositionOffset(int sample) => compositionOffsets[sample >> BlockShift][sample & BlockMask];
    public uint Duration(int sample) => durations[sample >> BlockShift][sample & BlockMask];
    public bool IsSync(int sample) => (flags[sample >> BlockShift][sample & BlockMask] & 1) != 0;
    public bool IsSyncDeclared(int sample)
    {
        // The chunk entry of a sample is added after its samples; until then (or for a chunkless test index) nothing is undeclared.
        var chunk = ChunkOf(sample);
        return chunk < 0 || chunk >= ChunkCount || !Chunk(chunk).SyncAssumed(sample);
    }
    public int ChunkOf(int sample) => chunkOf[sample >> BlockShift][sample & BlockMask];
    public ushort DescriptionIndex(int sample) => descriptions[sample >> BlockShift][sample & BlockMask];
    public ChunkInfo Chunk(int chunk) => chunks[chunk >> ChunkBlockShift][chunk & ChunkBlockMask];
    public long Cts(int sample) => Dts(sample) + CompositionOffset(sample);

    public int FindByDts(long time)
    {
        int low = 0, high = Count - 1, found = -1;
        while (low <= high)
        {
            var mid = (int)(((long)low + high) >> 1);
            if (Dts(mid) <= time) { found = mid; low = mid + 1; }
            else high = mid - 1;
        }
        return found;
    }
}
