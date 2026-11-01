using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Codecs;

/// <summary>Coarse picture/frame class of one sample, as far as its bitstream headers reveal it.</summary>
internal enum SampleKind : byte { Unknown = 0, Idr, I, P, B, Other, Audio }

[Flags]
internal enum ObservationFlags : byte
{
    None = 0,
    /// <summary>The sample's payload was read and its headers parsed. Unexamined samples are unknown, never "good".</summary>
    Examined = 1,
    /// <summary>Reading or parsing was cut short (end of file, budget, sample too small). Unknown, not invalid.</summary>
    Incomplete = 2,
    /// <summary>A deterministic violation was found in this sample; a finding names it.</summary>
    Damaged = 4,
    /// <summary>The codec marks this sample as usable for reference by other samples.</summary>
    Reference = 8,
    /// <summary>The slices of this sample disagree about their kind (for example I and P slices in one picture).</summary>
    MixedSlices = 16
}

/// <summary>
/// The codec-agnostic part of one sample's observation, small enough (4 bytes) to keep for every sample of a
/// long file. <see cref="Epoch"/> indexes a per-track table of parameter-set generations, because SPS/PPS can
/// change in-band. Codec-specific observations live beside it in the codec's own packed arrays.
/// </summary>
internal readonly record struct ObservationHead(SampleKind Kind, ObservationFlags Flags, ushort Epoch)
{
    public bool Examined => (Flags & ObservationFlags.Examined) != 0;
}

/// <summary>A named observation about the stream or its producer, shown in a facts panel ("profile", "High"; "producer", "x264 core 165").</summary>
internal sealed record AnalysisFact(string Group, string Name, string Value, string? Meaning = null);

/// <summary>Colour description as the bitstream itself states it (H.264 VUI plus SEI), for cross-checking against container metadata.</summary>
internal sealed record BitstreamColorInfo
{
    public bool HasVideoSignalType { get; init; }
    public bool HasColourDescription { get; init; }
    /// <summary>Values from H.273; 2 means unspecified, which is also what a decoder assumes when the VUI omits them.</summary>
    public int ColourPrimaries { get; init; } = 2;
    public int TransferCharacteristics { get; init; } = 2;
    public int MatrixCoefficients { get; init; } = 2;
    public bool FullRange { get; init; }
    public int BitDepthLuma { get; init; } = 8;
    public int BitDepthChroma { get; init; } = 8;
    public int ChromaFormatIdc { get; init; } = 1;
    public MasteringDisplay? MasteringDisplay { get; init; }
    public ContentLightLevel? ContentLight { get; init; }
    /// <summary>preferred_transfer_characteristics from the alternative transfer characteristics SEI (payloadType 147).</summary>
    public int? PreferredTransfer { get; init; }
    /// <summary>True when different parameter-set generations disagree about the colour description.</summary>
    public bool ChangesInStream { get; init; }
}

/// <summary>A track as the codec analyzers see it: its resolved sample table and sample entries.</summary>
internal sealed record TrackInfo(int Ordinal, uint TrackId, string HandlerType, uint TimeScale,
    ITrackIndex Index, IReadOnlyList<SampleEntryInfo> Entries)
{
    public SampleEntryInfo? Entry(ushort descriptionIndex) =>
        descriptionIndex >= 1 && descriptionIndex <= Entries.Count ? Entries[descriptionIndex - 1] : null;
}

/// <summary>Everything an analyzer needs for one track. <see cref="ByteBudget"/> is this track's share of the bitstream read budget.</summary>
internal sealed class TrackAnalysisContext(TrackInfo track, IMediaSource source, FindingSink findings,
    AnalysisBudget budget, BitstreamMode mode, long byteBudget, Action<double>? progress = null)
{
    public TrackInfo Track { get; } = track;
    public IMediaSource Source { get; } = source;
    public FindingSink Findings { get; } = findings;
    public AnalysisBudget Budget { get; } = budget;
    public BitstreamMode Mode { get; } = mode;
    public long ByteBudget { get; } = byteBudget;
    public void Progress(double fraction) => progress?.Invoke(Math.Clamp(fraction, 0, 1));
}

internal sealed record TrackAnalysisOutcome(ITrackAnalysis? Analysis, IReadOnlyList<CoverageEntry> Coverage);

/// <summary>What an analyzer learned about one track. Immutable once returned; views read it concurrently.</summary>
internal interface ITrackAnalysis
{
    /// <summary>Short codec name: "avc", "aac".</summary>
    string Codec { get; }
    /// <summary>How many samples the analyzer actually examined; the rest of the track was not looked at (budget, light mode) and stays unknown.</summary>
    int SamplesAnalyzed { get; }
    /// <summary>Safe for any sample index of the track, examined or not: a sample nobody looked at reports <c>Examined == false</c>.</summary>
    ObservationHead HeadAt(int sample);
    /// <summary>Short type label for list rows ("IDR", "I", "P", "B", "AAC"); "?" when the sample was not examined.</summary>
    string KindLabel(int sample);
    /// <summary>One line of per-sample detail for list rows ("frame_num 4, POC 8, 2 slices"); empty when unexamined.</summary>
    string Summary(int sample);
    /// <summary>Re-reads the sample's bytes and records every parsed field. Observation-derived verdicts are never recomputed here.</summary>
    void DescribeSample(int sample, IMediaSource source, FieldRecorder recorder);
    int EpochCount { get; }
    /// <summary>Records the parameter sets / configuration of one epoch.</summary>
    void DescribeEpoch(int epoch, FieldRecorder recorder);
    IReadOnlyList<AnalysisFact> Facts { get; }
    BitstreamColorInfo? Color { get; }
}

/// <summary>Replaceable per-codec analysis, selected by sample-entry type. A codec nobody handles is reported as skipped, never as clean.</summary>
internal interface ICodecAnalyzer
{
    string Name { get; }
    bool Handles(string sampleEntryType);
    TrackAnalysisOutcome Analyze(TrackAnalysisContext context);
}
