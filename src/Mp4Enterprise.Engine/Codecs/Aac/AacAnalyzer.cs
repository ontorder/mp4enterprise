using System.Globalization;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Codecs.Aac;

/// <summary>
/// Analyzes the AAC audio of one track: the configuration in each mp4a sample entry (esds descriptor chain and AudioSpecificConfig),
/// how the container's sample sizes and durations agree with it, and the first bytes of the frames when payload scanning is on.
/// </summary>
internal sealed class AacAnalyzer : ICodecAnalyzer
{
    public const string Stage = "bitstream";
    public const string Scope = "aac-samples";
    /// <summary>Sample entries beyond this many mp4a entries are not analysed (a track normally has one).</summary>
    public const int MaxEpochs = 32;

    public string Name => "aac";
    public bool Handles(string sampleEntryType) => sampleEntryType == "mp4a";

    public TrackAnalysisOutcome Analyze(TrackAnalysisContext context) => Analyze(context, null);

    /// <param name="context">The track, its source and budgets.</param>
    /// <param name="firstEditMediaTime">media_time (in media timescale ticks) of the first non-empty edit when the caller has read the edit list; it is shown as the encoder delay.</param>
    public TrackAnalysisOutcome Analyze(TrackAnalysisContext context, long? firstEditMediaTime) =>
        new AacRun(context, firstEditMediaTime).Execute();
}

/// <summary>The state of one analysis of one track.</summary>
internal sealed class AacRun
{
    private const int CheckInterval = 4096;
    private const int PeekBytes = 8;

    private sealed class Totals
    {
        public long Visited;
        public long Samples;
        public long Bytes;
        public long Ticks;
    }

    private readonly TrackAnalysisContext context;
    private readonly long? firstEditMediaTime;
    private readonly TrackInfo track;
    private readonly ITrackIndex index;
    private readonly FindingSink sink;
    private readonly EntityKey trackKey;
    private readonly List<AacEpoch> epochs = [];
    private readonly List<CoverageEntry> coverage = [];
    private int[] epochOfDescription = [];
    private Totals[] totals = [];
    private long unmapped;
    private int visited;
    private string? containerStopped;

    public AacRun(TrackAnalysisContext context, long? firstEditMediaTime)
    {
        this.context = context;
        this.firstEditMediaTime = firstEditMediaTime;
        track = context.Track;
        index = track.Index;
        sink = context.Findings;
        trackKey = EntityKey.Track(track.Ordinal);
    }

    public TrackAnalysisOutcome Execute()
    {
        BuildEpochs();
        if (epochs.Count == 0)
            return new TrackAnalysisOutcome(null, [Entry(CoverageState.Skipped, "other-sample-entry", "The track has no mp4a sample entry.")]);

        var heads = new AacHeadStore(index.Count);
        ContainerPass();
        CheckBitrates();
        var peek = PeekPass(heads);
        BuildCoverage(peek);

        var primary = AacFacts.Primary(epochs);
        var measure = new AacMeasure(totals[primary.Index].Samples, totals[primary.Index].Bytes, totals[primary.Index].Ticks);
        var facts = AacFacts.Build(epochs, track.TimeScale, measure, firstEditMediaTime);
        context.Progress(1);
        return new TrackAnalysisOutcome(new AacTrackAnalysis(index, epochs.ToArray(), epochOfDescription, heads, peek.Examined, facts), coverage);
    }

    private void BuildEpochs()
    {
        var largest = 0;
        foreach (var entry in track.Entries) largest = Math.Max(largest, entry.DescriptionIndex);
        epochOfDescription = new int[Math.Clamp(largest, 0, ushort.MaxValue)];
        Array.Fill(epochOfDescription, -1);
        foreach (var entry in track.Entries)
        {
            var slot = entry.DescriptionIndex - 1;
            if (entry.Type != "mp4a" || epochs.Count >= AacAnalyzer.MaxEpochs || (uint)slot >= (uint)epochOfDescription.Length || epochOfDescription[slot] >= 0) continue;
            epochs.Add(AacEpochReader.Read(entry, epochs.Count, track.TimeScale, context.Source, sink, trackKey));
            epochOfDescription[slot] = epochs.Count - 1;
        }
        totals = new Totals[epochs.Count];
        for (var i = 0; i < totals.Length; i++) totals[i] = new Totals();
    }

