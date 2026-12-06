using Mp4Enterprise.Contracts;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Details;
using Mp4Enterprise.Engine.Features.ExternalTools;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>
/// S09 as the user sees it: how external probe and decode results change the state, the exit code, the report and the
/// file page, and above all what a decode that reports nothing is allowed to say.
/// </summary>
public sealed class ExternalReportTests
{
    private const string Fixture = "avc_aac_bframes.mp4";
    private static readonly Lazy<Analyzed> Parsed = new(() => TestPipeline.Run(TestFiles.FixtureBytes(Fixture)));

    private static FakeProber Prober() => new()
    {
        Streams = ExternalFakes.StreamsOf(Parsed.Value),
        Packets = ExternalFakes.PacketsOf(Parsed.Value)
    };

    private static ExternalToolsPlan Plan(DecodeMode decode, Func<DecodeRequest, DecodeOutcome>? answer = null, ProbeMode probe = ProbeMode.Off) => new()
    {
        Probe = probe,
        Decode = decode,
        Prober = Prober(),
        Decoder = answer is null ? new FakeDecoder() : new FakeDecoder { Answer = answer }
    };

    private static (InspectionReport Report, int ExitOnWarning, string FilePage) Inspect(ExternalToolsPlan? plan, CancellationToken token = default)
    {
        using var files = new TestFiles();
        var path = files.Write("input.mp4", TestFiles.FixtureBytes(Fixture));
        using var inspection = new MediaInspection(path);
        var report = inspection.Analyze(new InspectionLimits(), BitstreamMode.Off, token: token, external: plan);
        // The file page as the worker serves it, every page of fields joined.
        var text = new System.Text.StringBuilder();
        for (var offset = 0; ;)
        {
            var page = inspection.Details(EntityKey.File.ToString(), 0, 200, offset);
            foreach (var field in page.Fields) text.Append(field.Section).Append(" | ").Append(field.Name).Append(" | ").Append(field.Value).Append(" | ").AppendLine(field.Meaning);
            offset += page.Fields.Count;
            if (page.Fields.Count == 0 || offset >= page.TotalFields) break;
        }
        return (report, inspection.ExitCode("warning"), text.ToString());
    }

    private static string Text(string page) => page;

    [Fact]
    public void Without_external_tools_the_report_says_that_nothing_was_decoded()
    {
        var (report, exit, page) = Inspect(null);

        Assert.Null(report.ExternalTools);
        Assert.EndsWith("No pixel-range validation or repair. Nothing was decoded.", report.Summary.Scope);
        Assert.Equal(InspectionState.Completed, report.Summary.State);
        Assert.Equal(0, exit);
        var entries = report.Coverage.Where(c => c.Stage is "probe" or "decode").ToArray();
        Assert.Equal(2, entries.Length);
        Assert.All(entries, c => Assert.Equal(("Skipped", "not-requested", false), (c.State, c.Reason, c.Degrades)));
        Assert.DoesNotContain("External tools", Text(page));
    }

    [Fact]
    public void A_clean_full_decode_completes_the_analysis_and_carries_the_caveat_everywhere_it_is_shown()
    {
        var (report, exit, page) = Inspect(Plan(DecodeMode.Full, probe: ProbeMode.Packets));

        Assert.Equal(InspectionState.Completed, report.Summary.State);
        Assert.Equal(0, exit);
        Assert.DoesNotContain(report.Findings, f => f.RuleId.StartsWith("decode.", StringComparison.Ordinal) || f.RuleId.StartsWith("probe.", StringComparison.Ordinal));

        // The summary, the report section, every decode coverage entry and the file page say that this proves nothing.
        Assert.Contains("A full FFmpeg decode was requested. " + ExternalRules.DecodeCaveat, report.Summary.Scope);
        Assert.DoesNotContain("Nothing was decoded.", report.Summary.Scope);
        var external = report.ExternalTools!;
        Assert.Equal(ExternalRules.DecodeCaveat, external.Caveat);
        var decoded = report.Coverage.Where(c => c.Stage == "decode").ToArray();
        Assert.Equal(2, decoded.Length);
        Assert.All(decoded, c => Assert.Contains("This is not proof that the data is undamaged.", c.Detail));
        Assert.Contains(ExternalRules.DecodeCaveat, Text(page));
        Assert.Contains("Observations of the tools named here, not facts of the file.", Text(page));

        // The tool builds and every run are recorded.
        Assert.Equal([("ffprobe", ExternalFakes.Sha, "9.9-fake"), ("ffmpeg", ExternalFakes.Sha, "9.9-fake")], external.Tools.Select(t => (t.Role, t.Sha256!, t.Version!)));
        Assert.Equal(["probe-streams", "probe-packets", "decode", "decode"], external.Runs.Select(r => r.Purpose));
        Assert.All(external.Runs, r => Assert.Equal(("Exited", 0), (r.End, r.ExitCode)));
        Assert.Equal([(1, 0, true), (2, 1, true)], external.Decodes.Select(d => (d.Track, d.StreamIndex, d.ReachedEnd)));
        Assert.All(external.Decodes, d => Assert.Null(d.StartSeconds));
        Assert.All(external.Streams, s => Assert.Equal(("track-id", 0L, null), (s.Association, s.Packets!.Mismatched, s.Packets.FirstMismatchSample)));
    }

