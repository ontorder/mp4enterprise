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

/// <summary>
/// Where a value applies: <see cref="First"/> and <see cref="Last"/> are zero-based sample indexes, <see cref="Scanned"/> counts the
/// samples of the stretch that were examined and took part. Nothing is claimed about the samples in between that were not scanned.
/// </summary>
internal readonly record struct SampleSpan(int First, int Last, int Scanned)
{
    /// <summary>The span as facts, notes and findings word it; sample numbers are shown one-based.</summary>
    public string Text
    {
        get
        {
            var first = Fmt.Dec(First + 1L);
            var last = Fmt.Dec(Last + 1L);
            if (First == Last) return "sample " + first;
            if (Scanned == Last - First + 1) return $"samples {first}-{last}";
            return $"{Fmt.Dec(Scanned)} scanned sample(s) between sample {first} and sample {last}";
        }
    }
}

/// <summary>What one SPS declares about colour. A null member is not declared by the stream; no default stands in for it.</summary>
internal sealed record VuiColour(bool VuiPresent, bool SignalTypePresent, int? VideoFormat, bool? FullRange,
    bool DescriptionPresent, int? Primaries, int? Transfer, int? Matrix)
{
    /// <summary>
    /// The VUI ends before its colour fields were read. Every other member is then false or null, apart from <see cref="VuiPresent"/>:
    /// the tool does not know what the stream declares. Never compared, shown as "not readable".
    /// </summary>
    public bool Cut { get; init; }
}

/// <summary>A stretch of scanned samples of one sample entry whose SPS declares the same colour, bit depths and chroma format.</summary>
/// <param name="Entry">One-based sample description index.</param>
internal sealed record ColourRun(int Entry, SampleSpan Span, VuiColour Vui,
    int BitDepthLuma, int BitDepthChroma, int ChromaFormatIdc);

/// <summary>A stretch of samples of one sample entry that carry an SEI message with the same value. The tool does not state how long a message persists.</summary>
/// <param name="Entry">One-based sample description index.</param>
internal sealed record SeiRun<T>(int Entry, SampleSpan Span, T Value);

/// <summary>Colour and HDR declarations of the bitstream (H.264 VUI and SEI) with the samples they apply to, for cross-checking against container metadata.</summary>
internal sealed record BitstreamColorEvidence
{
    public IReadOnlyList<ColourRun> Colour { get; init; } = [];
    /// <summary>Mastering display values hold arrays: compare them element by element, never with record equality.</summary>
    public IReadOnlyList<SeiRun<MasteringDisplay>> Mastering { get; init; } = [];
    public IReadOnlyList<SeiRun<ContentLightLevel>> ContentLight { get; init; } = [];
    /// <summary>preferred_transfer_characteristics of the alternative transfer characteristics SEI (payload type 147).</summary>
    public IReadOnlyList<SeiRun<int>> PreferredTransfer { get; init; } = [];
    /// <summary>True exactly when every sample of the track was examined: the coverage entry of the sample scan is Complete.</summary>
    public bool ScanComplete { get; init; }
    /// <summary>Scanned samples with a slice whose PPS, or the SPS that PPS names, is not known; they are in no colour run.</summary>
    public int UnresolvedSamples { get; init; }
    /// <summary>Scanned samples with SEI data that was not read completely.</summary>
    public int SeiUnparsedSamples { get; init; }
    /// <summary>True when any of the four lists above stopped at its limit.</summary>
    public bool RunsTruncated { get; init; }
    /// <summary>Sample entries (description indexes) whose samples were parsed with a NAL length size the file does not declare.</summary>
    public IReadOnlyList<int> HypothesisedEntries { get; init; } = [];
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
    /// <summary>
    /// What the bitstream declares about colour and HDR. Null only when the analyzer looked at every sample and found nothing, or when
    /// the codec has no such declarations. A scan that did not finish hands out evidence with <see cref="BitstreamColorEvidence.ScanComplete"/>
    /// false, also when it is empty: "not looked" must not read as "nothing there".
    /// </summary>
    BitstreamColorEvidence? Color { get; }
}

/// <summary>Replaceable per-codec analysis, selected by sample-entry type. A codec nobody handles is reported as skipped, never as clean.</summary>
internal interface ICodecAnalyzer
{
    string Name { get; }
    bool Handles(string sampleEntryType);
    TrackAnalysisOutcome Analyze(TrackAnalysisContext context);
}