    private int EpochOf(int sample)
    {
        var description = index.DescriptionIndex(sample);
        return description >= 1 && description <= epochOfDescription.Length ? epochOfDescription[description - 1] : -1;
    }

    private EntityKey SampleKey(int sample) => EntityKey.Sample(track.Ordinal, sample + 1L);

    /// <summary>Visits every sample by its index numbers only: no file reads, so it covers the whole track however long it is.</summary>
    private void ContainerPass()
    {
        var count = index.Count;
        var last = count - 1;
        var budget = context.Budget;
        for (var i = 0; i < count; i++)
        {
            if ((i & (CheckInterval - 1)) == CheckInterval - 1)
            {
                if (budget.ShouldStop())
                {
                    containerStopped = budget.ExhaustedReason ?? "time-budget";
                    visited = i;
                    return;
                }
                context.Progress(0.5 * i / count);
            }

            var number = EpochOf(i);
            if (number < 0)
            {
                unmapped++;
                continue;
            }
            var total = totals[number];
            total.Visited++;
            var epoch = epochs[number];
            if (!epoch.Analysed) continue;

            var size = index.Size(i);
            var duration = index.Duration(i);
            total.Samples++;
            total.Bytes += size;
            total.Ticks += duration;
            if (size < AacRules.MinFrameBytes) ReportEmpty(i, size);
            if (epoch.MaxFrameBytes > 0 && size > epoch.MaxFrameBytes) ReportTooLarge(i, size, epoch);
            if (epoch.BufferSizeDb > 0 && size > epoch.BufferSizeDb) ReportBufferExceeded(i, size, epoch);
            if (i != last && epoch.ExpectedDenominator > 0 && !AacConsistency.IsRegularDuration(duration, epoch.ExpectedNumerator, epoch.ExpectedDenominator))
                ReportDuration(i, duration, epoch);
        }
        visited = count;
    }

    private void ReportEmpty(int sample, uint size)
    {
        var key = SampleKey(sample);
        if (sink.Hit(AacRules.SampleEmpty, key))
            sink.Example(AacRules.SampleEmpty, key, $"Sample {sample + 1} is {size} byte(s); an AAC frame needs at least {AacRules.MinFrameBytes}.", index.Offset(sample),
                evidence: [new EvidenceItem("size", size + " bytes")]);
    }

    private void ReportTooLarge(int sample, uint size, AacEpoch epoch)
    {
        var key = SampleKey(sample);
        if (sink.Hit(AacRules.SampleTooLarge, key))
            sink.Example(AacRules.SampleTooLarge, key,
                $"Sample {sample + 1} is {size} bytes; an AAC frame of {epoch.Config!.ChannelCount} channel(s) stays below {epoch.MaxFrameBytes} bytes.", index.Offset(sample),
                evidence: [new EvidenceItem("size", size + " bytes"), new EvidenceItem("limit", epoch.MaxFrameBytes + " bytes")]);
    }

    private void ReportBufferExceeded(int sample, uint size, AacEpoch epoch)
    {
        var key = SampleKey(sample);
        if (sink.Hit(AacRules.BufferSizeExceeded, key))
            sink.Example(AacRules.BufferSizeExceeded, key,
                $"Sample {sample + 1} is {size} bytes but the esds states a decoder buffer of {epoch.BufferSizeDb} bytes.", index.Offset(sample),
                evidence: [new EvidenceItem("size", size + " bytes"), new EvidenceItem("bufferSizeDB", epoch.BufferSizeDb + " bytes")]);
    }

