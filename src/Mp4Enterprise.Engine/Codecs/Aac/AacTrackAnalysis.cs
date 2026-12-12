using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Codecs.Aac;

/// <summary>One <see cref="ObservationHead"/> per sample, kept in 8192-entry blocks that are only allocated (and charged to the budget) for the parts of the track that were examined.</summary>
internal sealed class AacHeadStore
{
    public const int BlockSize = 8192;
    private readonly ObservationHead[]?[] blocks;

    public AacHeadStore(int sampleCount) => blocks = new ObservationHead[]?[(Math.Max(0, sampleCount) + BlockSize - 1) / BlockSize];

    /// <summary>Records a head; false when the block it belongs to could not be allocated within the state budget.</summary>
    public bool TrySet(int sample, ObservationHead head, AnalysisBudget budget)
    {
        var slot = sample / BlockSize;
        if ((uint)sample >= (uint)(blocks.Length * BlockSize)) return false;
        var block = blocks[slot];
        if (block is null)
        {
            if (!budget.TryReserveState((long)BlockSize * 4)) return false;
            block = blocks[slot] = new ObservationHead[BlockSize];
        }
        block[sample % BlockSize] = head;
        return true;
    }

    public ObservationHead Get(int sample)
    {
        if ((uint)sample >= (uint)(blocks.Length * BlockSize)) return default;
        return blocks[sample / BlockSize] is { } block ? block[sample % BlockSize] : default;
    }
}

/// <summary>What the AAC analyzer learned about one track: the configuration of each mp4a entry, the samples it examined, and the facts for the facts panel.</summary>
internal sealed class AacTrackAnalysis : ITrackAnalysis
{
    private readonly ITrackIndex index;
    private readonly IReadOnlyList<AacEpoch> epochs;
    private readonly int[] epochOfDescription;
    private readonly AacHeadStore heads;

    public AacTrackAnalysis(ITrackIndex index, IReadOnlyList<AacEpoch> epochs, int[] epochOfDescription, AacHeadStore heads,
        int samplesExamined, IReadOnlyList<AnalysisFact> facts)
    {
        this.index = index;
        this.epochs = epochs;
        this.epochOfDescription = epochOfDescription;
        this.heads = heads;
        SamplesAnalyzed = samplesExamined;
        Facts = facts;
    }

    public string Codec => "aac";
    public int SamplesAnalyzed { get; }
    public int EpochCount => epochs.Count;
    public IReadOnlyList<AnalysisFact> Facts { get; }
    public BitstreamColorEvidence? Color => null;
    public IReadOnlyList<AacEpoch> Epochs => epochs;

    public ObservationHead HeadAt(int sample)
    {
        var head = heads.Get(sample);
        return head.Epoch == 0 && head.Flags == ObservationFlags.None ? head with { Epoch = (ushort)Math.Max(0, EpochOf(sample)) } : head;
    }

    public string KindLabel(int sample) => heads.Get(sample).Examined ? "AAC" : "?";

    public string Summary(int sample)
    {
        if (!heads.Get(sample).Examined) return "";
        var epoch = EpochOf(sample);
        var text = epoch >= 0 ? epochs[epoch].Description : "";
        var size = Fmt.Size(index.Size(sample));
        return text.Length == 0 ? size : text + ", " + size;
    }

    public void DescribeSample(int sample, IMediaSource source, FieldRecorder recorder)
    {
        if ((uint)sample >= (uint)index.Count) return;
        var offset = index.Offset(sample);
        var size = index.Size(sample);
        var length = (int)Math.Min(size, int.MaxValue);
        recorder.Enter("aac_sample", "AAC sample", offset, length);
        recorder.Number("size", "Size", size, offset, length, Fmt.Size(size));
        var epoch = EpochOf(sample);
        if (size > 0 && epoch >= 0 && epochs[epoch].Peekable)
        {
            Span<byte> first = stackalloc byte[1];
            if (source.Read(offset, first) == 1)
            {
                var element = first[0] >> 5;
                recorder.Bits("first_element", "First element", (ulong)element, offset, 0, 3, AacTables.ElementName(element));
                if (element == 6) recorder.Bits("fill_count", "Fill element size", (ulong)((first[0] >> 1) & 0xF), offset, 3, 4, "15 means an escape byte follows");
                else if (element != 7) recorder.Bits("element_instance_tag", "Element instance tag", (ulong)((first[0] >> 1) & 0xF), offset, 3, 4);
            }
            else recorder.Note("The sample lies beyond the end of the file.");
        }
        recorder.Leave();
    }

    public void DescribeEpoch(int epoch, FieldRecorder recorder)
    {
        if ((uint)epoch >= (uint)epochs.Count) return;
        var entry = epochs[epoch];
        if (entry.EsdsPayload.Length == 0)
        {
            recorder.Note($"Sample entry {entry.DescriptionIndex} has no usable esds box.");
            return;
        }
        recorder.Note($"Sample entry {entry.DescriptionIndex}: the esds box is stored as {entry.Location}.");
        AacEsds.Read(entry.EsdsPayload, entry.EsdsOffset, recorder);
    }

    private int EpochOf(int sample)
    {
        if ((uint)sample >= (uint)index.Count) return -1;
        var description = index.DescriptionIndex(sample);
        return description >= 1 && description <= epochOfDescription.Length ? epochOfDescription[description - 1] : -1;
    }
}
