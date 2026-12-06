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

/// <summary>One decode run of one track. <see cref="StartSeconds"/> is null for a run over the whole stream.</summary>
internal sealed record DecodeRecord(int Track, int StreamIndex, double? StartSeconds, double? DurationSeconds, DecodeOutcome Outcome, int RunIndex)
{
    /// <summary>The run started inside the stream, so messages may stem from starting there.</summary>
    public bool Seeked => StartSeconds is > 0;
    /// <summary>The tool exited with code zero and said it reached the end of the requested range.</summary>
    public bool Finished => Outcome.Run.ExitedZero && Outcome.ReachedEnd;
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
        return new ExternalResult { Probe = plan.Probe, Decode = plan.Decode, Tools = Tools(plan), Coverage = coverage };
    }

    public static ExternalResult Run(ExternalToolsPlan? plan, MovieModel movie, IndexResult index, string path, AnalysisBudget budget,
        long maxPackets, IProgress<StageEvent>? progress = null)
    {
        if (plan is null || !plan.Requested) return NotRequested;
        plan.Validate();
        return new Runner(plan, movie, index, path, budget, maxPackets, progress).Run();
    }

    private static IReadOnlyList<ToolAvailability> Tools(ExternalToolsPlan plan)
    {
        List<ToolAvailability> tools = [];
        if (plan.Prober is { } prober) tools.Add(prober.Availability);
        if (plan.Decode != DecodeMode.Off && plan.Decoder is { } decoder) tools.Add(decoder.Availability);
        return tools;
    }

    private sealed class Runner(ExternalToolsPlan plan, MovieModel movie, IndexResult index, string path, AnalysisBudget budget,
        long maxPackets, IProgress<StageEvent>? progress)
    {
        private readonly FindingSink sink = new();
        private readonly List<CoverageEntry> coverage = [];
        private readonly List<ToolRunRecord> runs = [];
        private readonly List<DecodeRecord> decodes = [];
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
                Tools = Tools(plan),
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
            if (Unavailable(plan.Prober?.Availability, "FFprobe") is { } missing)
            {
                coverage.Add(new CoverageEntry(ProbeStage, 0, StreamsScope, CoverageState.Skipped, missing.Reason) { Detail = missing.Detail });
                return false;
            }
            if (Stop() is { } stop)
            {
                coverage.Add(new CoverageEntry(ProbeStage, 0, StreamsScope, CoverageState.Skipped, stop));
                return false;
            }
            var prober = plan.Prober!;
            var identity = prober.Availability.Identity!;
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

            var complete = outcome.Run.ExitedZero && !outcome.PacketLimitReached;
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
                var reason = outcome.PacketLimitReached ? "packet-limit" : Reason(outcome.Run, timeout);
                coverage.Add(new CoverageEntry(ProbeStage, 0, PacketsScope, CoverageState.Partial, reason)
                {
                    Detail = outcome.PacketLimitReached
                        ? $"FFprobe was stopped after {Fmt(counter.Total)} packet(s), the packet limit of this analysis; the counts are lower bounds and are not compared with the tracks."
                        : $"FFprobe {Ended(outcome.Run, timeout)} after {Fmt(counter.Total)} packet(s); the counts are lower bounds and are not compared with the tracks."
                });
                if (!outcome.PacketLimitReached)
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
            if (Unavailable(plan.Decoder?.Availability, "FFmpeg") is { } missing)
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
            var decoder = plan.Decoder!;
            Say(DecodeStage, 0, StageEventKind.Started, $"{Named(decoder.Availability.Identity!)}: {(plan.Decode == DecodeMode.Full ? "full" : "sampled")} decode");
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

            var windows = plan.Decode == DecodeMode.Sampled ? Windows(record.Stream) : null;
            if (plan.Decode == DecodeMode.Sampled && windows is null)
                return Skip("duration-not-reported", true,
                    $"{Capital(track.Name)} was not decoded: FFprobe reported no duration for the stream, so sample windows cannot be placed. Request a full decode instead.");
            return windows is { Count: > 0 } ? DecodeWindows(decoder, track, record, windows) : DecodeWhole(decoder, track, record, windows is not null);
        }

        /// <summary>The window starts in seconds from the start of the file, in whole milliseconds; empty when the windows would cover the whole stream anyway; null when the tool reported no duration.</summary>
        private List<double>? Windows(ProbeStream stream)
        {
            if (stream.DurationTs is not { } ticks || stream.TimeBaseNumerator is not > 0 || stream.TimeBaseDenominator is not > 0 || ticks <= 0) return null;
            var seconds = (double)ticks * stream.TimeBaseNumerator.Value / stream.TimeBaseDenominator.Value;
            if (!double.IsFinite(seconds) || seconds <= 0) return null;
            if (plan.SampleWindows * plan.SampleWindowSeconds >= seconds) return [];
            var starts = new List<double>(plan.SampleWindows);
            for (var i = 0; i < plan.SampleWindows; i++)
                starts.Add(plan.SampleWindows == 1 ? 0 : Math.Round((seconds - plan.SampleWindowSeconds) * i / (plan.SampleWindows - 1), 3));
            return starts;
        }

        private CoverageEntry DecodeWhole(IDecodeBackend decoder, TrackModel track, StreamRecord record, bool sampledCoversAll)
        {
            var (run, timeout) = DecodeOnce(decoder, track, record, null);
            var why = sampledCoversAll ? " The requested sample windows span the whole stream, so it was decoded in full." : "";
            if (!run.Finished)
                return new CoverageEntry(DecodeStage, track.Ordinal, DecodeScope, CoverageState.Partial, Reason(run.Outcome, timeout))
                {
                    Detail = $"FFmpeg {Ended(run.Outcome, timeout)} while decoding {track.Name}{Progress(run.Outcome)}; the rest of the stream was not decoded. {Said(run.Outcome)}"
                };
            return new CoverageEntry(DecodeStage, track.Ordinal, DecodeScope, CoverageState.Complete, "complete", false)
            {
                Detail = $"FFmpeg decoded the whole stream of {track.Name}{Progress(run.Outcome)}.{why} {Said(run.Outcome)} This is not proof that the data is undamaged."
            };
        }

        private CoverageEntry DecodeWindows(IDecodeBackend decoder, TrackModel track, StreamRecord record, List<double> starts)
        {
            var done = 0;
            string? failure = null;
            DecodeOutcome? last = null;
            long errors = 0, warnings = 0, concealment = 0;
            foreach (var start in starts)
            {
                if (Stop() is { } stop) { failure = stop; break; }
                if (decodes.Count >= MaxDecodeRuns) { failure = "decode-run-limit"; break; }
                var (run, timeout) = DecodeOnce(decoder, track, record, start);
                last = run.Outcome;
                errors += run.Outcome.Errors;
                warnings += run.Outcome.Warnings;
                concealment += run.Outcome.Concealment;
                if (!run.Finished) { failure = Reason(run.Outcome, timeout); break; }
                done++;
            }
            var seconds = starts.Count * plan.SampleWindowSeconds;
            var said = errors + warnings + concealment == 0
                ? "The decoder reported no errors or warnings in them."
                : $"The decoder logged {Lines(errors)} at error level, {Lines(warnings)} at warning level and {Lines(concealment)} about concealment in them; see the findings.";
            if (failure is not null)
                return new CoverageEntry(DecodeStage, track.Ordinal, DecodeScope, CoverageState.Partial, failure)
                {
                    Detail = $"Sampled decode of {track.Name} stopped after {Fmt(done)} of {Fmt(starts.Count)} window(s) ({failure.Replace('-', ' ')}). {said} Everything outside the finished windows was not decoded."
                };
            return new CoverageEntry(DecodeStage, track.Ordinal, DecodeScope, CoverageState.Partial, "sampled", false)
            {
                Detail = $"Sampled decode of {track.Name}: {Fmt(starts.Count)} window(s) of {Num(plan.SampleWindowSeconds)} s, about {Num(seconds)} s in all, were decoded. {said} " +
                    "Everything outside the windows was not decoded, and this is not proof that the decoded parts are undamaged."
            };
        }

        private (DecodeRecord Record, TimeSpan Timeout) DecodeOnce(IDecodeBackend decoder, TrackModel track, StreamRecord record, double? start)
        {
            var where = start is { } at ? $"window at {Num(at)} s" : "whole stream";
            Say(DecodeStage, track.Ordinal, StageEventKind.Started, $"Decoding {track.Name} ({record.Stream.CodecName}), {where}");
            var timeout = Allowance();
            var request = new DecodeRequest(path, record.Stream.Index, timeout, plan.StallTimeout)
            {
                StartSeconds = start,
                DurationSeconds = start is null ? null : plan.SampleWindowSeconds
            };
            var outcome = decoder.Decode(request, budget.Token);
            Record("decode", track.Ordinal, outcome.Run);
            var result = new DecodeRecord(track.Ordinal, record.Stream.Index, request.StartSeconds, request.DurationSeconds, outcome, runs.Count - 1);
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
            var where = record.StartSeconds is { } at ? $"the window at {Num(at)} s of {track.Name}" : track.Name;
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

        /// <summary>The time one tool run may take: the per-tool limit, or what is left of the analysis, whichever is shorter (never less than a second).</summary>
        private TimeSpan Allowance()
        {
            var remaining = budget.Remaining;
            var allowed = remaining < plan.ToolTimeout ? remaining : plan.ToolTimeout;
            return allowed < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : allowed;
        }

        private string Reason(ToolRun run, TimeSpan timeout) => run.End switch
        {
            ToolEnd.TimedOut => timeout < plan.ToolTimeout ? "time-budget" : "tool-timeout",
            ToolEnd.Stalled => "tool-stalled",
            ToolEnd.Cancelled => "cancelled",
            ToolEnd.OutputLimit => "tool-output-limit",
            ToolEnd.StartFailed => "tool-start-failed",
            _ => run.Crashed ? "tool-crashed" : "tool-exit-nonzero"
        };

        private string Reason(DecodeOutcome outcome, TimeSpan timeout) =>
            outcome.Run.ExitedZero ? "end-not-reported" : Reason(outcome.Run, timeout);

        private string Ended(DecodeOutcome outcome, TimeSpan timeout) =>
            outcome.Run.ExitedZero ? "exited without reporting the end of the stream" : Ended(outcome.Run, timeout);

        private string Ended(ToolRun run, TimeSpan timeout) => run.End switch
        {
            ToolEnd.TimedOut => $"was stopped at the time limit of {Num(timeout.TotalSeconds)} s",
            ToolEnd.Stalled => $"was stopped after {Num(plan.StallTimeout.TotalSeconds)} s without progress",
            ToolEnd.Cancelled => "was cancelled",
            ToolEnd.OutputLimit => "was stopped because it wrote more output than this analysis accepts",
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

        private static (string Reason, string Detail)? Unavailable(ToolAvailability? availability, string tool)
        {
            if (availability is null) return ("tool-not-configured", $"{tool} is needed for this check but no executable was configured.");
            if (availability.Available) return null;
            return (availability.Reason ?? "tool-unavailable",
                $"{tool} at '{availability.Path}' cannot be used ({(availability.Reason ?? "tool-unavailable").Replace('-', ' ')})" +
                (availability.Detail is { Length: > 0 } detail ? $": {detail}" : ".") + " The check did not run.");
        }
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