    private void ReportDuration(int sample, uint duration, AacEpoch epoch)
    {
        var key = SampleKey(sample);
        if (!sink.Hit(AacRules.FrameDurationUnexpected, key)) return;
        var expected = AacConsistency.DurationText(epoch.ExpectedNumerator, epoch.ExpectedDenominator);
        sink.Example(AacRules.FrameDurationUnexpected, key,
            $"Sample {sample + 1} lasts {duration} ticks; expected {expected} ticks ({epoch.Config!.FrameLength} samples at a timescale of {track.TimeScale}).", index.Offset(sample),
            evidence: [new EvidenceItem("duration", duration + " ticks"), new EvidenceItem("expected", expected + " ticks")]);
    }

    /// <summary>Compares the bit rate stated in the esds with the one the sample sizes and durations give.</summary>
    private void CheckBitrates()
    {
        if (containerStopped is not null || track.TimeScale == 0) return;
        foreach (var epoch in epochs)
        {
            var total = totals[epoch.Index];
            if (!epoch.Analysed || epoch.Esds is not { } info || total.Samples < AacRules.BitrateMinSamples || total.Ticks <= 0) continue;
            var measured = total.Bytes * 8.0 * track.TimeScale / total.Ticks;
            string? stated = null;
            if (info.AvgBitrate > 0 && AacConsistency.RateFactor(measured, info.AvgBitrate) > AacRules.BitrateFactor)
                stated = "average";
            else if (info.AvgBitrate == 0 && info.MaxBitrate > 0 && measured > info.MaxBitrate * (double)AacRules.BitrateFactor)
                stated = "maximum";
            if (stated is null) continue;

            var value = stated == "average" ? info.AvgBitrate : info.MaxBitrate;
            sink.Report(AacRules.BitrateMismatch, trackKey,
                $"Sample entry {epoch.DescriptionIndex} states a {stated} bit rate of {AacTables.BitRateText(value)}, but its {total.Samples} samples measure {AacTables.BitRateText(measured)}.",
                epoch.EsdsOffset >= 0 ? epoch.EsdsOffset : null, evidence:
                [
                    new EvidenceItem("stated", value + " bit/s"),
                    new EvidenceItem("measured", measured.ToString("0", CultureInfo.InvariantCulture) + " bit/s")
                ]);
        }
    }

    private readonly record struct PeekResult(bool Off, long Targets, int Examined, int Incomplete, string? StoppedBy);

    /// <summary>Reads the first bytes of the frames the sample plan selects and marks them examined; skipped entirely when payload scanning is off.</summary>
    private PeekResult PeekPass(AacHeadStore heads)
    {
        long targets = 0;
        foreach (var epoch in epochs)
            if (epoch.Peekable) targets += totals[epoch.Index].Samples;
        if (targets == 0) return new PeekResult(false, 0, 0, 0, null);
        if (context.Mode == BitstreamMode.Off) return new PeekResult(true, targets, 0, 0, null);
        if (containerStopped is not null) return new PeekResult(false, targets, 0, 0, containerStopped);

        var budget = context.Budget;
        var plan = SamplePlan.Create(index, context.ByteBudget, context.Mode == BitstreamMode.Full);
        var reader = new PageReader(context.Source, 4096, budget);
        var buffer = new byte[PeekBytes];
        var examined = 0;
        var incomplete = 0;
        var iterations = 0;
        string? stopped = null;
        foreach (var window in plan)
        {
            for (var i = window.First; i < window.End && stopped is null; i++)
            {
                if ((++iterations & (CheckInterval - 1)) == 0)
                {
                    if (budget.ShouldStop()) { stopped = budget.ExhaustedReason ?? "time-budget"; break; }
                    context.Progress(0.5 + 0.5 * i / Math.Max(1, index.Count));
                }

                var number = EpochOf(i);
                if (number < 0 || !epochs[number].Peekable) continue;
                var size = index.Size(i);
                var wanted = (int)Math.Min(size, PeekBytes);
                var read = wanted == 0 ? 0 : reader.Read(index.Offset(i), buffer.AsSpan(0, wanted));
                ObservationHead head;
                if (wanted > 0 && read == wanted)
                {
                    head = new ObservationHead(SampleKind.Audio, ObservationFlags.Examined, (ushort)number);
                    examined++;
                }
                else
                {
                    head = new ObservationHead(SampleKind.Audio, ObservationFlags.Incomplete, (ushort)number);
                    incomplete++;
                }
                if (!heads.TrySet(i, head, budget)) { stopped = "state-budget"; break; }
            }
            if (stopped is not null) break;
        }
        return new PeekResult(false, targets, examined, incomplete, stopped);
    }

