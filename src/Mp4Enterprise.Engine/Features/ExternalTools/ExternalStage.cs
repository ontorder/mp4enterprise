using System.Globalization;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Features.ExternalTools;

/// <summary>One process run with what it was for. <see cref="Track"/> is 0 for runs about the whole file.</summary>
internal sealed record ToolRunRecord(string Purpose, int Track, ToolRun Run);

/// <summary>Totals over the packets FFprobe delivered for one stream, and how they compare with the samples of its track.</summary>
internal sealed record PacketTotals(long Count, long Bytes, long Key, long FlaggedCorrupt)
{
    /// <summary>Packets held against the sample with the same number.</summary>
    public long Compared { get; init; }
    public long Mismatched { get; init; }
    /// <summary>Zero-based sample of the first difference, or -1.</summary>
    public long FirstMismatch { get; init; } = -1;
    /// <summary>Packets not compared because the file does not declare where the sample belongs, or the tool printed no position or size.</summary>
    public long NotJudged { get; init; }
}

/// <summary>
/// One stream as FFprobe reported it and the track it was matched to (0 when none). <see cref="Association"/> says how:
/// track-id, id-not-reported, no-track-with-id or ambiguous-id. An unmatched stream is kept; it is never attached to a guess.
/// </summary>
internal sealed record StreamRecord(ProbeStream Stream, int Track, string Association)
{
    public PacketTotals? Packets { get; init; }
}

/// <summary>
/// One decode run of one track. <see cref="StartSeconds"/> is null for a run over the whole stream; otherwise it is a
/// timestamp in the stream's own timeline, which need not start at zero.
/// </summary>
internal sealed record DecodeRecord(int Track, int StreamIndex, double? StartSeconds, double? DurationSeconds, DecodeOutcome Outcome, int RunIndex)
{
    /// <summary>The run started after the stream's first timestamp, so messages may stem from starting there.</summary>
    public bool Seeked { get; init; }
    /// <summary>The tool exited with code zero and said it reached the end of the requested range.</summary>
    public bool Finished => Outcome.Run.ExitedZero && Outcome.ReachedEnd;
    /// <summary>The run finished and the tool reported decoded output. A finished run without output shows nothing about the range.</summary>
    public bool Decoded => Finished && Outcome.ProducedOutput;
}

/// <summary>
/// Everything the external tools reported for one analysis. These are observations of named tool builds, kept apart from
/// the native model: no view derives a sample position, a time or a codec fact from them.
/// </summary>
internal sealed record ExternalResult
{
    public ProbeMode Probe { get; init; }
    public DecodeMode Decode { get; init; }
    public IReadOnlyList<ToolAvailability> Tools { get; init; } = [];
    public IReadOnlyList<ToolRunRecord> Runs { get; init; } = [];
    public IReadOnlyList<StreamRecord> Streams { get; init; } = [];
    public ProbeFormat? Format { get; init; }
    public IReadOnlyList<DecodeRecord> Decodes { get; init; } = [];
    public IReadOnlyList<CoverageEntry> Coverage { get; init; } = [];
    public FrozenFindings Findings { get; init; } = FrozenFindings.Empty;
    public bool Cancelled { get; init; }

    public bool Requested => Probe != ProbeMode.Off || Decode != DecodeMode.Off;

    /// <summary>For a snapshot built without the stage (nothing requested, nothing stated).</summary>
    public static ExternalResult Empty { get; } = new();
}

/// <summary>
/// Runs the requested external probe and decode checks after the native analysis and turns what the tools said into
/// findings and coverage. A tool that is missing, fails, hangs or is cancelled never fails the analysis: it leaves a
/// coverage entry that says what was not observed. A tool that reports nothing leaves coverage, never a verdict.
/// </summary>
internal static class ExternalStage
{
    public const string ProbeStage = "probe";
    public const string DecodeStage = "decode";
    public const string StreamsScope = "streams";
    public const string PacketsScope = "packets";
    public const string CrossCheckScope = "packet-cross-check";
    public const string DecodeScope = "decode";
    private const int MaxStreams = 256;
    private const int MaxMessageEvidence = 8;
    /// <summary>Most decode runs one analysis starts, so a file with very many tracks cannot multiply the work without bound.</summary>
    public const int MaxDecodeRuns = 256;

    /// <summary>The entries of an analysis that asked for no external tool: stated, so that nobody reads the header checks as a decode.</summary>
    public static ExternalResult NotRequested { get; } = new()
    {
        Coverage =
        [
            new CoverageEntry(ProbeStage, 0, StreamsScope, CoverageState.Skipped, "not-requested", false)
            { Detail = "No external probe was requested; nothing here was compared with FFprobe." },
            new CoverageEntry(DecodeStage, 0, DecodeScope, CoverageState.Skipped, "not-requested", false)
            { Detail = "Decode validation was not requested; no frame or audio block was decoded." }
        ]
    };

    /// <summary>The entries of an analysis that was cancelled before the tools could run.</summary>
    public static ExternalResult NotRun(ExternalToolsPlan plan, string reason)
    {
        List<CoverageEntry> coverage = [new CoverageEntry(ProbeStage, 0, StreamsScope, CoverageState.Skipped, reason)];
        if (plan.Probe == ProbeMode.Packets) coverage.Add(new CoverageEntry(ProbeStage, 0, PacketsScope, CoverageState.Skipped, reason));
        if (plan.Decode != DecodeMode.Off) coverage.Add(new CoverageEntry(DecodeStage, 0, DecodeScope, CoverageState.Skipped, reason));
        return new ExternalResult { Probe = plan.Probe, Decode = plan.Decode, Tools = Configured(plan).Select(NotIdentified).ToList(), Coverage = coverage };
    }

    public static ExternalResult Run(ExternalToolsPlan? plan, MovieModel movie, IndexResult index, string path, AnalysisBudget budget,
        long maxPackets, IProgress<StageEvent>? progress = null)
    {
        if (plan is null || !plan.Requested) return NotRequested;
        plan.Validate();
        return new Runner(plan, movie, index, path, budget, maxPackets, progress).Run();
    }

