using Mp4Enterprise.Engine.Common;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>
/// What the bitstream scan learned about each sample, in parallel columns of 15 bytes per sample. Blocks of 8192 samples are
/// allocated when the first sample inside them is recorded, and the memory is charged to the state budget, so a scan of a few
/// windows of a huge track costs only what it visited. A sample that was not recorded reads as the default (Unknown, not examined).
/// </summary>
internal sealed class AvcObservationStore
{
    public const int BlockSize = 8192;
    public const int BytesPerSample = 15;

    private sealed class Block
    {
        public readonly byte[] Kind = new byte[BlockSize];
        public readonly byte[] Flags = new byte[BlockSize];
        public readonly ushort[] Epoch = new ushort[BlockSize];
        public readonly ushort[] FrameNum = new ushort[BlockSize];
        public readonly int[] Poc = new int[BlockSize];
        public readonly byte[] Slices = new byte[BlockSize];
        public readonly ushort[] NalMask = new ushort[BlockSize];
        public readonly byte[] Refs = new byte[BlockSize];
        public readonly byte[] PicFlags = new byte[BlockSize];
    }

    private readonly Block?[] blocks;
    private readonly AnalysisBudget budget;

    public AvcObservationStore(int count, AnalysisBudget budget)
    {
        Count = Math.Max(count, 0);
        this.budget = budget;
        blocks = new Block?[(Count + BlockSize - 1) / BlockSize];
    }

    public int Count { get; }
    public int Examined { get; private set; }

    private Block? BlockFor(int sample, bool create)
    {
        if ((uint)sample >= (uint)Count) return null;
        var number = sample / BlockSize;
        var block = blocks[number];
        if (block is not null || !create) return block;
        if (!budget.TryReserveState((long)BlockSize * BytesPerSample)) return null;
        return blocks[number] = new Block();
    }

    /// <summary>Stores the result of a scanned sample. Returns false when the state budget refuses the memory for it.</summary>
    public bool Record(int sample, AvcSampleResult result, ushort epoch)
    {
        var block = BlockFor(sample, create: true);
        if (block is null) return false;
        var at = sample % BlockSize;
        var wasExamined = (block.Flags[at] & (byte)ObservationFlags.Examined) != 0;
        block.Kind[at] = (byte)result.Kind;
        block.Flags[at] = (byte)result.Flags;
        block.Epoch[at] = epoch;
        block.FrameNum[at] = result.FrameNum;
        block.Poc[at] = result.Poc;
        block.Slices[at] = (byte)result.SliceCount;
        block.NalMask[at] = result.NalMask;
        block.Refs[at] = result.Refs;
        block.PicFlags[at] = result.PicFlags;
        if (!wasExamined && result.Examined) Examined++;
        return true;
    }

    /// <summary>Marks a sample whose bytes could not be read at all (they lie beyond the end of the file): unknown, but known to be cut short.</summary>
    public bool RecordUnreadable(int sample)
    {
        var block = BlockFor(sample, create: true);
        if (block is null) return false;
        block.Flags[sample % BlockSize] = (byte)ObservationFlags.Incomplete;
        return true;
    }

    public ObservationHead Head(int sample)
    {
        var block = BlockFor(sample, create: false);
        if (block is null) return default;
        var at = sample % BlockSize;
        return new ObservationHead((SampleKind)block.Kind[at], (ObservationFlags)block.Flags[at], block.Epoch[at]);
    }

    public bool IsExamined(int sample) => Head(sample).Examined;

    public ushort FrameNum(int sample) => BlockFor(sample, false) is { } b ? b.FrameNum[sample % BlockSize] : (ushort)0;
    public int Poc(int sample) => BlockFor(sample, false) is { } b ? b.Poc[sample % BlockSize] : 0;
    public int Slices(int sample) => BlockFor(sample, false) is { } b ? b.Slices[sample % BlockSize] : 0;
    public ushort NalMask(int sample) => BlockFor(sample, false) is { } b ? b.NalMask[sample % BlockSize] : (ushort)0;
    public byte Refs(int sample) => BlockFor(sample, false) is { } b ? b.Refs[sample % BlockSize] : (byte)0;
    public byte PicFlags(int sample) => BlockFor(sample, false) is { } b ? b.PicFlags[sample % BlockSize] : (byte)0;
}
