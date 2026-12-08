using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Features.ExternalTools;
using Mp4Enterprise.Engine.Features.IndexSamples;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>In-memory stand-ins for the probe and decode ports, and the records they answer with.</summary>
internal static class ExternalFakes
{
    public const string Sha = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    public static ToolAvailability Available(string role) =>
        new(role, $@"C:\tools\{role}.exe", new ToolIdentity(role, $@"C:\tools\{role}.exe", 1234, Sha, $"{role} version 9.9-fake", "9.9-fake"));

    public static ToolAvailability Missing(string role, string reason, string? detail = null) => new(role, $@"C:\tools\{role}.exe", null, reason, detail);

    public static ToolRun Run(string program, ToolEnd end = ToolEnd.Exited, int? exitCode = 0, params string[] stderr) =>
        new(program, ["-fake"], end, end == ToolEnd.Exited ? exitCode : null, TimeSpan.FromMilliseconds(5))
        {
            StderrLines = stderr.Length,
            StderrKept = stderr
        };

    /// <summary>A decode run that exited with code zero, said it reached the end and logged nothing.</summary>
    public static DecodeOutcome Clean(long frames = 60) =>
        new(Run("ffmpeg.exe")) { ReachedEnd = true, Frames = frames, OutTimeMicroseconds = 2_000_000 };

    public static DecodeOutcome Logged(DecodeMessageKind kind, string text, bool outputSide = false, long count = 1)
    {
        var level = kind == DecodeMessageKind.Warning ? "warning" : kind == DecodeMessageKind.Error ? "error" : "info";
        return Clean() with
        {
            Errors = !outputSide && kind == DecodeMessageKind.Error ? count : 0,
            Warnings = !outputSide && kind == DecodeMessageKind.Warning ? count : 0,
            Concealment = !outputSide && kind == DecodeMessageKind.Concealment ? count : 0,
            OutputSideLines = outputSide ? count : 0,
            Messages = [new DecodeMessage(kind, level, outputSide ? "null" : "h264", text, text, count, outputSide)]
        };
    }

    /// <summary>One stream per track, matched by track ID, from timestamp 0 to 60 seconds in a 1/1000 time base.</summary>
    public static List<ProbeStream> StreamsOf(Analyzed file) => file.Movie.Tracks.Select(t => new ProbeStream(t.Ordinal - 1)
    {
        Id = "0x" + t.TrackId.ToString("x"),
        CodecType = t.IsVideo ? "video" : t.IsAudio ? "audio" : "data",
        CodecName = t.IsVideo ? "h264" : t.IsAudio ? "aac" : "unknown",
        TimeBaseNumerator = 1,
        TimeBaseDenominator = 1000,
        StartPts = 0,
        DurationTs = 60_000
    }).ToList();

    /// <summary>The packets a demuxer that agrees with the sample tables would deliver, track after track.</summary>
    public static List<ProbePacket> PacketsOf(Analyzed file)
    {
        var packets = new List<ProbePacket>();
        foreach (var track in file.Index.Tracks)
            for (var i = 0; i < track.Index.Count; i++)
                packets.Add(new ProbePacket(track.Track.Ordinal - 1, null, null, null, track.Index.Size(i), track.Index.Offset(i), track.Index.IsSync(i), false, false));
        return packets;
    }
}

/// <summary>What both stand-ins share: an answer to "which build is this", and a record of when they were asked.</summary>
internal abstract class FakeTool(string role) : IExternalTool
{
    public ToolAvailability Availability { get; init; } = ExternalFakes.Available(role);
    /// <summary>When set, answers an identification from the time it was given (to stand in for a slow or cancelled one).</summary>
    public Func<TimeSpan, TimeSpan, CancellationToken, ToolAvailability>? Identifying { get; init; }
    public List<(TimeSpan Timeout, TimeSpan Stall)> Identifications { get; } = [];
    public string Role => Availability.Role;
    public string Path => Availability.Path;

    public ToolAvailability Identify(TimeSpan timeout, TimeSpan stallTimeout, CancellationToken token)
    {
        Identifications.Add((timeout, stallTimeout));
        return Identifying?.Invoke(timeout, stallTimeout, token) ?? Availability;
    }

    /// <summary>The port's rule: a tool is not run before it was identified as usable.</summary>
    protected void MustBeIdentified()
    {
        if (Identifications.Count == 0 || !Availability.Available) throw new InvalidOperationException($"{Role} was run without having been identified as usable.");
    }
}

internal sealed class FakeProber() : FakeTool("ffprobe"), IProbeBackend
{
    /// <summary>What the parser reports about the output of an exit-zero run: lines it did not understand, and an unfinished record.</summary>
    public long IgnoredLines { get; init; }
    public bool EndsInsideRecord { get; init; }
    public bool PrintsFormat { get; init; } = true;
    /// <summary>The purposes ("streams" or "packets") the integrity values above apply to; both when null.</summary>
    public string? MalformedRun { get; init; }
    public List<ProbeStream> Streams { get; set; } = [];
    public List<ProbePacket> Packets { get; set; } = [];
    public ToolRun? StreamsRun { get; init; }
    public ToolRun? PacketsRun { get; init; }
    public List<ProbeRequest> Requests { get; } = [];

    public ProbeOutcome Probe(ProbeRequest request, IProbeObserver observer, CancellationToken token)
    {
        MustBeIdentified();
        Requests.Add(request);
        long records = 0;
        var odd = MalformedRun is null || MalformedRun == (request.Packets ? "packets" : "streams");
        var (ignored, inside) = odd ? (IgnoredLines, EndsInsideRecord) : (0, false);
        if (!request.Packets)
        {
            foreach (var stream in Streams) { observer.Stream(stream); records++; }
            if (PrintsFormat || !odd)
            {
                observer.Format(new ProbeFormat("mov,mp4,m4a,3gp,3g2,mj2", Streams.Count, "0.000000", "60.000000"));
                records++;
            }
            return new ProbeOutcome(StreamsRun ?? ExternalFakes.Run("ffprobe.exe"), records, ignored, false) { EndedInsideRecord = inside };
        }
        foreach (var packet in Packets)
        {
            if (records >= request.MaxPackets) return new ProbeOutcome(ExternalFakes.Run("ffprobe.exe", ToolEnd.OutputLimit), records, 0, true);
            observer.Packet(packet);
            records++;
        }
        return new ProbeOutcome(PacketsRun ?? ExternalFakes.Run("ffprobe.exe"), records, ignored, false) { EndedInsideRecord = inside };
    }
}

internal sealed class FakeDecoder() : FakeTool("ffmpeg"), IDecodeBackend
{
    public Func<string, bool?> Can { get; init; } = _ => true;
    public Func<DecodeRequest, DecodeOutcome> Answer { get; init; } = _ => ExternalFakes.Clean();
    public List<DecodeRequest> Requests { get; } = [];

    public bool? CanDecode(string codecName)
    {
        MustBeIdentified();
        return Can(codecName);
    }

    public DecodeOutcome Decode(DecodeRequest request, CancellationToken token)
    {
        MustBeIdentified();
        Requests.Add(request);
        return Answer(request);
    }
}

public sealed class ExternalStageTests
{
    private const string MediaPath = @"C:\media\input.mp4";