    [Fact]
    public void A_report_has_no_field_that_could_carry_a_decode_verdict()
    {
        // The decode records expose counts and the tool's own words. A property named like a verdict would invite a
        // consumer to read "decoded cleanly" as "undamaged".
        var names = new[] { typeof(DecodeRunDto), typeof(ExternalToolsDto), typeof(ToolRunDto), typeof(DecodeOutcome), typeof(DecodeRecord) }
            .SelectMany(t => t.GetProperties()).Select(p => p.Name);
        foreach (var name in names)
            Assert.DoesNotMatch("(?i)passed|valid|ok$|healthy|intact|success|clean|verdict|undamaged", name);
    }

    [Fact]
    public void A_sampled_decode_completes_the_analysis_but_is_listed_as_partial_coverage()
    {
        var (report, exit, page) = Inspect(Plan(DecodeMode.Sampled));

        Assert.Equal(InspectionState.Completed, report.Summary.State);
        Assert.Equal(0, exit);
        Assert.Contains("A sampled FFmpeg decode was requested: only the listed windows were decoded. " + ExternalRules.DecodeCaveat, report.Summary.Scope);
        var decoded = report.Coverage.Where(c => c.Stage == "decode").ToArray();
        Assert.All(decoded, c => Assert.Equal(("Partial", "sampled", false), (c.State, c.Reason, c.Degrades)));
        Assert.Equal(10, report.ExternalTools!.Decodes.Count);
        Assert.All(report.ExternalTools.Decodes, d => Assert.Equal(2d, d.DurationSeconds));
        Assert.Contains("window at", Text(page));
        Assert.Contains("Everything outside the windows was not decoded", Text(page));
    }

    [Fact]
    public void Decoder_errors_fail_the_job_and_a_decoder_that_did_not_finish_makes_it_partial()
    {
        var errors = Inspect(Plan(DecodeMode.Full, r => r.StreamIndex == 0 ? ExternalFakes.Logged(DecodeMessageKind.Error, "error while decoding MB # # #", count: 4) : ExternalFakes.Clean()));
        var finding = Assert.Single(errors.Report.Findings, f => f.RuleId == "decode.error-messages");
        Assert.Equal((Severity.Error, FindingBasis.Interop, 1), (finding.Severity, finding.Basis, errors.ExitOnWarning));
        Assert.Equal(1, errors.Report.Summary.Errors);
        Assert.Contains(errors.Report.Rules, r => r.Id == "decode.error-messages");
        Assert.Contains("4 error lines", errors.FilePage);
        Assert.Contains("the tool reached the end of the range; 60 frames output; not proof that the data is undamaged", errors.FilePage);

        var stalled = Inspect(Plan(DecodeMode.Full, _ => new DecodeOutcome(ExternalFakes.Run("ffmpeg.exe", ToolEnd.TimedOut))));
        Assert.Equal(InspectionState.Partial, stalled.Report.Summary.State);
        Assert.Equal(2, stalled.ExitOnWarning);
        Assert.All(stalled.Report.Coverage.Where(c => c.Stage == "decode"), c => Assert.Equal(("Partial", "tool-timeout", true), (c.State, c.Reason, c.Degrades)));
        Assert.All(stalled.Report.ExternalTools!.Runs.Where(r => r.Purpose == "decode"), r => Assert.Equal(("TimedOut", null), (r.End, r.ExitCode)));
        Assert.Contains("the tool did NOT reach the end of the range", stalled.FilePage);
    }