    /// <summary>The executables this analysis was given for what it was asked to do.</summary>
    private static IEnumerable<IExternalTool> Configured(ExternalToolsPlan plan)
    {
        if (plan.Prober is { } prober) yield return prober;
        if (plan.Decode != DecodeMode.Off && plan.Decoder is { } decoder) yield return decoder;
    }

    /// <summary>A configured tool the analysis never got to: nothing was read or run, so nothing is claimed about it.</summary>
    private static ToolAvailability NotIdentified(IExternalTool tool) =>
        new(tool.Role, tool.Path, null, "not-identified", "The analysis ended before this tool was needed; the executable was neither read nor run.");

    private sealed class Runner(ExternalToolsPlan plan, MovieModel movie, IndexResult index, string path, AnalysisBudget budget,
        long maxPackets, IProgress<StageEvent>? progress)
    {
        private readonly FindingSink sink = new();
        private readonly List<CoverageEntry> coverage = [];
        private readonly List<ToolRunRecord> runs = [];
        private readonly List<DecodeRecord> decodes = [];
        /// <summary>What identifying a tool established, and whether it was given less time than a tool run may take because the analysis had less left.</summary>
        private sealed record Identification(ToolAvailability Availability, bool CutShort);

        private readonly Dictionary<IExternalTool, Identification> identified = new(ReferenceEqualityComparer.Instance);
        private List<StreamRecord> streams = [];
        private ProbeFormat? format;
        private bool cancelled;

        public ExternalResult Run()
        {
            var streamsKnown = ProbeStreams();
            if (plan.Probe == ProbeMode.Packets) ProbePackets(streamsKnown);
            if (plan.Decode != DecodeMode.Off) Decode(streamsKnown);
            return new ExternalResult
            {
                Probe = plan.Probe,
                Decode = plan.Decode,
                Tools = Configured(plan).Select(tool => identified.TryGetValue(tool, out var known) ? known.Availability : NotIdentified(tool)).ToList(),
                Runs = runs,
                Streams = streams,
                Format = format,
                Decodes = decodes,
                Coverage = coverage,
                Findings = sink.Freeze(),
                Cancelled = cancelled
            };
        }

        // ---- probe: streams ----

        /// <summary>True when FFprobe listed the streams and exited cleanly, so stream numbers and the track matching can be relied on for the later runs.</summary>
        private bool ProbeStreams()
        {
            if (plan.Prober is not { } prober)
            {
                coverage.Add(new CoverageEntry(ProbeStage, 0, StreamsScope, CoverageState.Skipped, "tool-not-configured") { Detail = NotConfigured("FFprobe") });
                return false;
            }
            if (Stop() is { } stop)
            {
                coverage.Add(new CoverageEntry(ProbeStage, 0, StreamsScope, CoverageState.Skipped, stop));
                return false;
            }
            if (Unusable(prober, "FFprobe") is { } missing)
            {
                coverage.Add(new CoverageEntry(ProbeStage, 0, StreamsScope, CoverageState.Skipped, missing.Reason) { Detail = missing.Detail });
                return false;
            }
            // Identifying the tool drew on the same time as the run that follows. When it used all that was left, no run starts.
            if (Stop() is { } spent)
            {
                coverage.Add(new CoverageEntry(ProbeStage, 0, StreamsScope, CoverageState.Skipped, spent)
                { Detail = $"FFprobe was identified, but it was not run ({spent.Replace('-', ' ')}): identifying it used the time the analysis had left." });
                return false;
            }
            var identity = identified[prober].Availability.Identity!;
            Say(ProbeStage, 0, StageEventKind.Started, $"{Named(identity)}: listing the streams");
            var collector = new StreamCollector();
            var timeout = Allowance();
            var outcome = prober.Probe(new ProbeRequest(path, false, timeout, plan.StallTimeout, 0), collector, budget.Token);
            Record("probe-streams", 0, outcome.Run);
            format = collector.Container;
            streams = Associate(collector.Streams);
            Say(ProbeStage, 0, StageEventKind.Finished, $"ffprobe {Ended(outcome.Run, timeout)}; {Fmt(streams.Count)} stream(s)");

            if (!outcome.Run.ExitedZero)
            {
                coverage.Add(new CoverageEntry(ProbeStage, 0, StreamsScope, CoverageState.Partial, Reason(outcome.Run, timeout))
                { Detail = $"FFprobe {Ended(outcome.Run, timeout)} while listing the streams; its stream list is not used for the other external checks." });
                ReportFailure(ExternalRules.ProbeFailed, EntityKey.File, "FFprobe", "listing the streams", outcome.Run);
                return false;
            }
            // An exit code of zero does not make the listing whole: the output must also have been understood to its end.
            if ((Malformed(outcome) ?? (format is null ? "it printed no format record, which closes a complete listing" : null)) is { } malformed)
            {
                coverage.Add(new CoverageEntry(ProbeStage, 0, StreamsScope, CoverageState.Partial, "tool-output-malformed")
                { Detail = $"FFprobe exited with code 0 while listing the streams, but {malformed}. Its stream list is not known to be complete and is not used for the other external checks." });
                return false;
            }
            if (outcome.Run.StderrLines > 0)
                sink.Report(ExternalRules.ProbeMessages, EntityKey.File,
                    $"FFprobe logged {Lines(outcome.Run.StderrLines)} at error level while listing the streams: {First(outcome.Run)}",
                    evidence: Stderr(outcome.Run));
            ReportUnmatched(collector.Ignored);
            coverage.Add(new CoverageEntry(ProbeStage, 0, StreamsScope, CoverageState.Complete, "complete", false)
            {
                Detail = $"{Named(identity)} listed {Fmt(streams.Count)} stream(s); {Fmt(streams.Count(s => s.Track > 0))} matched to a track by track ID. These are the tool's observations, not facts of the file."
            });
            return true;
        }

        private List<StreamRecord> Associate(IReadOnlyList<ProbeStream> reported)
        {
            var tracksById = movie.Tracks.Where(t => t.Header is not null).GroupBy(t => t.TrackId).ToDictionary(g => g.Key, g => g.ToArray());
            var streamsById = reported.Select(s => (Stream: s, Id: ParseId(s.Id))).Where(s => s.Id is not null)
                .GroupBy(s => s.Id!.Value).ToDictionary(g => g.Key, g => g.Count());
            var result = new List<StreamRecord>(reported.Count);
            foreach (var stream in reported)
            {
                if (ParseId(stream.Id) is not { } id) { result.Add(new StreamRecord(stream, 0, "id-not-reported")); continue; }
                if (!tracksById.TryGetValue(id, out var tracks)) { result.Add(new StreamRecord(stream, 0, "no-track-with-id")); continue; }
                if (tracks.Length != 1 || streamsById[id] != 1) { result.Add(new StreamRecord(stream, 0, "ambiguous-id")); continue; }
                result.Add(new StreamRecord(stream, tracks[0].Ordinal, "track-id"));
            }
            return result;
        }

        private void ReportUnmatched(int ignoredStreams)
        {
            foreach (var record in streams.Where(s => s.Track == 0))
                sink.Report(ExternalRules.StreamUnassociated, EntityKey.File,
                    $"FFprobe stream {Fmt(record.Stream.Index)} ({record.Stream.CodecType ?? "type not reported"}, id {record.Stream.Id ?? "not reported"}) is not matched to a track: {Why(record.Association)}.");
            foreach (var track in movie.Tracks.Where(t => streams.All(s => s.Track != t.Ordinal)))
                sink.Report(ExternalRules.StreamUnassociated, EntityKey.Track(track.Ordinal),
                    $"{Capital(track.Name)} (track ID {(track.Header is null ? "not declared" : Fmt(track.TrackId))}) has no single matching FFprobe stream; it is neither compared nor decoded.");
            if (ignoredStreams > 0)
                sink.Report(ExternalRules.StreamUnassociated, EntityKey.File,
                    $"FFprobe listed {Fmt(ignoredStreams)} stream(s) beyond the {Fmt(MaxStreams)} this analysis keeps; they are not matched.");
        }

        private static string Why(string association) => association switch
        {
            "id-not-reported" => "the tool reported no usable stream id",
            "no-track-with-id" => "no track header declares that ID",
            _ => "more than one track or stream carries that ID"
        };

        // ---- probe: packets ----

        private void ProbePackets(bool streamsKnown)
        {
            if (!streamsKnown)
            {
                coverage.Add(new CoverageEntry(ProbeStage, 0, PacketsScope, CoverageState.Skipped, cancelled ? "cancelled" : "streams-unavailable")
                { Detail = "Packets were not read because FFprobe's stream list is unavailable." });
                return;
            }
            if (Stop() is { } stop)
            {
                coverage.Add(new CoverageEntry(ProbeStage, 0, PacketsScope, CoverageState.Skipped, stop));
                return;
            }
            var prober = plan.Prober!;
            Say(ProbeStage, 0, StageEventKind.Started, "ffprobe: reading every packet");
            var counter = new PacketCounter(streams, index);
            var timeout = Allowance();
            var outcome = prober.Probe(new ProbeRequest(path, true, timeout, plan.StallTimeout, maxPackets), counter, budget.Token);
            Record("probe-packets", 0, outcome.Run);
            streams = counter.Apply(streams);
            Say(ProbeStage, 0, StageEventKind.Finished, $"ffprobe {Ended(outcome.Run, timeout)}; {Fmt(counter.Total)} packet(s)");

            // Output that was not understood, or that stops inside a record, is not an empty or a shorter listing: it is an unknown one.
            var malformed = outcome.Run.ExitedZero && !outcome.PacketLimitReached ? Malformed(outcome) : null;
            var complete = outcome.Run.ExitedZero && !outcome.PacketLimitReached && malformed is null;
            if (complete)
            {
                if (outcome.Run.StderrLines > 0)
                    sink.Report(ExternalRules.ProbeMessages, EntityKey.File,
                        $"FFprobe logged {Lines(outcome.Run.StderrLines)} at error level while reading the packets: {First(outcome.Run)}",
                        evidence: Stderr(outcome.Run));
                coverage.Add(new CoverageEntry(ProbeStage, 0, PacketsScope, CoverageState.Complete, "complete", false)
                {
                    Detail = $"FFprobe delivered {Fmt(counter.Total)} packet(s) with edit lists ignored" +
                        (counter.Orphans > 0 ? $"; {Fmt(counter.Orphans)} belong to no listed stream." : ".")
                });
            }
            else
            {
                var reason = outcome.PacketLimitReached ? "packet-limit" : malformed is not null ? "tool-output-malformed" : Reason(outcome.Run, timeout);
                coverage.Add(new CoverageEntry(ProbeStage, 0, PacketsScope, CoverageState.Partial, reason)
                {
                    Detail = outcome.PacketLimitReached
                        ? $"FFprobe was stopped after {Fmt(counter.Total)} packet(s), the packet limit of this analysis; the counts are lower bounds and are not compared with the tracks."
                        : malformed is not null
                        ? $"FFprobe exited with code 0 after {Fmt(counter.Total)} readable packet record(s), but {malformed}. The packets are not known to be all of them; the counts are lower bounds and are not compared with the tracks."
                        : $"FFprobe {Ended(outcome.Run, timeout)} after {Fmt(counter.Total)} packet(s); the counts are lower bounds and are not compared with the tracks."
                });
                if (!outcome.PacketLimitReached && malformed is null)
                    ReportFailure(ExternalRules.ProbeFailed, EntityKey.File, "FFprobe", "reading the packets", outcome.Run);
            }
            foreach (var record in streams.Where(s => s.Track > 0)) CrossCheck(record, complete);
        }

        private void CrossCheck(StreamRecord record, bool complete)
        {
            var track = movie.Tracks[record.Track - 1];
            var native = index.ForTrack(track.Ordinal)!;
            if (!complete)
            {
                coverage.Add(new CoverageEntry(ProbeStage, track.Ordinal, CrossCheckScope, CoverageState.Skipped, "probe-incomplete", false)
                { Detail = $"The packets of {track.Name} are not compared with its samples because FFprobe did not deliver all of them." });
                return;
            }
            if (!PacketCounter.Comparable(native))
            {
                coverage.Add(new CoverageEntry(ProbeStage, track.Ordinal, CrossCheckScope, CoverageState.Skipped, "native-index-incomplete", false)
                { Detail = $"The packets of {track.Name} are not compared with its samples: not every sample of the track is indexed, so sample numbers and packet numbers cannot be lined up." });
                return;
            }
            var totals = record.Packets!;
            var subject = EntityKey.Track(track.Ordinal);
            if (totals.Count != native.Index.Count)
            {
                sink.Report(ExternalRules.PacketCount, subject,
                    $"FFprobe delivers {Fmt(totals.Count)} packet(s) for {track.Name}; the track has {Fmt(native.Index.Count)} sample(s). Positions are not compared.",
                    evidence: [new("ffprobe-packets", Fmt(totals.Count)), new("samples", Fmt(native.Index.Count)), new("codec", record.Stream.CodecName ?? "not reported")]);
                coverage.Add(new CoverageEntry(ProbeStage, track.Ordinal, CrossCheckScope, CoverageState.Partial, "packet-count-differs", false)
                { Detail = $"FFprobe delivers {Fmt(totals.Count)} packet(s) and the track has {Fmt(native.Index.Count)} sample(s), so positions and sizes could not be compared one to one." });
                return;
            }
            if (totals.Mismatched > 0)
            {
                var sample = (int)totals.FirstMismatch;
                sink.Report(ExternalRules.PacketLayout, EntityKey.Sample(track.Ordinal, sample + 1),
                    $"{Fmt(totals.Mismatched)} of {Fmt(totals.Compared)} packet(s) of {track.Name} differ from the sample with the same number; the first is sample {Fmt(sample + 1)}, which the sample tables place at offset {Fmt(native.Index.Offset(sample))} with {Fmt(native.Index.Size(sample))} byte(s).",
                    native.Index.Offset(sample),
                    evidence: [new("differing-packets", Fmt(totals.Mismatched)), new("compared", Fmt(totals.Compared)), new("first-sample", Fmt(sample + 1))]);
            }
            var unjudged = totals.NotJudged > 0 ? $" {Fmt(totals.NotJudged)} packet(s) were not judged because the file does not declare where the sample belongs or the tool printed no position." : "";
            coverage.Add(totals.NotJudged > 0
                ? new CoverageEntry(ProbeStage, track.Ordinal, CrossCheckScope, CoverageState.Partial, "packets-not-judged", false)
                { Detail = $"{Fmt(totals.Compared)} packet(s) of {track.Name} were compared with the samples by offset and size.{unjudged} Timestamps were not compared." }
                : new CoverageEntry(ProbeStage, track.Ordinal, CrossCheckScope, CoverageState.Complete, "complete", false)
                { Detail = $"{Fmt(totals.Compared)} packet(s) of {track.Name} were compared with the samples by offset and size. Timestamps were not compared." });
        }

        // ---- decode ----

        private void Decode(bool streamsKnown)
        {
            if (plan.Decoder is not { } decoder)
            {
                coverage.Add(new CoverageEntry(DecodeStage, 0, DecodeScope, CoverageState.Skipped, "tool-not-configured") { Detail = NotConfigured("FFmpeg") });
                return;
            }
            // The decoder is identified even when nothing can be decoded, so the report says which build was configured;
            // but not once the analysis has to stop, because identifying it reads and runs the executable.
            var stop = Stop();
            if (stop is null && Unusable(decoder, "FFmpeg") is { } missing)
            {
                coverage.Add(new CoverageEntry(DecodeStage, 0, DecodeScope, CoverageState.Skipped, missing.Reason) { Detail = missing.Detail });
                return;
            }
            if (!streamsKnown)
            {
                coverage.Add(new CoverageEntry(DecodeStage, 0, DecodeScope, CoverageState.Skipped, cancelled ? "cancelled" : "streams-unavailable")
                { Detail = "Nothing was decoded: the tracks could not be matched to streams because FFprobe's stream list is unavailable." });
                return;
            }
            if (stop is not null)
            {
                coverage.Add(new CoverageEntry(DecodeStage, 0, DecodeScope, CoverageState.Skipped, stop)
                { Detail = $"Nothing was decoded ({stop.Replace('-', ' ')}); FFmpeg was not started." });
                return;
            }
            Say(DecodeStage, 0, StageEventKind.Started, $"{Named(identified[decoder].Availability.Identity!)}: {(plan.Decode == DecodeMode.Full ? "full" : "sampled")} decode");
            foreach (var track in movie.Tracks) coverage.Add(DecodeTrack(decoder, track));
            Say(DecodeStage, 0, StageEventKind.Finished, cancelled ? "Cancelled" : $"{Fmt(decodes.Count)} decode run(s)");
        }

        private CoverageEntry DecodeTrack(IDecodeBackend decoder, TrackModel track)
        {
            CoverageEntry Skip(string reason, bool degrades, string detail) =>
                new(DecodeStage, track.Ordinal, DecodeScope, CoverageState.Skipped, reason, degrades) { Detail = detail };

            if (!track.IsVideo && !track.IsAudio)
                return Skip("not-applicable", false, $"{Capital(track.Name)} carries {track.Label.ToLowerInvariant()} data, which is not decoded.");
            var native = index.ForTrack(track.Ordinal);
            if (native is null || native.Index.Count == 0)
                return Skip("no-samples", false, $"{Capital(track.Name)} has no indexed samples to decode.");
            var record = streams.FirstOrDefault(s => s.Track == track.Ordinal);
            if (record is null)
                return Skip("stream-unassociated", true, $"{Capital(track.Name)} was not decoded: no single FFprobe stream matches its track ID.");
            var codec = record.Stream.CodecName;
            if (string.IsNullOrEmpty(codec) || codec == "unknown" || decoder.CanDecode(codec) == false)
                return Skip("decoder-unavailable", true,
                    $"{Capital(track.Name)} was not decoded: the recorded FFmpeg build {(string.IsNullOrEmpty(codec) || codec == "unknown" ? "does not identify its codec" : $"lists no decoder for '{codec}'")}.");
            if (Stop() is { } stop)
                return Skip(stop, true, $"{Capital(track.Name)} was not decoded ({stop.Replace('-', ' ')}).");
            if (decodes.Count >= MaxDecodeRuns)
                return Skip("decode-run-limit", true, $"{Capital(track.Name)} was not decoded: this analysis starts at most {Fmt(MaxDecodeRuns)} decode runs.");

            if (plan.Decode != DecodeMode.Sampled) return DecodeWhole(decoder, track, record, false);
            if (record.Stream.DurationTs is null)
                return Skip("duration-not-reported", true,
                    $"{Capital(track.Name)} was not decoded: FFprobe reported no duration for the stream, so sample windows cannot be placed. Request a full decode instead.");
            if (Timeline(record.Stream) is not { } span)
                return Skip("stream-times-unusable", true,
                    $"{Capital(track.Name)} was not decoded: sample windows are placed between the stream's first timestamp and its end, and FFprobe's values " +
                    $"(first timestamp {Printed(record.Stream.StartPts)}, duration {Printed(record.Stream.DurationTs)}, time base {Printed(record.Stream.TimeBaseNumerator)}/{Printed(record.Stream.TimeBaseDenominator)}) " +
                    "do not give such a range. No value was assumed in their place. Request a full decode instead.");
            var windows = Windows(span);
            return windows.Count > 0 ? DecodeWindows(decoder, track, record, span, windows) : DecodeWhole(decoder, track, record, true);
        }

        /// <summary>
        /// The stretch of the stream's own timeline, in seconds, in which sample windows are placed: from the first timestamp
        /// FFprobe reported to its duration read as an end timestamp. A stream does not have to start at zero (a fragmented
        /// file can start at any decode time), so nothing is assumed for a value that was not printed. For a stream that does
        /// not start before zero this stretch lies inside the stream whether the tool means "duration" as an end or as a
        /// length; every window is still checked for decoded output afterwards. Null when the values give no such stretch.
        /// </summary>
        private static (double Start, double End)? Timeline(ProbeStream stream)
        {
            if (stream.StartPts is not { } first || stream.DurationTs is not { } last ||
                stream.TimeBaseNumerator is not > 0 || stream.TimeBaseDenominator is not > 0) return null;
            var unit = (double)stream.TimeBaseNumerator.Value / stream.TimeBaseDenominator.Value;
            var (start, end) = (first * unit, last * unit);
            return double.IsFinite(start) && double.IsFinite(end) && end > start ? (start, end) : null;
        }

        /// <summary>The window starts as timestamps of the stream, in whole milliseconds; empty when the windows would cover the whole stretch anyway.</summary>
        private List<double> Windows((double Start, double End) span)
        {
            var length = span.End - span.Start;
            if (plan.SampleWindows * plan.SampleWindowSeconds >= length) return [];
            var starts = new List<double>(plan.SampleWindows);
            for (var i = 0; i < plan.SampleWindows; i++)
                starts.Add(Math.Round(span.Start + (plan.SampleWindows == 1 ? 0 : (length - plan.SampleWindowSeconds) * i / (plan.SampleWindows - 1)), 3));
            return starts;
        }

        private static string Printed(long? value) => value is { } printed ? printed.ToString(CultureInfo.InvariantCulture) : "not reported";

        private CoverageEntry DecodeWhole(IDecodeBackend decoder, TrackModel track, StreamRecord record, bool sampledCoversAll)
        {
            var (run, timeout) = DecodeOnce(decoder, track, record, null, false);
            var why = sampledCoversAll ? " The requested sample windows span the whole stream, so it was decoded in full." : "";
            if (!run.Finished)
                return new CoverageEntry(DecodeStage, track.Ordinal, DecodeScope, CoverageState.Partial, Reason(run.Outcome, timeout))
                {
                    Detail = $"FFmpeg {Ended(run.Outcome, timeout)} while decoding {track.Name}{Progress(run.Outcome)}; the rest of the stream was not decoded. {Said(run.Outcome)}"
                };
            if (!run.Decoded)
                return new CoverageEntry(DecodeStage, track.Ordinal, DecodeScope, CoverageState.Partial, "no-output")
                {
                    Detail = $"FFmpeg reached the end of {track.Name} without reporting a decoded frame or any output time, so nothing is known to have been decoded. {Said(run.Outcome)}"
                };
            return new CoverageEntry(DecodeStage, track.Ordinal, DecodeScope, CoverageState.Complete, "complete", false)
            {
                Detail = $"FFmpeg decoded the whole stream of {track.Name}{Progress(run.Outcome)}.{why} {Said(run.Outcome)} This is not proof that the data is undamaged."
            };
        }

        /// <summary>
        /// Decodes the windows and reports what the tool said it decoded, not what was asked of it: a window that finishes
        /// without a frame or any output time shows nothing about its range and is not counted as decoded.
        /// </summary>
        private CoverageEntry DecodeWindows(IDecodeBackend decoder, TrackModel track, StreamRecord record, (double Start, double End) span, List<double> starts)
        {
            var finished = 0;
            string? failure = null;
            List<double> empty = [];
            long errors = 0, warnings = 0, concealment = 0, frames = 0, microseconds = 0;
            foreach (var start in starts)
            {
                if (Stop() is { } stop) { failure = stop; break; }
                if (decodes.Count >= MaxDecodeRuns) { failure = "decode-run-limit"; break; }
                var (run, timeout) = DecodeOnce(decoder, track, record, start, start > span.Start);
                errors += run.Outcome.Errors;
                warnings += run.Outcome.Warnings;
                concealment += run.Outcome.Concealment;
                if (!run.Finished) { failure = Reason(run.Outcome, timeout); break; }
                finished++;
                if (!run.Decoded) { empty.Add(start); continue; }
                frames += run.Outcome.Frames ?? 0;
                microseconds += run.Outcome.OutTimeMicroseconds ?? 0;
            }
            var decoded = finished - empty.Count;
            List<string> parts = [];
            if (frames > 0) parts.Add($"{Fmt(frames)} frame(s)");
            if (microseconds > 0) parts.Add($"{Num(microseconds / 1_000_000.0)} s of output time");
            var output = parts.Count == 0 ? "" : " (" + string.Join(", ", parts) + " in all)";
            var windows = $"{Fmt(starts.Count)} window(s) of {Num(plan.SampleWindowSeconds)} s";
            var placed = $"The windows were placed between {Num(span.Start)} s and {Num(span.End)} s of the stream's own timeline.";
            var without = empty.Count == 0 ? "" :
                $" {Fmt(empty.Count)} ended without a decoded frame or any output time (at {string.Join(", ", empty.Take(MaxMessageEvidence).Select(at => Num(at) + " s"))}" +
                $"{(empty.Count > MaxMessageEvidence ? ", ..." : "")}), so nothing is known to have been decoded there.";
            var said = errors + warnings + concealment == 0
                ? "The decoder reported no errors or warnings in the runs."
                : $"The decoder logged {Lines(errors)} at error level, {Lines(warnings)} at warning level and {Lines(concealment)} about concealment in the runs; see the findings.";
            // The first sentences carry what was and was not decoded: views that shorten the text keep those.
            if (failure is not null)
                return new CoverageEntry(DecodeStage, track.Ordinal, DecodeScope, CoverageState.Partial, failure)
                {
                    Detail = $"Sampled decode of {track.Name} stopped ({failure.Replace('-', ' ')}): {Fmt(decoded)} of {windows} produced decoded output{output}.{without} Everything else was not decoded. {said} {placed}"
                };
            if (empty.Count > 0)
                return new CoverageEntry(DecodeStage, track.Ordinal, DecodeScope, CoverageState.Partial, "window-without-output")
                {
                    Detail = $"Sampled decode of {track.Name}: only {Fmt(decoded)} of {windows} produced decoded output{output}.{without} " +
                        $"Everything else was not decoded, and this is not proof that the decoded parts are undamaged. {said} {placed}"
                };
            return new CoverageEntry(DecodeStage, track.Ordinal, DecodeScope, CoverageState.Partial, "sampled", false)
            {
                Detail = $"Sampled decode of {track.Name}: {windows}, each with decoded output{output}. " +
                    $"Everything outside the windows was not decoded, and this is not proof that the decoded parts are undamaged. {said} {placed}"
            };
        }

        private (DecodeRecord Record, TimeSpan Timeout) DecodeOnce(IDecodeBackend decoder, TrackModel track, StreamRecord record, double? start, bool seeked)
        {
            var where = start is { } at ? $"window at timestamp {Num(at)} s" : "whole stream";
            Say(DecodeStage, track.Ordinal, StageEventKind.Started, $"Decoding {track.Name} ({record.Stream.CodecName}), {where}");
            var timeout = Allowance();
            var request = new DecodeRequest(path, record.Stream.Index, timeout, plan.StallTimeout)
            {
                StartSeconds = start,
                DurationSeconds = start is null ? null : plan.SampleWindowSeconds
            };
            var outcome = decoder.Decode(request, budget.Token);
            Record("decode", track.Ordinal, outcome.Run);
            var result = new DecodeRecord(track.Ordinal, record.Stream.Index, request.StartSeconds, request.DurationSeconds, outcome, runs.Count - 1) { Seeked = seeked };
            decodes.Add(result);
            Say(DecodeStage, track.Ordinal, StageEventKind.Finished,
                $"ffmpeg {Ended(outcome.Run, timeout)}; {Lines(outcome.Errors)} at error level, {Lines(outcome.Warnings)} at warning level");
            Judge(track, result);
            return (result, timeout);
        }

        private void Judge(TrackModel track, DecodeRecord record)
        {
            var outcome = record.Outcome;
            var subject = EntityKey.Track(track.Ordinal);
            var where = record.StartSeconds is { } at ? $"the window at timestamp {Num(at)} s of {track.Name}" : track.Name;
            if (outcome.Errors > 0)
                sink.Report(ExternalRules.DecodeErrors, subject,
                    $"FFmpeg logged {Lines(outcome.Errors)} at error level while decoding {where}: {Top(outcome, DecodeMessageKind.Error)}" +
                    (record.Seeked ? " The window starts inside the stream, so some of this can stem from starting there." : ""),
                    severity: record.Seeked ? Severity.Warning : null, evidence: Messages(outcome, DecodeMessageKind.Error));
            if (outcome.Warnings > 0)
                sink.Report(ExternalRules.DecodeWarnings, subject,
                    $"FFmpeg logged {Lines(outcome.Warnings)} at warning level while decoding {where}: {Top(outcome, DecodeMessageKind.Warning)}",
                    evidence: Messages(outcome, DecodeMessageKind.Warning));
            if (outcome.Concealment > 0)
                sink.Report(ExternalRules.Concealment, subject,
                    $"FFmpeg reported concealment or corrupt output {Fmt(outcome.Concealment)} time(s) while decoding {where}: {Top(outcome, DecodeMessageKind.Concealment)}",
                    evidence: Messages(outcome, DecodeMessageKind.Concealment));
            var run = outcome.Run;
            if (run.End == ToolEnd.Stalled || run.End == ToolEnd.Exited && run.ExitCode != 0)
                ReportFailure(ExternalRules.DecodeFailed, subject, "FFmpeg", $"decoding {where}", run);
        }

        private static string Top(DecodeOutcome outcome, DecodeMessageKind kind)
        {
            var top = outcome.Messages.Where(m => m.Kind == kind && !m.OutputSide).OrderByDescending(m => m.Count).FirstOrDefault();
            return top is null ? "the wording was not kept." : $"most often \"{top.Text}\" ({Fmt(top.Count)} time(s)).";
        }

        private static List<EvidenceItem> Messages(DecodeOutcome outcome, DecodeMessageKind kind)
        {
            var evidence = new List<EvidenceItem>();
            foreach (var message in outcome.Messages.Where(m => m.Kind == kind && !m.OutputSide).OrderByDescending(m => m.Count).Take(MaxMessageEvidence))
                evidence.Add(new EvidenceItem($"{Fmt(message.Count)} x [{message.Component}] {message.Level}", message.Example));
            if (outcome.LinesNotListed > 0) evidence.Add(new EvidenceItem("lines-not-listed", Fmt(outcome.LinesNotListed)));
            return evidence;
        }

        /// <summary>What the decoder said in a run, in one sentence that never reads as a verdict.</summary>
        private static string Said(DecodeOutcome outcome) => outcome.Errors + outcome.Warnings + outcome.Concealment == 0
            ? "The decoder reported no errors or warnings."
            : $"The decoder logged {Lines(outcome.Errors)} at error level, {Lines(outcome.Warnings)} at warning level and {Lines(outcome.Concealment)} about concealment; see the findings.";

        private static string Progress(DecodeOutcome outcome)
        {
            List<string> parts = [];
            if (outcome.Frames is { } frames) parts.Add($"{Fmt(frames)} frame(s) output");
            if (outcome.OutTimeMicroseconds is { } time) parts.Add($"{Num(time / 1_000_000.0)} s of output time");
            return parts.Count == 0 ? "" : " (" + string.Join(", ", parts) + ")";
        }

        // ---- shared ----

        private void Record(string purpose, int track, ToolRun run)
        {
            runs.Add(new ToolRunRecord(purpose, track, run));
            if (run.End == ToolEnd.Cancelled) cancelled = true;
        }

        /// <summary>A stable reason when no further tool may be started, or null.</summary>
        private string? Stop()
        {
            if (cancelled || budget.Token.IsCancellationRequested)
            {
                cancelled = true;
                return "cancelled";
            }
            return budget.TimeExpired ? "time-budget" : null;
        }

        /// <summary>
        /// The time the next identification or tool run may take: the per-tool limit, or what is left of the analysis,
        /// whichever is shorter. Every step draws on the same remaining time and nothing is rounded up, so the time one
        /// step used is not given to the next one again and the steps together cannot outlast the analysis.
        /// </summary>
        private TimeSpan Allowance()
        {
            var remaining = budget.Remaining;
            return remaining < plan.ToolTimeout ? remaining : plan.ToolTimeout;
        }

        /// <summary>A step given less than the per-tool limit was bounded by what the analysis had left, not by that limit.</summary>
        private bool CutShort(TimeSpan timeout) => timeout < plan.ToolTimeout;

        private string Reason(ToolRun run, TimeSpan timeout) => run.End switch
        {
            ToolEnd.TimedOut => CutShort(timeout) ? "time-budget" : "tool-timeout",
            ToolEnd.Stalled => "tool-stalled",
            ToolEnd.Cancelled => "cancelled",
            ToolEnd.OutputLimit => "tool-output-limit",
            ToolEnd.OutputIncomplete => "tool-output-incomplete",
            ToolEnd.StartFailed => "tool-start-failed",
            _ => run.Crashed ? "tool-crashed" : "tool-exit-nonzero"
        };

        private string Reason(DecodeOutcome outcome, TimeSpan timeout) =>
            outcome.Run.ExitedZero ? "end-not-reported" : Reason(outcome.Run, timeout);

        private string Ended(DecodeOutcome outcome, TimeSpan timeout) =>
            outcome.Run.ExitedZero ? "exited without reporting the end of the stream" : Ended(outcome.Run, timeout);

        private string Ended(ToolRun run, TimeSpan timeout) => run.End switch
        {
            ToolEnd.TimedOut => CutShort(timeout)
                ? $"was stopped after {Num(timeout.TotalSeconds)} s, all the time the analysis had left"
                : $"was stopped at the time limit of {Num(timeout.TotalSeconds)} s",
            ToolEnd.Stalled => $"was stopped after {Num(plan.StallTimeout.TotalSeconds)} s without progress",
            ToolEnd.Cancelled => "was cancelled",
            ToolEnd.OutputLimit => "wrote more output than this analysis accepts",
            ToolEnd.OutputIncomplete => "exited, but its output could not be read to the end because a process it had started kept the output open",
            ToolEnd.StartFailed => "could not be started" + (run.Detail is { Length: > 0 } detail ? $" ({detail})" : ""),
            _ => run.Crashed ? $"crashed (exit code 0x{unchecked((uint)run.ExitCode!.Value):X8})"
                : run.ExitCode == 0 ? "exited with code 0" : $"exited with code {run.ExitCode?.ToString(CultureInfo.InvariantCulture)}"
        };

        private void ReportFailure(RuleInfo rule, EntityKey subject, string tool, string doing, ToolRun run)
        {
            if (run.End is not (ToolEnd.Exited or ToolEnd.Stalled)) return;
            var evidence = Stderr(run);
            evidence.Insert(0, new EvidenceItem("end", run.End == ToolEnd.Stalled ? "stalled" : run.Crashed ? "crashed" : "exit-nonzero"));
            if (run.ExitCode is { } code) evidence.Insert(1, new EvidenceItem("exit-code", code.ToString(CultureInfo.InvariantCulture)));
            sink.Report(rule, subject, $"{tool} {Ended(run, plan.ToolTimeout)} while {doing}. {First(run)}", evidence: evidence);
        }

        private static List<EvidenceItem> Stderr(ToolRun run)
        {
            var evidence = new List<EvidenceItem>();
            foreach (var line in run.StderrKept.Take(MaxMessageEvidence)) evidence.Add(new EvidenceItem("stderr", line));
            if (run.StderrLines > evidence.Count) evidence.Add(new EvidenceItem("stderr-lines-not-shown", Fmt(run.StderrLines - evidence.Count)));
            return evidence;
        }

        private static string First(ToolRun run) => run.StderrKept.Count > 0 ? $"Its first message: \"{run.StderrKept[0]}\"" : "It wrote no message.";

        private void Say(string stage, int track, StageEventKind kind, string message) =>
            progress?.Report(new StageEvent(stage, track, kind, message));

        private static string NotConfigured(string tool) => $"{tool} is needed for this check but no executable was configured.";

        /// <summary>
        /// Identifies the tool the first time it is needed, inside the analysis and within what one tool run may take, and
        /// says why it cannot be used when it cannot. Identification reads and runs the executable, so it is bounded like
        /// every other run; a tool that does not identify itself in time is not used.
        /// </summary>
        private (string Reason, string Detail)? Unusable(IExternalTool tool, string name)
        {
            if (!identified.TryGetValue(tool, out var known))
            {
                var allowed = Allowance();
                known = new Identification(tool.Identify(allowed, plan.StallTimeout, budget.Token), CutShort(allowed));
                identified.Add(tool, known);
                if (!known.Availability.Available && known.Availability.Reason == "cancelled") cancelled = true;
            }
            var availability = known.Availability;
            if (availability.Available) return null;
            var said = availability.Reason ?? "tool-unavailable";
            // As for a run: a tool that ran out of time is held against the analysis when that is what shortened its time.
            var reason = said == "tool-timeout" && known.CutShort ? "time-budget" : said;
            return (reason, $"{name} at '{availability.Path}' cannot be used ({said.Replace('-', ' ')})" +
                (availability.Detail is { Length: > 0 } detail ? $": {detail}" : ".") +
                (reason == said ? "" : " That was all the time the analysis had left.") + " The check did not run.");
        }

        /// <summary>Why the records of an exit-zero probe run are not known to be all of them, or null when the output was understood to its end.</summary>
        private static string? Malformed(ProbeOutcome outcome) =>
            outcome.EndedInsideRecord ? "its output ended inside a record"
            : outcome.IgnoredLines > 0 ? $"{Lines(outcome.IgnoredLines)} of its output could not be read as part of a record"
            : null;
    }