    private static readonly Lazy<Analyzed> TwoTracks = new(() =>
        TestPipeline.Run(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "avc_aac_bframes.mp4"))));

    private static Analyzed Fixture => TwoTracks.Value;

    private static ExternalResult Run(ExternalToolsPlan plan, Analyzed? file = null, AnalysisBudget? budget = null, long maxPackets = long.MaxValue)
    {
        file ??= Fixture;
        return ExternalStage.Run(plan, file.Movie, file.Index, MediaPath, budget ?? AnalysisBudget.Unlimited(), maxPackets);
    }

    private static FakeProber Prober(Analyzed? file = null) => new()
    {
        Streams = ExternalFakes.StreamsOf(file ?? Fixture),
        Packets = ExternalFakes.PacketsOf(file ?? Fixture)
    };

    private static CoverageEntry Entry(ExternalResult result, string stage, string scope, int track = 0) =>
        Assert.Single(result.Coverage, c => c.Stage == stage && c.Scope == scope && c.Track == track);

    private static CoverageEntry DecodeEntry(ExternalResult result, int track) => Entry(result, "decode", "decode", track);

    private static string[] Rules(ExternalResult result) => result.Findings.Items.Select(f => f.RuleId).Distinct().Order(StringComparer.Ordinal).ToArray();

    // ---- nothing requested ----

    [Fact]
    public void An_analysis_without_external_tools_says_that_nothing_was_probed_or_decoded()
    {
        foreach (var result in new[] { Run(new ExternalToolsPlan()), ExternalStage.Run(null, Fixture.Movie, Fixture.Index, MediaPath, AnalysisBudget.Unlimited(), 10) })
        {
            Assert.False(result.Requested);
            Assert.Empty(result.Findings.Items);
            Assert.Empty(result.Runs);
            Assert.All(result.Coverage, c => Assert.Equal((CoverageState.Skipped, "not-requested", false), (c.State, c.Reason, c.Degrades)));
            Assert.Contains("no frame or audio block was decoded", DecodeEntry(result, 0).Detail);
        }
    }

    // ---- decode: what a clean run may and may not claim ----

    [Fact]
    public void A_full_decode_without_messages_is_complete_coverage_and_never_a_verdict()
    {
        var decoder = new FakeDecoder();
        var result = Run(new ExternalToolsPlan { Decode = DecodeMode.Full, Prober = Prober(), Decoder = decoder });

        Assert.Empty(result.Findings.Items);
        Assert.Equal(2, decoder.Requests.Count);
        Assert.All(decoder.Requests, r => Assert.Equal((null, null, MediaPath), (r.StartSeconds, r.DurationSeconds, r.Path)));
        Assert.Equal([0, 1], decoder.Requests.Select(r => r.StreamIndex));
        foreach (var track in new[] { 1, 2 })
        {
            var entry = DecodeEntry(result, track);
            Assert.Equal((CoverageState.Complete, "complete", false), (entry.State, entry.Reason, entry.Degrades));
            Assert.Contains("The decoder reported no errors or warnings.", entry.Detail);
            Assert.EndsWith("This is not proof that the data is undamaged.", entry.Detail);
        }
        // Nothing the stage produced calls the file or a track intact, valid, good or passed.
        var said = string.Join(" ", result.Coverage.Select(c => c.Detail));
        foreach (var word in new[] { "intact", "passed", "healthy", "no damage", "is sound" })
            Assert.DoesNotContain(word, said, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, CountOf(said, "undamaged"));
        Assert.Equal(2, CountOf(said, "not proof that the data is undamaged"));
    }

    private static int CountOf(string text, string part)
    {
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    [Fact]
    public void The_caveat_is_part_of_the_rule_texts_that_report_decoder_messages()
    {
        Assert.Contains("not proof that the file is undamaged", ExternalRules.DecodeCaveat);
        Assert.Contains("unknown unless the decoder said so", ExternalRules.DecodeCaveat);
    }

    [Fact]
    public void A_sampled_decode_is_partial_coverage_that_names_what_was_not_decoded()
    {
        var decoder = new FakeDecoder();
        var result = Run(new ExternalToolsPlan { Decode = DecodeMode.Sampled, SampleWindows = 3, SampleWindowSeconds = 2, Prober = Prober(), Decoder = decoder });

        // Three windows per track over 60 s: at the start, in the middle and ending at the end.
        Assert.Equal(6, decoder.Requests.Count);
        Assert.Equal([0d, 29d, 58d], decoder.Requests.Where(r => r.StreamIndex == 0).Select(r => r.StartSeconds!.Value));
        Assert.All(decoder.Requests, r => Assert.Equal(2d, r.DurationSeconds));
        foreach (var track in new[] { 1, 2 })
        {
            var entry = DecodeEntry(result, track);
            Assert.Equal((CoverageState.Partial, "sampled", false), (entry.State, entry.Reason, entry.Degrades));
            // What is reported is what the tool said it output, not what was asked of it.
            Assert.Contains("3 window(s) of 2 s, each with decoded output (180 frame(s), 6 s of output time in all).", entry.Detail);
            Assert.EndsWith("The windows were placed between 0 s and 60 s of the stream's own timeline.", entry.Detail);
            Assert.Contains("Everything outside the windows was not decoded", entry.Detail);
            Assert.Contains("not proof that the decoded parts are undamaged", entry.Detail);
        }
        Assert.Empty(result.Findings.Items);
        Assert.Equal([false, true, true], result.Decodes.Where(d => d.Track == 1).Select(d => d.Seeked));
    }

    [Fact]
    public void Sample_windows_that_span_the_stream_decode_it_whole_and_say_so()
    {
        var prober = Prober();
        prober.Streams = prober.Streams.Select(s => s with { DurationTs = 4_000 }).ToList();
        var decoder = new FakeDecoder();
        var result = Run(new ExternalToolsPlan { Decode = DecodeMode.Sampled, SampleWindows = 2, SampleWindowSeconds = 2, Prober = prober, Decoder = decoder });

        Assert.Equal(2, decoder.Requests.Count);
        Assert.All(decoder.Requests, r => Assert.Null(r.StartSeconds));
        Assert.Equal(CoverageState.Complete, DecodeEntry(result, 1).State);
        Assert.Contains("The requested sample windows span the whole stream, so it was decoded in full.", DecodeEntry(result, 1).Detail);
    }

    [Fact]
    public void A_sampled_decode_places_no_windows_when_the_tool_reported_no_duration()
    {
        var prober = Prober();
        prober.Streams = [prober.Streams[0] with { DurationTs = null }, prober.Streams[1] with { TimeBaseDenominator = null }];
        var decoder = new FakeDecoder();
        var result = Run(new ExternalToolsPlan { Decode = DecodeMode.Sampled, Prober = prober, Decoder = decoder });

        // No duration is assumed and no window is guessed: the track is reported as not decoded.
        Assert.Empty(decoder.Requests);
        Assert.Equal((CoverageState.Skipped, "duration-not-reported", true), (DecodeEntry(result, 1).State, DecodeEntry(result, 1).Reason, DecodeEntry(result, 1).Degrades));
        Assert.Equal((CoverageState.Skipped, "stream-times-unusable", true), (DecodeEntry(result, 2).State, DecodeEntry(result, 2).Reason, DecodeEntry(result, 2).Degrades));
        Assert.Contains("time base 1/not reported", DecodeEntry(result, 2).Detail);

        // The same streams with a full decode need no duration.
        var full = Run(new ExternalToolsPlan { Decode = DecodeMode.Full, Prober = prober, Decoder = decoder });
        Assert.Equal(2, decoder.Requests.Count);
        Assert.Equal(CoverageState.Complete, DecodeEntry(full, 1).State);
    }

    // ---- decode: what the decoder said ----

    [Fact]
    public void Decoder_messages_become_findings_and_output_side_lines_alone_do_not()
    {
        ExternalResult With(DecodeOutcome outcome) =>
            Run(new ExternalToolsPlan { Decode = DecodeMode.Full, Prober = Prober(), Decoder = new FakeDecoder { Answer = r => r.StreamIndex == 0 ? outcome : ExternalFakes.Clean() } });

        var errors = With(ExternalFakes.Logged(DecodeMessageKind.Error, "error while decoding MB # # #", count: 3));
        var error = Assert.Single(errors.Findings.Items);
        Assert.Equal(("decode.error-messages", Severity.Error, EntityKey.Track(1)), (error.RuleId, error.Severity, error.Subject));
        Assert.Contains("3 lines at error level while decoding video track 1", error.Message);
        Assert.Contains("\"error while decoding MB # # #\" (3 time(s))", error.Message);
        // The run still finished, so the coverage is complete; it points at the findings instead of repeating a verdict.
        Assert.Equal(CoverageState.Complete, DecodeEntry(errors, 1).State);
        Assert.Contains("3 lines at error level", DecodeEntry(errors, 1).Detail);
        Assert.Contains("see the findings", DecodeEntry(errors, 1).Detail);

        Assert.Equal(["decode.warning-messages"], Rules(With(ExternalFakes.Logged(DecodeMessageKind.Warning, "co located POCs unavailable"))));
        Assert.Equal(["decode.concealment-reported"], Rules(With(ExternalFakes.Logged(DecodeMessageKind.Concealment, "concealing # DC, # AC, # MV errors in P frame"))));

        // Lines of the discarding output stage are consequences of the run, not evidence about the file.
        var outputOnly = With(ExternalFakes.Logged(DecodeMessageKind.Error, "Application provided invalid, non monotonically increasing dts", outputSide: true, count: 9));
        Assert.Empty(outputOnly.Findings.Items);
        Assert.Contains("The decoder reported no errors or warnings.", DecodeEntry(outputOnly, 1).Detail);
    }

    [Fact]
    public void Errors_in_a_window_that_starts_inside_the_stream_are_reported_as_warnings()
    {
        var decoder = new FakeDecoder { Answer = r => r.StreamIndex == 0 ? ExternalFakes.Logged(DecodeMessageKind.Error, "reference picture missing") : ExternalFakes.Clean() };
        var result = Run(new ExternalToolsPlan { Decode = DecodeMode.Sampled, SampleWindows = 2, SampleWindowSeconds = 1, Prober = Prober(), Decoder = decoder });

        var findings = result.Findings.Items.Where(f => f.RuleId == "decode.error-messages").ToArray();
        Assert.Equal([Severity.Error, Severity.Warning], findings.Select(f => f.Severity));
        Assert.DoesNotContain("starts inside the stream", findings[0].Message);
        Assert.Contains("the window at timestamp 59 s of video track 1", findings[1].Message);
        Assert.Contains("The window starts inside the stream, so some of this can stem from starting there.", findings[1].Message);
        Assert.Contains("2 lines at error level", DecodeEntry(result, 1).Detail);
    }

    // ---- decode: failure paths ----

    public static TheoryData<string, ToolEnd, int?, bool, string, string?> DecodeFailures() => new()
    {
        { "time limit", ToolEnd.TimedOut, null, false, "tool-timeout", null },
        { "stall", ToolEnd.Stalled, null, false, "tool-stalled", "decode.tool-failed" },
        { "output limit", ToolEnd.OutputLimit, null, false, "tool-output-limit", null },
        { "not started", ToolEnd.StartFailed, null, false, "tool-start-failed", null },
        { "exit code 1", ToolEnd.Exited, 1, false, "tool-exit-nonzero", "decode.tool-failed" },
        { "exit code 1 after the end", ToolEnd.Exited, 1, true, "tool-exit-nonzero", "decode.tool-failed" },
        { "access violation", ToolEnd.Exited, unchecked((int)0xC0000005), false, "tool-crashed", "decode.tool-failed" },
        { "exit 0 without the end", ToolEnd.Exited, 0, false, "end-not-reported", null }
    };

    [Theory]
    [MemberData(nameof(DecodeFailures))]
    public void A_decode_run_that_does_not_finish_degrades_coverage_with_its_reason(string name, ToolEnd end, int? exitCode, bool reachedEnd, string reason, string? rule)
    {
        Assert.NotEmpty(name);
        var failed = new DecodeOutcome(ExternalFakes.Run("ffmpeg.exe", end, exitCode, "[h264 @ 0000] [fatal] it went wrong")) { ReachedEnd = reachedEnd, Frames = 12 };
        var decoder = new FakeDecoder { Answer = r => r.StreamIndex == 0 ? failed : ExternalFakes.Clean() };
        var result = Run(new ExternalToolsPlan { Decode = DecodeMode.Full, Prober = Prober(), Decoder = decoder });

        var entry = DecodeEntry(result, 1);
        Assert.Equal((CoverageState.Partial, reason, true), (entry.State, entry.Reason, entry.Degrades));
        Assert.Contains("the rest of the stream was not decoded", entry.Detail);
        Assert.Contains("12 frame(s) output", entry.Detail);
        Assert.DoesNotContain("not proof", entry.Detail);
        string[] expected = rule is null ? [] : [rule];
        Assert.Equal(expected, Rules(result));
        if (rule is not null)
        {
            var finding = Assert.Single(result.Findings.Items);
            Assert.Equal(EntityKey.Track(1), finding.Subject);
            Assert.Contains(finding.Evidence!, e => e.Name == "stderr" && e.Value.Contains("it went wrong"));
            if (end == ToolEnd.Exited) Assert.Contains(finding.Evidence!, e => e.Name == "exit-code");
        }
        // The other track is unaffected and the analysis is not cancelled.
        Assert.Equal(CoverageState.Complete, DecodeEntry(result, 2).State);
        Assert.False(result.Cancelled);
        Assert.False(result.Decodes[0].Finished);
    }

    [Fact]
    public void A_crash_is_named_with_its_exception_status()
    {
        var crashed = new DecodeOutcome(ExternalFakes.Run("ffmpeg.exe", ToolEnd.Exited, unchecked((int)0xC0000005)));
        var result = Run(new ExternalToolsPlan { Decode = DecodeMode.Full, Prober = Prober(), Decoder = new FakeDecoder { Answer = _ => crashed } });
        Assert.Contains("FFmpeg crashed (exit code 0xC0000005) while decoding video track 1", DecodeEntry(result, 1).Detail);
        Assert.Contains(result.Findings.Items[0].Evidence!, e => e is { Name: "end", Value: "crashed" });
    }

    [Fact]
    public void Cancellation_during_a_decode_stops_the_remaining_runs()
    {
        using var cancel = new CancellationTokenSource();
        var decoder = new FakeDecoder
        {
            Answer = _ =>
            {
                cancel.Cancel();
                return new DecodeOutcome(ExternalFakes.Run("ffmpeg.exe", ToolEnd.Cancelled));
            }
        };
        var result = Run(new ExternalToolsPlan { Decode = DecodeMode.Full, Prober = Prober(), Decoder = decoder }, budget: AnalysisBudget.Unlimited(cancel.Token));

        Assert.True(result.Cancelled);
        Assert.Single(decoder.Requests);
        Assert.Equal((CoverageState.Partial, "cancelled"), (DecodeEntry(result, 1).State, DecodeEntry(result, 1).Reason));
        Assert.Equal((CoverageState.Skipped, "cancelled", true), (DecodeEntry(result, 2).State, DecodeEntry(result, 2).Reason, DecodeEntry(result, 2).Degrades));
        Assert.Empty(result.Findings.Items);
    }

    [Fact]
    public void A_cancelled_analysis_starts_no_tool()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var prober = Prober();
        var decoder = new FakeDecoder();
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Decode = DecodeMode.Full, Prober = prober, Decoder = decoder }, budget: AnalysisBudget.Unlimited(cancel.Token));

        Assert.Empty(prober.Requests);
        Assert.Empty(decoder.Requests);
        Assert.True(result.Cancelled);
        Assert.Equal(["cancelled", "cancelled", "cancelled"], result.Coverage.Select(c => c.Reason));
        Assert.All(result.Coverage, c => Assert.Equal(CoverageState.Skipped, c.State));

        var notRun = ExternalStage.NotRun(new ExternalToolsPlan { Probe = ProbeMode.Packets, Decode = DecodeMode.Sampled, Prober = prober, Decoder = decoder }, "cancelled");
        Assert.Equal([("probe", "streams"), ("probe", "packets"), ("decode", "decode")], notRun.Coverage.Select(c => (c.Stage, c.Scope)));
        Assert.All(notRun.Coverage, c => Assert.True(c.Degrades));
        Assert.Equal(2, notRun.Tools.Count);
    }

    [Fact]
    public void An_exhausted_time_budget_starts_no_tool_and_a_short_one_bounds_each_run()
    {
        var prober = Prober();
        var spent = new AnalysisBudget(TimeSpan.Zero, long.MaxValue, long.MaxValue, default);
        var result = Run(new ExternalToolsPlan { Decode = DecodeMode.Full, Prober = prober, Decoder = new FakeDecoder() }, budget: spent);
        Assert.Empty(prober.Requests);
        Assert.Equal((CoverageState.Skipped, "time-budget"), (Entry(result, "probe", "streams").State, Entry(result, "probe", "streams").Reason));
        Assert.Equal("streams-unavailable", DecodeEntry(result, 0).Reason);

        // With a minute left, no run is given the ten minutes the plan would allow, and a run stopped at that shorter
        // limit is reported against the analysis budget, not against the tool limit.
        var decoder = new FakeDecoder { Answer = _ => new DecodeOutcome(ExternalFakes.Run("ffmpeg.exe", ToolEnd.TimedOut)) };
        var minute = new AnalysisBudget(TimeSpan.FromMinutes(1), long.MaxValue, long.MaxValue, default);
        var bounded = Run(new ExternalToolsPlan { Decode = DecodeMode.Full, Prober = prober, Decoder = decoder }, budget: minute);
        Assert.All(decoder.Requests, r => Assert.InRange(r.Timeout, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1)));
        Assert.All(prober.Requests, r => Assert.InRange(r.Timeout, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1)));
        Assert.Equal("time-budget", DecodeEntry(bounded, 1).Reason);
    }

    [Fact]
    public void A_track_is_decoded_only_when_the_recorded_build_can_decode_its_codec()
    {
        var decoder = new FakeDecoder { Can = codec => codec == "aac" ? false : null };
        var result = Run(new ExternalToolsPlan { Decode = DecodeMode.Full, Prober = Prober(), Decoder = decoder });

        // "aac" is listed as not decodable; for "h264" the build did not say, so the run is attempted rather than assumed away.
        Assert.Equal([0], decoder.Requests.Select(r => r.StreamIndex));
        Assert.Equal(CoverageState.Complete, DecodeEntry(result, 1).State);
        Assert.Equal((CoverageState.Skipped, "decoder-unavailable", true), (DecodeEntry(result, 2).State, DecodeEntry(result, 2).Reason, DecodeEntry(result, 2).Degrades));
        Assert.Contains("lists no decoder for 'aac'", DecodeEntry(result, 2).Detail);

        var prober = Prober();
        prober.Streams = [prober.Streams[0] with { CodecName = null }, prober.Streams[1] with { CodecName = "unknown" }];
        var unnamed = Run(new ExternalToolsPlan { Decode = DecodeMode.Full, Prober = prober, Decoder = new FakeDecoder() });
        Assert.All(new[] { 1, 2 }, track => Assert.Equal("decoder-unavailable", DecodeEntry(unnamed, track).Reason));
        Assert.Contains("does not identify its codec", DecodeEntry(unnamed, 1).Detail);
    }

    // ---- tools that cannot be used ----

    [Fact]
    public void A_tool_that_is_missing_or_is_not_the_pinned_build_runs_nothing_and_says_why()
    {
        var mismatch = new FakeProber { Availability = ExternalFakes.Missing("ffprobe", "tool-identity-mismatch", "The executable's SHA-256 is aa, not the pinned bb.") };
        var decoder = new FakeDecoder();
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Decode = DecodeMode.Full, Prober = mismatch, Decoder = decoder });

        Assert.Empty(mismatch.Requests);
        Assert.Empty(decoder.Requests);
        Assert.Empty(result.Findings.Items);
        var streams = Entry(result, "probe", "streams");
        Assert.Equal((CoverageState.Skipped, "tool-identity-mismatch", true), (streams.State, streams.Reason, streams.Degrades));
        Assert.Contains("not the pinned bb", streams.Detail);
        Assert.Contains("The check did not run.", streams.Detail);
        Assert.Equal((CoverageState.Skipped, "streams-unavailable", true), (Entry(result, "probe", "packets").State, Entry(result, "probe", "packets").Reason, Entry(result, "probe", "packets").Degrades));
        Assert.Equal((CoverageState.Skipped, "streams-unavailable"), (DecodeEntry(result, 0).State, DecodeEntry(result, 0).Reason));
        Assert.False(result.Tools[0].Available);

        var noDecoder = Run(new ExternalToolsPlan { Decode = DecodeMode.Full, Prober = Prober(), Decoder = new FakeDecoder { Availability = ExternalFakes.Missing("ffmpeg", "tool-not-found") } });
        Assert.Equal((CoverageState.Skipped, "tool-not-found", true), (DecodeEntry(noDecoder, 0).State, DecodeEntry(noDecoder, 0).Reason, DecodeEntry(noDecoder, 0).Degrades));
        Assert.Equal(CoverageState.Complete, Entry(noDecoder, "probe", "streams").State);

        var unconfigured = Run(new ExternalToolsPlan { Probe = ProbeMode.Streams, Decode = DecodeMode.Sampled });
        Assert.Equal("tool-not-configured", Entry(unconfigured, "probe", "streams").Reason);
        Assert.Equal("tool-not-configured", DecodeEntry(unconfigured, 0).Reason);
        Assert.All(unconfigured.Coverage, c => Assert.True(c.Degrades));
    }

    public static TheoryData<ToolEnd, int?, string, bool> ProbeFailures() => new()
    {
        { ToolEnd.Exited, 1, "tool-exit-nonzero", true },
        { ToolEnd.Exited, unchecked((int)0xC00000FD), "tool-crashed", true },
        { ToolEnd.Stalled, null, "tool-stalled", true },
        { ToolEnd.TimedOut, null, "tool-timeout", false },
        { ToolEnd.OutputLimit, null, "tool-output-limit", false },
        { ToolEnd.OutputIncomplete, null, "tool-output-incomplete", false },
        { ToolEnd.StartFailed, null, "tool-start-failed", false }
    };

    [Theory]
    [MemberData(nameof(ProbeFailures))]
    public void A_failed_stream_listing_is_not_used_for_matching_or_decoding(ToolEnd end, int? exitCode, string reason, bool finding)
    {
        var prober = new FakeProber
        {
            Streams = ExternalFakes.StreamsOf(Fixture),
            StreamsRun = ExternalFakes.Run("ffprobe.exe", end, exitCode, "moov atom not found")
        };
        var decoder = new FakeDecoder();
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Decode = DecodeMode.Full, Prober = prober, Decoder = decoder });

        Assert.Single(prober.Requests);
        Assert.Empty(decoder.Requests);
        Assert.Equal((CoverageState.Partial, reason, true), (Entry(result, "probe", "streams").State, Entry(result, "probe", "streams").Reason, Entry(result, "probe", "streams").Degrades));
        Assert.Equal("streams-unavailable", Entry(result, "probe", "packets").Reason);
        Assert.Equal("streams-unavailable", DecodeEntry(result, 0).Reason);
        string[] expected = finding ? ["probe.tool-failed"] : [];
        Assert.Equal(expected, Rules(result));
        if (finding) Assert.Contains("moov atom not found", result.Findings.Items[0].Message);
    }

    [Fact]
    public void A_packet_run_that_fails_leaves_lower_bounds_and_compares_nothing()
    {
        var prober = Prober();
        var failing = new FakeProber
        {
            Streams = prober.Streams,
            Packets = prober.Packets.Take(10).ToList(),
            PacketsRun = ExternalFakes.Run("ffprobe.exe", ToolEnd.Exited, 1, "Invalid data found when processing input")
        };
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Prober = failing });

        Assert.Equal((CoverageState.Partial, "tool-exit-nonzero", true), (Entry(result, "probe", "packets").State, Entry(result, "probe", "packets").Reason, Entry(result, "probe", "packets").Degrades));
        Assert.Contains("the counts are lower bounds", Entry(result, "probe", "packets").Detail);
        Assert.Equal(["probe.tool-failed"], Rules(result));
        foreach (var track in new[] { 1, 2 })
            Assert.Equal((CoverageState.Skipped, "probe-incomplete"), (Entry(result, "probe", "packet-cross-check", track).State, Entry(result, "probe", "packet-cross-check", track).Reason));
    }

    [Fact]
    public void Messages_of_a_probe_that_exits_cleanly_are_reported_without_failing_it()
    {
        var prober = new FakeProber
        {
            Streams = ExternalFakes.StreamsOf(Fixture),
            StreamsRun = ExternalFakes.Run("ffprobe.exe", ToolEnd.Exited, 0, "[mov,mp4,m4a,3gp,3g2,mj2 @ 0000] stream 0, timescale not set")
        };
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Streams, Prober = prober });
        Assert.Equal(CoverageState.Complete, Entry(result, "probe", "streams").State);
        var finding = Assert.Single(result.Findings.Items);
        Assert.Equal("probe.error-messages", finding.RuleId);
        Assert.Contains("timescale not set", finding.Message);
    }

    // ---- stream association ----

    [Fact]
    public void Streams_are_matched_to_tracks_by_unique_track_id_only()
    {
        var matched = Run(new ExternalToolsPlan { Probe = ProbeMode.Streams, Prober = Prober() });
        Assert.Empty(matched.Findings.Items);
        Assert.Equal([(1, "track-id"), (2, "track-id")], matched.Streams.Select(s => (s.Track, s.Association)));
        Assert.Contains("2 matched to a track by track ID", Entry(matched, "probe", "streams").Detail);
        Assert.Contains("the tool's observations, not facts of the file", Entry(matched, "probe", "streams").Detail);

        var streams = ExternalFakes.StreamsOf(Fixture);
        (ProbeStream[] Streams, string[] Associations)[] cases =
        [
            // No id printed: the stream order is not taken as the track order.
            ([streams[0] with { Id = null }, streams[1]], ["id-not-reported", "track-id"]),
            ([streams[0] with { Id = "video" }, streams[1]], ["id-not-reported", "track-id"]),
            // An id no track header declares.
            ([streams[0] with { Id = "0x63" }, streams[1]], ["no-track-with-id", "track-id"]),
            // Two streams claim the same track: neither is attached.
            ([streams[0], streams[1] with { Id = streams[0].Id }], ["ambiguous-id", "ambiguous-id"])
        ];
        foreach (var (reported, associations) in cases)
        {
            var decoder = new FakeDecoder();
            var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Decode = DecodeMode.Full, Prober = new FakeProber { Streams = [.. reported], Packets = ExternalFakes.PacketsOf(Fixture) }, Decoder = decoder });
            Assert.Equal(associations, result.Streams.Select(s => s.Association));
            Assert.Equal(["probe.stream-unassociated"], Rules(result));
            var unmatched = result.Streams.Where(s => s.Track == 0).Select(s => s.Stream.Index).ToArray();
            // Each unmatched stream and each track left without a stream is named; none is compared or decoded.
            Assert.Equal(unmatched.Length * 2, result.Findings.Items.Count);
            foreach (var index in unmatched)
            {
                var track = index + 1;
                Assert.Equal((CoverageState.Skipped, "stream-unassociated", true), (DecodeEntry(result, track).State, DecodeEntry(result, track).Reason, DecodeEntry(result, track).Degrades));
                Assert.DoesNotContain(result.Coverage, c => c.Scope == "packet-cross-check" && c.Track == track);
                Assert.DoesNotContain(decoder.Requests, r => r.StreamIndex == index);
            }
            Assert.Equal(2 - unmatched.Length, decoder.Requests.Count);
        }
    }

    // ---- packet cross-check ----

    [Fact]
    public void Packets_that_agree_with_the_sample_tables_are_complete_coverage_without_findings()
    {
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Prober = Prober() });
        Assert.Empty(result.Findings.Items);
        Assert.Equal(CoverageState.Complete, Entry(result, "probe", "packets").State);
        foreach (var track in Fixture.Index.Tracks)
        {
            var entry = Entry(result, "probe", "packet-cross-check", track.Track.Ordinal);
            Assert.Equal((CoverageState.Complete, false), (entry.State, entry.Degrades));
            Assert.Contains("Timestamps were not compared.", entry.Detail);
            var packets = result.Streams[track.Track.Ordinal - 1].Packets!;
            Assert.Equal((track.Index.Count, track.Index.Count, 0L, -1L, 0L), (packets.Count, packets.Compared, packets.Mismatched, packets.FirstMismatch, packets.NotJudged));
        }
    }

    [Fact]
    public void A_packet_at_another_offset_or_size_is_reported_at_its_sample()
    {
        var prober = Prober();
        var video = Fixture.Index.Tracks[0].Index;
        var at = prober.Packets.FindIndex(p => p.StreamIndex == 0) + 7;
        prober.Packets[at] = prober.Packets[at] with { Position = prober.Packets[at].Position + 1 };
        prober.Packets[at + 3] = prober.Packets[at + 3] with { Size = prober.Packets[at + 3].Size - 1 };
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Prober = prober });

        var finding = Assert.Single(result.Findings.Items);
        Assert.Equal(("probe.packet-layout-mismatch", EntityKey.Sample(1, 8), video.Offset(7)), (finding.RuleId, finding.Subject, finding.Offset!.Value));
        Assert.Contains($"2 of {video.Count} packet(s)", finding.Message);
        Assert.Equal(CoverageState.Complete, Entry(result, "probe", "packet-cross-check", 1).State);
        Assert.Equal(CoverageState.Complete, Entry(result, "probe", "packet-cross-check", 2).State);
    }

    [Fact]
    public void A_different_packet_count_is_reported_and_positions_are_then_not_compared()
    {
        var prober = Prober();
        // Drop one audio packet and shift what follows: without the count check every later packet would "mismatch".
        prober.Packets.RemoveAt(prober.Packets.FindIndex(p => p.StreamIndex == 1) + 2);
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Prober = prober });

        var finding = Assert.Single(result.Findings.Items);
        Assert.Equal(("probe.packet-count-mismatch", Severity.Info, EntityKey.Track(2)), (finding.RuleId, finding.Severity, finding.Subject));
        Assert.Contains("Positions are not compared.", finding.Message);
        Assert.Equal((CoverageState.Partial, "packet-count-differs", false), (Entry(result, "probe", "packet-cross-check", 2).State, Entry(result, "probe", "packet-cross-check", 2).Reason, Entry(result, "probe", "packet-cross-check", 2).Degrades));
        Assert.Equal(CoverageState.Complete, Entry(result, "probe", "packet-cross-check", 1).State);
    }

    [Fact]
    public void A_packet_without_a_printed_position_or_size_is_not_judged()
    {
        var prober = Prober();
        var first = prober.Packets.FindIndex(p => p.StreamIndex == 0);
        prober.Packets[first] = prober.Packets[first] with { Position = null };
        prober.Packets[first + 1] = prober.Packets[first + 1] with { Size = null };
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Prober = prober });

        // A missing value is neither a zero nor a mismatch: the two packets are counted as not judged.
        Assert.Empty(result.Findings.Items);
        var entry = Entry(result, "probe", "packet-cross-check", 1);
        Assert.Equal((CoverageState.Partial, "packets-not-judged", false), (entry.State, entry.Reason, entry.Degrades));
        Assert.Contains("2 packet(s) were not judged", entry.Detail);
        Assert.Equal(2, result.Streams[0].Packets!.NotJudged);
        Assert.Equal(CoverageState.Complete, Entry(result, "probe", "packet-cross-check", 2).State);
    }

    [Fact]
    public void The_packet_limit_stops_the_probe_and_no_count_is_compared()
    {
        var prober = Prober();
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Prober = prober }, maxPackets: 25);

        Assert.Equal(25, prober.Requests[1].MaxPackets);
        Assert.Empty(result.Findings.Items);
        var packets = Entry(result, "probe", "packets");
        Assert.Equal((CoverageState.Partial, "packet-limit", true), (packets.State, packets.Reason, packets.Degrades));
        Assert.Contains("stopped after 25 packet(s)", packets.Detail);
        Assert.Equal(25, result.Streams.Sum(s => s.Packets!.Count));
        Assert.All(new[] { 1, 2 }, track => Assert.Equal("probe-incomplete", Entry(result, "probe", "packet-cross-check", track).Reason));
    }

    [Fact]
    public void Packets_are_not_lined_up_with_a_track_whose_samples_are_not_all_indexed()
    {
        var capped = TestPipeline.Run(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "avc_aac_bframes.mp4")), limits: new IndexLimits(MaxSamplesPerTrack: 20));
        Assert.All(capped.Index.Tracks, t => Assert.True(t.Index.Count < t.Index.DeclaredCount));
        // The tool delivers every packet of the file; the index holds the first twenty samples of each track.
        var prober = new FakeProber { Streams = ExternalFakes.StreamsOf(capped), Packets = ExternalFakes.PacketsOf(Fixture) };
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Prober = prober }, capped);

        // The larger packet count is not a finding: the index, not the file, is short.
        Assert.Empty(result.Findings.Items);
        foreach (var track in new[] { 1, 2 })
        {
            var entry = Entry(result, "probe", "packet-cross-check", track);
            Assert.Equal((CoverageState.Skipped, "native-index-incomplete", false), (entry.State, entry.Reason, entry.Degrades));
            Assert.Equal(0, result.Streams[track - 1].Packets!.Compared);
        }
    }

    // ---- plan ----

    [Fact]
    public void A_plan_outside_its_bounds_is_rejected_before_any_tool_runs()
    {
        var prober = Prober();
        ExternalToolsPlan[] bad =
        [
            new() { Probe = (ProbeMode)9, Prober = prober },
            new() { Decode = (DecodeMode)9, Prober = prober },
            new() { Decode = DecodeMode.Sampled, SampleWindows = 0, Prober = prober },
            new() { Decode = DecodeMode.Sampled, SampleWindows = 65, Prober = prober },
            new() { Decode = DecodeMode.Sampled, SampleWindowSeconds = double.NaN, Prober = prober },
            new() { Decode = DecodeMode.Sampled, SampleWindowSeconds = 0.01, Prober = prober },
            new() { Probe = ProbeMode.Streams, ToolTimeout = TimeSpan.Zero, Prober = prober },
            new() { Probe = ProbeMode.Streams, StallTimeout = TimeSpan.FromHours(2), Prober = prober }
        ];
        foreach (var plan in bad) Assert.Throws<ArgumentException>(() => Run(plan));
        Assert.Empty(prober.Requests);
    }

    [Fact]
    public void Every_run_is_recorded_with_its_purpose_in_the_order_it_happened()
    {
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Decode = DecodeMode.Full, Prober = Prober(), Decoder = new FakeDecoder() });
        Assert.Equal([("probe-streams", 0), ("probe-packets", 0), ("decode", 1), ("decode", 2)], result.Runs.Select(r => (r.Purpose, r.Track)));
        Assert.Equal([2, 3], result.Decodes.Select(d => d.RunIndex));
        Assert.Equal(["ffprobe", "ffmpeg"], result.Tools.Select(t => t.Role));
        Assert.All(result.Tools, t => Assert.Equal(ExternalFakes.Sha, t.Identity!.Sha256));
    }

    // ---- review round 2: sample windows live in the stream's own timeline ----

    private static FakeProber ProberWithTimes(long startPts, long durationTs, long denominator)
    {
        var prober = Prober();
        prober.Streams = prober.Streams.Select(s => s with { TimeBaseDenominator = denominator, StartPts = startPts, DurationTs = durationTs }).ToList();
        return prober;
    }

    [Fact]
    public void Sample_windows_are_placed_between_the_first_and_the_last_timestamp_of_the_stream()
    {
        // A fragmented file whose first fragment starts at decode time 100 s: 2.4 s of media between 100 s and 102.4 s.
        var shifted = new FakeDecoder();
        var plan = new ExternalToolsPlan { Decode = DecodeMode.Sampled, SampleWindows = 5, SampleWindowSeconds = 0.2, Decoder = shifted };
        var result = Run(plan with { Prober = ProberWithTimes(1_280_000, 1_310_720, 12_800) });

        var starts = shifted.Requests.Where(r => r.StreamIndex == 0).Select(r => r.StartSeconds!.Value).ToArray();
        Assert.Equal([100d, 100.55, 101.1, 101.65, 102.2], starts);
        Assert.All(shifted.Requests, r => Assert.InRange(r.StartSeconds!.Value + r.DurationSeconds!.Value, 100.2, 102.4));
        Assert.Equal((CoverageState.Partial, "sampled", false), (DecodeEntry(result, 1).State, DecodeEntry(result, 1).Reason, DecodeEntry(result, 1).Degrades));
        Assert.EndsWith("The windows were placed between 100 s and 102.4 s of the stream's own timeline.", DecodeEntry(result, 1).Detail);
        // Only the first window starts at the stream's first timestamp; the others start inside the stream.
        Assert.Equal([false, true, true, true, true], result.Decodes.Where(d => d.Track == 1).Select(d => d.Seeked));

        // The same 2.4 s starting at zero get the same windows, 100 s earlier.
        var zero = new FakeDecoder();
        Run(plan with { Prober = ProberWithTimes(0, 30_720, 12_800), Decoder = zero });
        Assert.Equal([0d, 0.55, 1.1, 1.65, 2.2], zero.Requests.Where(r => r.StreamIndex == 0).Select(r => r.StartSeconds!.Value));
    }

    [Fact]
    public void Sample_windows_are_not_placed_when_the_stream_times_give_no_range()
    {
        var prober = Prober();
        prober.Streams =
        [
            prober.Streams[0] with { StartPts = null },                 // the first timestamp was not printed: it is not taken to be zero
            prober.Streams[1] with { StartPts = 70_000 }                // the stream would end before it starts
        ];
        var decoder = new FakeDecoder();
        var result = Run(new ExternalToolsPlan { Decode = DecodeMode.Sampled, Prober = prober, Decoder = decoder });

        Assert.Empty(decoder.Requests);
        foreach (var track in new[] { 1, 2 })
            Assert.Equal((CoverageState.Skipped, "stream-times-unusable", true), (DecodeEntry(result, track).State, DecodeEntry(result, track).Reason, DecodeEntry(result, track).Degrades));
        Assert.Contains("first timestamp not reported, duration 60000, time base 1/1000", DecodeEntry(result, 1).Detail);
        Assert.Contains("No value was assumed in their place.", DecodeEntry(result, 1).Detail);
        Assert.Contains("first timestamp 70000, duration 60000", DecodeEntry(result, 2).Detail);

        // With usable values the same plan decodes.
        var usable = new FakeDecoder();
        Run(new ExternalToolsPlan { Decode = DecodeMode.Sampled, Prober = Prober(), Decoder = usable });
        Assert.Equal(10, usable.Requests.Count);
    }

    /// <summary>What FFmpeg reports for a range in which it found nothing to decode: it finishes, with no frame and no output time.</summary>
    private static DecodeOutcome NothingDecoded() => new(ExternalFakes.Run("ffmpeg.exe")) { ReachedEnd = true, Frames = 0, OutputSideLines = 2 };

    [Fact]
    public void A_window_that_finishes_without_decoded_output_is_not_counted_as_decoded()
    {
        // The video track produces output in its first window only; the audio track in every window.
        var decoder = new FakeDecoder { Answer = r => r.StreamIndex == 0 && r.StartSeconds > 0 ? NothingDecoded() : ExternalFakes.Clean() };
        var result = Run(new ExternalToolsPlan { Decode = DecodeMode.Sampled, SampleWindows = 3, SampleWindowSeconds = 2, Prober = Prober(), Decoder = decoder });

        var video = DecodeEntry(result, 1);
        Assert.Equal((CoverageState.Partial, "window-without-output", true), (video.State, video.Reason, video.Degrades));
        Assert.Contains("only 1 of 3 window(s) of 2 s produced decoded output (60 frame(s), 2 s of output time in all).", video.Detail);
        Assert.Contains("2 ended without a decoded frame or any output time (at 29 s, 58 s), so nothing is known to have been decoded there.", video.Detail);
        Assert.DoesNotContain("6 s", video.Detail);
        Assert.Equal([true, false, false], result.Decodes.Where(d => d.Track == 1).Select(d => d.Decoded));
        Assert.All(result.Decodes.Where(d => d.Track == 1), d => Assert.True(d.Finished));

        var audio = DecodeEntry(result, 2);
        Assert.Equal((CoverageState.Partial, "sampled", false), (audio.State, audio.Reason, audio.Degrades));
        Assert.Contains("3 window(s) of 2 s, each with decoded output", audio.Detail);
        Assert.Empty(result.Findings.Items);
    }

    [Fact]
    public void A_whole_stream_decode_that_reports_no_output_is_not_complete_coverage()
    {
        var decoder = new FakeDecoder { Answer = r => r.StreamIndex == 0 ? NothingDecoded() : ExternalFakes.Clean() };
        var result = Run(new ExternalToolsPlan { Decode = DecodeMode.Full, Prober = Prober(), Decoder = decoder });

        Assert.Equal((CoverageState.Partial, "no-output", true), (DecodeEntry(result, 1).State, DecodeEntry(result, 1).Reason, DecodeEntry(result, 1).Degrades));
        Assert.Contains("without reporting a decoded frame or any output time, so nothing is known to have been decoded", DecodeEntry(result, 1).Detail);
        Assert.Equal((CoverageState.Complete, "complete"), (DecodeEntry(result, 2).State, DecodeEntry(result, 2).Reason));

        // Output time alone counts as output: an audio decode reports no frames.
        var audioOnly = Run(new ExternalToolsPlan
        {
            Decode = DecodeMode.Full,
            Prober = Prober(),
            Decoder = new FakeDecoder { Answer = _ => new DecodeOutcome(ExternalFakes.Run("ffmpeg.exe")) { ReachedEnd = true, OutTimeMicroseconds = 1_500_000 } }
        });
        Assert.All(new[] { 1, 2 }, track => Assert.Equal(CoverageState.Complete, DecodeEntry(audioOnly, track).State));
    }

    // ---- review round 2: output that was not read to its end ----

    [Fact]
    public void A_decode_whose_output_was_not_read_to_the_end_is_not_complete_even_when_the_tool_said_it_finished()
    {
        DecodeOutcome Said(ToolEnd end) => new(ExternalFakes.Run("ffmpeg.exe", end)) { ReachedEnd = true, Frames = 1, OutTimeMicroseconds = 40_000 };
        ExternalResult With(ToolEnd end) => Run(new ExternalToolsPlan { Decode = DecodeMode.Full, Prober = Prober(), Decoder = new FakeDecoder { Answer = _ => Said(end) } });

        var incomplete = With(ToolEnd.OutputIncomplete);
        Assert.All(new[] { 1, 2 }, track =>
            Assert.Equal((CoverageState.Partial, "tool-output-incomplete", true), (DecodeEntry(incomplete, track).State, DecodeEntry(incomplete, track).Reason, DecodeEntry(incomplete, track).Degrades)));
        Assert.Contains("its output could not be read to the end because a process it had started kept the output open", DecodeEntry(incomplete, 1).Detail);
        Assert.All(incomplete.Decodes, d => Assert.False(d.Finished));

        var overLimit = With(ToolEnd.OutputLimit);
        Assert.All(new[] { 1, 2 }, track => Assert.Equal((CoverageState.Partial, "tool-output-limit"), (DecodeEntry(overLimit, track).State, DecodeEntry(overLimit, track).Reason)));

        // The same words from a run that ended by itself with its output read to the end.
        Assert.All(new[] { 1, 2 }, track => Assert.Equal(CoverageState.Complete, DecodeEntry(With(ToolEnd.Exited), track).State));
    }

    // ---- review round 2: probe output that was not understood ----

    public static TheoryData<long, bool, bool> MalformedListings() => new()
    {
        { 1, false, true },     // a line that is not part of any record
        { 0, true, true },      // the output stops inside a record
        { 0, false, false }     // no format record closes the listing
    };

    [Theory]
    [MemberData(nameof(MalformedListings))]
    public void A_stream_listing_that_was_not_understood_to_its_end_is_not_used(long ignoredLines, bool endsInsideRecord, bool printsFormat)
    {
        var prober = new FakeProber
        {
            Streams = ExternalFakes.StreamsOf(Fixture),
            Packets = ExternalFakes.PacketsOf(Fixture),
            IgnoredLines = ignoredLines,
            EndsInsideRecord = endsInsideRecord,
            PrintsFormat = printsFormat,
            MalformedRun = "streams"
        };
        var decoder = new FakeDecoder();
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Decode = DecodeMode.Full, Prober = prober, Decoder = decoder });

        var streams = Entry(result, "probe", "streams");
        Assert.Equal((CoverageState.Partial, "tool-output-malformed", true), (streams.State, streams.Reason, streams.Degrades));
        Assert.Contains("FFprobe exited with code 0 while listing the streams, but", streams.Detail);
        Assert.Contains("is not used for the other external checks", streams.Detail);
        Assert.Single(prober.Requests);
        Assert.Empty(decoder.Requests);
        Assert.Equal("streams-unavailable", Entry(result, "probe", "packets").Reason);
        Assert.Equal("streams-unavailable", DecodeEntry(result, 0).Reason);
        Assert.DoesNotContain(result.Coverage, c => c.State == CoverageState.Complete);
    }

    [Theory]
    [InlineData(1, false, "1 line of its output could not be read as part of a record")]
    [InlineData(0, true, "its output ended inside a record")]
    public void A_packet_listing_that_was_not_understood_to_its_end_is_not_an_empty_or_a_shorter_listing(long ignoredLines, bool endsInsideRecord, string why)
    {
        FakeProber Listing(bool malformed, List<ProbePacket> packets) => new()
        {
            Streams = ExternalFakes.StreamsOf(Fixture),
            Packets = packets,
            IgnoredLines = malformed ? ignoredLines : 0,
            EndsInsideRecord = malformed && endsInsideRecord,
            MalformedRun = "packets"
        };

        // Nothing readable at all (garbage only), and all packets but with trouble on the way: neither is a complete listing.
        foreach (var packets in new List<ProbePacket>[] { [], ExternalFakes.PacketsOf(Fixture) })
        {
            var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Prober = Listing(true, packets) });
            var entry = Entry(result, "probe", "packets");
            Assert.Equal((CoverageState.Partial, "tool-output-malformed", true), (entry.State, entry.Reason, entry.Degrades));
            Assert.Contains(why, entry.Detail);
            Assert.Contains("The packets are not known to be all of them", entry.Detail);
            // No count is compared, so a garbage-only listing does not become "0 packets for a track with samples".
            Assert.All(new[] { 1, 2 }, track => Assert.Equal((CoverageState.Skipped, "probe-incomplete"), (Entry(result, "probe", "packet-cross-check", track).State, Entry(result, "probe", "packet-cross-check", track).Reason)));
            Assert.Empty(result.Findings.Items);
            Assert.Equal(CoverageState.Complete, Entry(result, "probe", "streams").State);
        }

        // The same packets from output that was understood to its end.
        var clean = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Prober = Listing(false, ExternalFakes.PacketsOf(Fixture)) });
        Assert.Equal((CoverageState.Complete, "complete"), (Entry(clean, "probe", "packets").State, Entry(clean, "probe", "packets").Reason));
        Assert.All(new[] { 1, 2 }, track => Assert.Equal(CoverageState.Complete, Entry(clean, "probe", "packet-cross-check", track).State));
    }

    // ---- review round 2: tools are identified inside the analysis ----

    [Fact]
    public void Each_tool_is_identified_once_when_first_needed_and_within_the_time_one_run_may_take()
    {
        var prober = Prober();
        var decoder = new FakeDecoder();
        var minute = new AnalysisBudget(TimeSpan.FromMinutes(1), long.MaxValue, long.MaxValue, default);
        var result = Run(new ExternalToolsPlan
        {
            Probe = ProbeMode.Packets,
            Decode = DecodeMode.Full,
            Prober = prober,
            Decoder = decoder,
            ToolTimeout = TimeSpan.FromMinutes(10),
            StallTimeout = TimeSpan.FromSeconds(7)
        }, budget: minute);

        // Two probe runs and two decode runs, one identification each; none is given more than is left of the analysis.
        var probe = Assert.Single(prober.Identifications);
        var decode = Assert.Single(decoder.Identifications);
        Assert.All(new[] { probe, decode }, asked =>
        {
            Assert.InRange(asked.Timeout, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
            Assert.Equal(TimeSpan.FromSeconds(7), asked.Stall);
        });
        Assert.All(result.Tools, t => Assert.True(t.Available));

        // With all of the analysis's time to spare, the per-tool limit is what bounds it.
        var unhurried = Prober();
        Run(new ExternalToolsPlan { Probe = ProbeMode.Streams, Prober = unhurried, ToolTimeout = TimeSpan.FromSeconds(3) });
        Assert.Equal(TimeSpan.FromSeconds(3), Assert.Single(unhurried.Identifications).Timeout);
    }

    [Fact]
    public void A_tool_that_does_not_identify_itself_in_time_is_not_used()
    {
        var slow = new FakeProber
        {
            Streams = ExternalFakes.StreamsOf(Fixture),
            Identifying = (timeout, _, _) => ExternalFakes.Missing("ffprobe", "tool-timeout", $"It did not answer -version within the {timeout.TotalSeconds:0} s allowed for identifying the tool.")
        };
        var decoder = new FakeDecoder();
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Decode = DecodeMode.Full, Prober = slow, Decoder = decoder, ToolTimeout = TimeSpan.FromSeconds(1) });

        Assert.Empty(slow.Requests);
        Assert.Empty(decoder.Requests);
        var streams = Entry(result, "probe", "streams");
        Assert.Equal((CoverageState.Skipped, "tool-timeout", true), (streams.State, streams.Reason, streams.Degrades));
        Assert.Contains("within the 1 s allowed for identifying the tool", streams.Detail);
        Assert.Equal(("ffprobe", false, "tool-timeout"), (result.Tools[0].Role, result.Tools[0].Available, result.Tools[0].Reason));
        Assert.Equal("streams-unavailable", DecodeEntry(result, 0).Reason);

        // The same tool answering in time is used.
        var prompt = Prober();
        var used = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Prober = prompt, ToolTimeout = TimeSpan.FromSeconds(1) });
        Assert.Equal(2, prompt.Requests.Count);
        Assert.Equal(CoverageState.Complete, Entry(used, "probe", "streams").State);
    }

    [Fact]
    public void A_tool_is_neither_read_nor_run_once_the_analysis_has_to_stop()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var spent = new AnalysisBudget(TimeSpan.Zero, long.MaxValue, long.MaxValue, default);
        foreach (var budget in new[] { AnalysisBudget.Unlimited(cancel.Token), spent })
        {
            var prober = Prober();
            var decoder = new FakeDecoder();
            var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Decode = DecodeMode.Full, Prober = prober, Decoder = decoder }, budget: budget);

            Assert.Empty(prober.Identifications);
            Assert.Empty(decoder.Identifications);
            Assert.Equal([("ffprobe", "not-identified"), ("ffmpeg", "not-identified")], result.Tools.Select(t => (t.Role, t.Reason!)));
            Assert.All(result.Tools, t => Assert.Null(t.Identity));
        }

        // An identification that is itself cancelled counts as a cancelled analysis and starts nothing after it.
        var interrupted = new FakeProber { Streams = ExternalFakes.StreamsOf(Fixture), Identifying = (_, _, _) => ExternalFakes.Missing("ffprobe", "cancelled") };
        var after = new FakeDecoder();
        var stopped = Run(new ExternalToolsPlan { Probe = ProbeMode.Streams, Decode = DecodeMode.Full, Prober = interrupted, Decoder = after });
        Assert.True(stopped.Cancelled);
        Assert.Empty(after.Identifications);
        Assert.Equal(["cancelled", "cancelled"], stopped.Coverage.Select(c => c.Reason));
    }

    // ---- review round 3: identification and the runs after it share the time the analysis has left ----

    private static AnalysisBudget TimeOnly(TimeSpan time) => new(time, long.MaxValue, long.MaxValue, default);

    [Fact]
    public void A_run_gets_only_what_identifying_its_tool_left_of_the_analysis_and_is_held_against_the_analysis()
    {
        var second = TimeSpan.FromSeconds(1);
        FakeProber Listing(int identifyingMilliseconds) => new()
        {
            Streams = ExternalFakes.StreamsOf(Fixture),
            Identifying = (_, _, _) =>
            {
                Thread.Sleep(identifyingMilliseconds);
                return ExternalFakes.Available("ffprobe");
            },
            // The listing does not finish in the time it is given.
            StreamsRun = ExternalFakes.Run("ffprobe.exe", ToolEnd.TimedOut)
        };

        // One second for the analysis and one second per tool run; identifying the tool takes a quarter of it.
        var prober = Listing(250);
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Streams, Prober = prober, ToolTimeout = second }, budget: TimeOnly(second));

        // The run is not given a second of its own on top: it gets what is left, and less than the tool limit.
        var request = Assert.Single(prober.Requests);
        Assert.InRange(request.Timeout, TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(750));
        Assert.InRange(Assert.Single(prober.Identifications).Timeout, TimeSpan.FromMilliseconds(1), second);
        // What stopped it was the analysis running out of time, not the tool limit.
        var entry = Entry(result, "probe", "streams");
        Assert.Equal((CoverageState.Partial, "time-budget", true), (entry.State, entry.Reason, entry.Degrades));
        Assert.Contains("all the time the analysis had left", entry.Detail);
        Assert.True(result.Tools[0].Available);

        // With time to spare, the same run gets the whole tool limit and is held against that limit.
        var unhurried = Listing(0);
        var limited = Run(new ExternalToolsPlan { Probe = ProbeMode.Streams, Prober = unhurried, ToolTimeout = second });
        Assert.Equal(second, Assert.Single(unhurried.Requests).Timeout);
        Assert.Equal((CoverageState.Partial, "tool-timeout"), (Entry(limited, "probe", "streams").State, Entry(limited, "probe", "streams").Reason));
        Assert.Contains("was stopped at the time limit of 1 s", Entry(limited, "probe", "streams").Detail);
    }

    [Fact]
    public void A_tool_whose_identification_used_all_the_time_that_was_left_is_not_run()
    {
        var prober = new FakeProber
        {
            Streams = ExternalFakes.StreamsOf(Fixture),
            Identifying = (_, _, _) =>
            {
                Thread.Sleep(400);
                return ExternalFakes.Available("ffprobe");
            }
        };
        var decoder = new FakeDecoder();
        var result = Run(new ExternalToolsPlan { Probe = ProbeMode.Packets, Decode = DecodeMode.Full, Prober = prober, Decoder = decoder, ToolTimeout = TimeSpan.FromSeconds(1) },
            budget: TimeOnly(TimeSpan.FromMilliseconds(300)));

        // The tool is known, and that is all: no run is started with time the analysis no longer has.
        Assert.Empty(prober.Requests);
        Assert.Empty(decoder.Identifications);
        Assert.Empty(result.Runs);
        var entry = Entry(result, "probe", "streams");
        Assert.Equal((CoverageState.Skipped, "time-budget", true), (entry.State, entry.Reason, entry.Degrades));
        Assert.Contains("identifying it used the time the analysis had left", entry.Detail);
        Assert.Equal([("ffprobe", true, (string?)null), ("ffmpeg", false, "not-identified")], result.Tools.Select(t => (t.Role, t.Available, t.Reason)));
    }

    [Fact]
    public void A_tool_that_ran_out_of_time_identifying_itself_is_held_against_whichever_limit_cut_it_short()
    {
        FakeProber Slow() => new()
        {
            Streams = ExternalFakes.StreamsOf(Fixture),
            Identifying = (timeout, _, _) => ExternalFakes.Missing("ffprobe", "tool-timeout", $"It did not answer within {timeout.TotalSeconds:0.#} s.")
        };
        var plan = new ExternalToolsPlan { Probe = ProbeMode.Streams, ToolTimeout = TimeSpan.FromSeconds(10) };

        // Two seconds left of the analysis, ten allowed per tool: the analysis is what ran out.
        var hurried = Slow();
        var cut = Run(plan with { Prober = hurried }, budget: TimeOnly(TimeSpan.FromSeconds(2)));
        Assert.InRange(Assert.Single(hurried.Identifications).Timeout, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        Assert.Equal((CoverageState.Skipped, "time-budget", true), (Entry(cut, "probe", "streams").State, Entry(cut, "probe", "streams").Reason, Entry(cut, "probe", "streams").Degrades));
        Assert.Contains("That was all the time the analysis had left.", Entry(cut, "probe", "streams").Detail);
        // The tool's own record keeps what happened to the tool.
        Assert.Equal("tool-timeout", cut.Tools[0].Reason);

        // The whole ten seconds: the tool limit is what ran out.
        var whole = Run(plan with { Prober = Slow() });
        Assert.Equal((CoverageState.Skipped, "tool-timeout"), (Entry(whole, "probe", "streams").State, Entry(whole, "probe", "streams").Reason));
        Assert.DoesNotContain("the analysis had left", Entry(whole, "probe", "streams").Detail);
    }
}