    private CoverageEntry Entry(CoverageState state, string reason, string detail, bool degrades = true) =>
        new(AacAnalyzer.Stage, track.Ordinal, AacAnalyzer.Scope, state, reason, degrades) { Detail = detail };

    private static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private void BuildCoverage(PeekResult peek)
    {
        var count = index.Count;
        if (count == 0)
        {
            coverage.Add(Entry(CoverageState.Skipped, "no-samples", "The track has no samples."));
            return;
        }

        var analysed = epochs.Count(e => e.Analysed);
        var unanalysedState = analysed > 0 ? CoverageState.Partial : CoverageState.Skipped;
        foreach (var group in epochs.Where(e => !e.Analysed).GroupBy(e => e.SkipReason!))
        {
            var samples = group.Sum(e => totals[e.Index].Visited);
            var why = AacFacts.ReasonText(group.Key);
            coverage.Add(Entry(unanalysedState, group.Key, $"{Count(samples)} of {Count(count)} samples use a sample entry that was not analysed" + (why.Length > 0 ? $" ({why})." : ".")));
        }
        if (unmapped > 0)
            coverage.Add(Entry(unanalysedState, "other-sample-entry", $"{Count(unmapped)} of {Count(count)} samples use a sample entry that is not an analysed mp4a entry."));

        if (containerStopped is not null)
            coverage.Add(Entry(CoverageState.Partial, containerStopped, $"Checked {Count(visited)} of {Count(count)} samples before the budget ran out."));
        if (index.DeclaredCount > count)
            coverage.Add(Entry(CoverageState.Partial, "sample-table-truncated", $"The sample table declares {Count(index.DeclaredCount)} samples but only {Count(count)} could be read."));

        if (peek.Off)
        {
            coverage.Add(Entry(CoverageState.Skipped, "payload-scan-off", "Frame payloads were not read because payload scanning is off; sizes and timing were checked.", degrades: false));
        }
        else if (context.Mode != BitstreamMode.Off)
        {
            if (peek.StoppedBy is not null && containerStopped is null)
                coverage.Add(Entry(CoverageState.Partial, peek.StoppedBy, $"Examined {Count(peek.Examined + peek.Incomplete)} of {Count(peek.Targets)} frames before stopping."));
            else if (peek.StoppedBy is null && peek.Examined + peek.Incomplete < peek.Targets)
                coverage.Add(Entry(CoverageState.Partial, "byte-budget", $"Examined {Count(peek.Examined + peek.Incomplete)} of {Count(peek.Targets)} frames; the rest exceed the read budget."));

            long notInspected = 0;
            foreach (var epoch in epochs)
                if (epoch.Analysed && !epoch.Peekable) notInspected += totals[epoch.Index].Samples;
            if (notInspected > 0)
                coverage.Add(Entry(CoverageState.Partial, "unsupported-profile", $"{Count(notInspected)} frames use an audio object type whose frames are not inspected; only sizes and timing were checked."));
        }

        if (coverage.Count == 0) coverage.Add(CoverageEntry.Complete(AacAnalyzer.Stage, track.Ordinal, AacAnalyzer.Scope));
    }
}