    /// <summary>Keeps the stream and format records of the first probe run.</summary>
    private sealed class StreamCollector : IProbeObserver
    {
        public List<ProbeStream> Streams { get; } = [];
        public ProbeFormat? Container { get; private set; }
        public int Ignored { get; private set; }

        public void Stream(ProbeStream stream)
        {
            if (Streams.Count < MaxStreams) Streams.Add(stream);
            else Ignored++;
        }

        public void Format(ProbeFormat format) => Container ??= format;
        public void Packet(in ProbePacket packet) { }
    }

    /// <summary>
    /// Counts the packets of each stream as they arrive and holds each one against the sample with the same number of the
    /// matched track. Nothing is retained per packet, so the cost does not depend on the length of the file.
    /// </summary>
    private sealed class PacketCounter : IProbeObserver
    {
        private sealed class Totals
        {
            public long Count, Bytes, Key, Corrupt, Compared, Mismatched, NotJudged;
            public long FirstMismatch = -1;
            public ITrackIndex? Native;
        }

        private readonly Dictionary<int, Totals> byStream = [];

        public PacketCounter(IReadOnlyList<StreamRecord> streams, IndexResult index)
        {
            foreach (var record in streams)
            {
                var totals = new Totals();
                if (record.Track > 0 && index.ForTrack(record.Track) is { } native && Comparable(native)) totals.Native = native.Index;
                byStream.TryAdd(record.Stream.Index, totals);
            }
        }