    [Fact]
    public void A_requested_check_whose_tool_cannot_be_used_makes_the_analysis_partial()
    {
        var plan = new ExternalToolsPlan
        {
            Probe = ProbeMode.Streams,
            Decode = DecodeMode.Full,
            Prober = new FakeProber { Availability = ExternalFakes.Missing("ffprobe", "tool-not-found") },
            Decoder = new FakeDecoder { Availability = ExternalFakes.Missing("ffmpeg", "tool-unrecognized", "Its version banner does not identify it as ffmpeg: \"something else\".") }
        };
        var (report, exit, page) = Inspect(plan);

        Assert.Equal(InspectionState.Partial, report.Summary.State);
        Assert.Equal(2, exit);
        Assert.Equal([("probe", "tool-not-found"), ("decode", "tool-unrecognized")], report.Coverage.Where(c => c.Stage is "probe" or "decode").Select(c => (c.Stage, c.Reason)));
        Assert.Equal([false, false], report.ExternalTools!.Tools.Select(t => t.Available));
        Assert.All(report.ExternalTools.Tools, t => Assert.Null(t.Sha256));
        Assert.Empty(report.ExternalTools.Runs);
        Assert.Contains("not usable", Text(page));
        Assert.Contains("something else", Text(page));
    }

    [Fact]
    public void Cancelling_during_a_tool_run_cancels_the_analysis()
    {
        using var cancel = new CancellationTokenSource();
        var plan = Plan(DecodeMode.Full, _ =>
        {
            cancel.Cancel();
            return new DecodeOutcome(ExternalFakes.Run("ffmpeg.exe", ToolEnd.Cancelled));
        });
        using var files = new TestFiles();
        using var inspection = new MediaInspection(files.Write("input.mp4", TestFiles.FixtureBytes(Fixture)));
        var report = inspection.Analyze(new InspectionLimits(), BitstreamMode.Off, token: cancel.Token, external: plan);

        Assert.Equal(InspectionState.Cancelled, report.Summary.State);
        Assert.Equal(5, inspection.ExitCode("none"));
        Assert.Equal(["cancelled", "cancelled"], report.Coverage.Where(c => c.Stage == "decode").Select(c => c.Reason));
    }

    [Fact]
    public void Every_external_field_of_the_file_page_has_an_explanation()
    {
        using var opened = Snapshots.Keep(TestFiles.FixtureBytes(Fixture),
            new AnalysisOptions { Bitstream = BitstreamMode.Off, External = Plan(DecodeMode.Sampled, probe: ProbeMode.Packets) });
        var page = new DetailsBuilder(opened.Snapshot, opened.Source).Build(new(EntityKey.File));

        var paths = page.Document.Rows.Where(r => !r.IsGroup && r.Path.StartsWith("external.", StringComparison.Ordinal)).Select(r => r.Path).Distinct().Order().ToArray();
        Assert.Equal(["external.decode", "external.stream", "external.tool"], paths);
        Assert.All(paths, path => Assert.NotNull(EngineHelp.Catalog.Resolve(path)));
        Assert.Contains("does not show that the data is undamaged", EngineHelp.Catalog.Resolve("external.decode")!.Summary + EngineHelp.Catalog.Resolve("external.decode")!.Detail);
    }

    [Fact]
    public void An_invalid_plan_is_rejected_before_the_file_is_analyzed()
    {
        using var files = new TestFiles();
        using var inspection = new MediaInspection(files.Write("input.mp4", TestFiles.FixtureBytes(Fixture)));
        Assert.Throws<ArgumentException>(() => inspection.Analyze(new InspectionLimits(), BitstreamMode.Off,
            external: new ExternalToolsPlan { Decode = DecodeMode.Sampled, SampleWindows = 0 }));
    }
}