        public long Total { get; private set; }
        public long Orphans { get; private set; }

        /// <summary>Packet numbers and sample numbers line up only when every sample of the track is in the index.</summary>
        public static bool Comparable(TrackIndexResult native) =>
            native.Coverage.State == CoverageState.Complete && native.Index.Count == native.Index.DeclaredCount;

        public void Stream(ProbeStream stream) { }
        public void Format(ProbeFormat format) { }

        public void Packet(in ProbePacket packet)
        {
            Total++;
            if (!byStream.TryGetValue(packet.StreamIndex, out var totals)) { Orphans++; return; }
            var ordinal = totals.Count++;
            if (packet.Size is { } bytes and >= 0) totals.Bytes += bytes;
            if (packet.Key) totals.Key++;
            if (packet.Corrupt) totals.Corrupt++;
            if (totals.Native is not { } native || ordinal >= native.Count) return;
            var sample = (int)ordinal;
            if (packet.Position is not { } position || packet.Size is not { } size ||
                (native.AssumptionsOf(sample) & RunAssumptions.Description) != 0)
            {
                totals.NotJudged++;
                return;
            }
            totals.Compared++;
            if (position == native.Offset(sample) && size == native.Size(sample)) return;
            totals.Mismatched++;
            if (totals.FirstMismatch < 0) totals.FirstMismatch = ordinal;
        }

        public List<StreamRecord> Apply(IReadOnlyList<StreamRecord> streams) => streams.Select(record =>
        {
            var totals = byStream[record.Stream.Index];
            return record with
            {
                Packets = new PacketTotals(totals.Count, totals.Bytes, totals.Key, totals.Corrupt)
                {
                    Compared = totals.Compared,
                    Mismatched = totals.Mismatched,
                    FirstMismatch = totals.FirstMismatch,
                    NotJudged = totals.NotJudged
                }
            };
        }).ToList();
    }

    private static uint? ParseId(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex) ? hex : null;
        return uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// <summary>How a tool is named in messages and logs: program, version and the start of the hash that pins the executable.</summary>
    public static string Named(ToolIdentity identity) => $"{identity.Program} {identity.Version} (sha256 {identity.Sha256[..Math.Min(12, identity.Sha256.Length)]}...)";

    private static string Lines(long count) => count == 1 ? "1 line" : $"{Fmt(count)} lines";
    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
    private static string Fmt(long value) => Fields.Fmt.Dec(value);
    private static string Num(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
