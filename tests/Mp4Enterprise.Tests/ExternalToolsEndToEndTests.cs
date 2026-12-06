using System.Text;
using System.Text.Json;
using Mp4Enterprise.Adapters.FFmpeg;
using Mp4Enterprise.Contracts;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine;
using Mp4Enterprise.Engine.Features.ExternalTools;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Tests;

/// <summary>S09: the "externalTools" part of a job request.</summary>
public sealed class ExternalToolOptionsTests
{
    private static readonly ToolPathOptions Ffprobe = new() { Path = @"C:\tools\ffprobe.exe" };
    private static readonly ToolPathOptions Ffmpeg = new() { Path = @"C:\tools\ffmpeg.exe" };

    private static InspectionRequest Request(ExternalToolOptions? external) => new()
    {
        JobId = "test",
        InputPath = @"C:\in.mp4",
        ResultPath = @"C:\out.json",
        Logging = new() { Destination = "stdout" },
        ExternalTools = external
    };

    [Fact]
    public void Nothing_runs_unless_a_mode_is_requested_and_every_mode_names_its_tools()
    {
        Request(null).Validate(true);
        var none = new ExternalToolOptions();
        Assert.Equal((ProbeMode.Off, DecodeMode.Off), (none.Probe, none.Decode));
        Request(none).Validate(true);
        Request(new() { Probe = ProbeMode.Packets, Ffprobe = Ffprobe }).Validate(true);
        Request(new() { Decode = DecodeMode.Sampled, Ffprobe = Ffprobe, Ffmpeg = Ffmpeg }).Validate(true);
        Request(new() { Probe = ProbeMode.Streams, Decode = DecodeMode.Full, Ffprobe = Ffprobe with { Sha256 = new string('a', 64) }, Ffmpeg = Ffmpeg with { Sha256 = new string('F', 64) } }).Validate(true);

        ExternalToolOptions[] invalid =
        [
            // A mode without the executable it needs: no tool is searched for on the machine.
            new() { Probe = ProbeMode.Streams },
            new() { Decode = DecodeMode.Full, Ffprobe = Ffprobe },
            // Decoding needs FFprobe too, because tracks are matched to streams through it.
            new() { Decode = DecodeMode.Full, Ffmpeg = Ffmpeg },
            new() { Probe = (ProbeMode)7, Ffprobe = Ffprobe },
            new() { Decode = (DecodeMode)7, Ffprobe = Ffprobe, Ffmpeg = Ffmpeg },
            new() { Probe = ProbeMode.Streams, Ffprobe = new() { Path = "ffprobe.exe" } },
            new() { Probe = ProbeMode.Streams, Ffprobe = new() { Path = @"\\server\share\ffprobe.exe" } },
            new() { Probe = ProbeMode.Streams, Ffprobe = Ffprobe with { Sha256 = "abc" } },
            new() { Probe = ProbeMode.Streams, Ffprobe = Ffprobe with { Sha256 = new string('g', 64) } },
            new() { Probe = ProbeMode.Streams, Ffprobe = Ffprobe, SampleWindows = 0 },
            new() { Probe = ProbeMode.Streams, Ffprobe = Ffprobe, SampleWindows = 65 },
            new() { Probe = ProbeMode.Streams, Ffprobe = Ffprobe, SampleWindowSeconds = 0 },
            new() { Probe = ProbeMode.Streams, Ffprobe = Ffprobe, ToolTimeoutSeconds = 0 },
            new() { Probe = ProbeMode.Streams, Ffprobe = Ffprobe, StallSeconds = 3601 },
            // A tool path may not be the input, the result or the other tool.
            new() { Probe = ProbeMode.Streams, Ffprobe = new() { Path = @"C:\in.mp4" } },
            new() { Probe = ProbeMode.Streams, Ffprobe = new() { Path = @"C:\OUT.json" } },
            new() { Decode = DecodeMode.Full, Ffprobe = Ffprobe, Ffmpeg = Ffprobe }
        ];
        foreach (var options in invalid) Assert.Throws<ArgumentException>(() => Request(options).Validate(true));
    }

    [Fact]
    public void The_request_json_names_modes_in_words_and_rejects_unknown_fields()
    {
        var request = WireJson.Read<InspectionRequest>(Encoding.UTF8.GetBytes("""
            {"jobId":"a","inputPath":"C:\\in.mp4","resultPath":"C:\\out.json","logging":{"destination":"stdout"},
             "externalTools":{"ffprobe":{"path":"C:\\tools\\ffprobe.exe","sha256":"0000000000000000000000000000000000000000000000000000000000000000"},
                              "ffmpeg":{"path":"C:\\tools\\ffmpeg.exe"},"probe":"packets","decode":"sampled","sampleWindows":3,"sampleWindowSeconds":4,
                              "toolTimeoutSeconds":120,"stallSeconds":10}}
            """));
        request.Validate(true);
        var external = request.ExternalTools!;
        Assert.Equal((ProbeMode.Packets, DecodeMode.Sampled, 3, 4, 120, 10), (external.Probe, external.Decode, external.SampleWindows, external.SampleWindowSeconds, external.ToolTimeoutSeconds, external.StallSeconds));
        Assert.Equal((@"C:\tools\ffprobe.exe", 64, null), (external.Ffprobe!.Path, external.Ffprobe.Sha256!.Length, external.Ffmpeg!.Sha256));

        // A request written before S09 has no such member and asks for no tool.
        Assert.Null(WireJson.Read<InspectionRequest>("""{"jobId":"a","inputPath":"C:\\in.mp4","logging":{"destination":"stdout"}}"""u8.ToArray()).ExternalTools);
        foreach (var json in new[]
        {
            """{"jobId":"a","inputPath":"C:\\in.mp4","logging":{},"externalTools":{"searchPath":true}}""",
            """{"jobId":"a","inputPath":"C:\\in.mp4","logging":{},"externalTools":{"ffmpeg":{"path":"C:\\f.exe","arguments":["-y"]}}}""",
            """{"jobId":"a","inputPath":"C:\\in.mp4","logging":{},"externalTools":{"decode":"repair"}}"""
        })
            Assert.Throws<JsonException>(() => WireJson.Read<InspectionRequest>(Encoding.UTF8.GetBytes(json)));
    }
}

/// <summary>S09 through the windowless worker, with scripted stand-ins for the tools.</summary>
public sealed class ExternalToolsWorkerTests
{
    private const string OneAudioStream = """
        [STREAM]
        index=0
        codec_name=aac
        codec_type=audio
        id=0x1
        time_base=1/44100
        duration_ts=88200
        [/STREAM]
        [FORMAT]
        format_name=mov,mp4,m4a,3gp,3g2,mj2
        nb_streams=1
        [/FORMAT]
        """;

    private const string CleanDecode = """
        out frame=60
        out out_time_us=2000000
        out progress=end
        """;

    private sealed record Job(int Exit, JobResult Result, LogEvent[] Events, string InputPath)
    {
        public InspectionReport Report => Result.Inspection!;
        public ExternalToolsDto External => Report.ExternalTools!;
        public CoverageDto[] Coverage(string stage) => Report.Coverage.Where(c => c.Stage == stage).ToArray();
    }

    private static async Task<Job> RunAsync(TestFiles files, string fixture, ExternalToolOptions external, string failOn = "error")
    {
        var request = new InspectionRequest
        {
            JobId = "external-tools",
            InputPath = files.Write("input " + fixture, TestFiles.FixtureBytes(fixture)),
            ResultPath = files.PathFor("result.json"),
            FailOn = failOn,
            Logging = new() { Destination = "file", Path = files.PathFor("log.jsonl") },
            ExternalTools = external
        };
        var requestPath = files.Write("job.json", JsonSerializer.SerializeToUtf8Bytes(request, WireJson.Options));
        var (exit, _, stderr) = await WorkerTests.RunBatchAsync(requestPath);
        Assert.Empty(stderr);
        var events = File.ReadAllLines(request.Logging.Path!).Where(l => l.Length > 0).Select(l => WireJson.Read<LogEvent>(Encoding.UTF8.GetBytes(l))).ToArray();
        return new Job(exit, WireJson.Read<JobResult>(File.ReadAllBytes(request.ResultPath)), events, request.InputPath);
    }

    [Fact]
    public async Task A_job_records_the_tool_builds_every_run_and_the_caveat()
    {
        using var files = new TestFiles();
        using var tools = new FakeTools();
        tools.Write("streams.txt", FfmpegBackendTests.StreamListing);
        tools.Script("ffprobe", "outfile streams.txt");
        tools.Script("ffmpeg", CleanDecode);
        var job = await RunAsync(files, "avc_aac_bframes.mp4", new()
        {
            Probe = ProbeMode.Streams,
            Decode = DecodeMode.Full,
            Ffprobe = new() { Path = tools.Ffprobe, Sha256 = FakeTools.Sha256Of(tools.Ffprobe) },
            Ffmpeg = new() { Path = tools.Ffmpeg }
        });

        Assert.Equal((0, "completed", InspectionState.Completed), (job.Exit, job.Result.Status, job.Report.Summary.State));
        Assert.Equal([("ffprobe", true, FakeTools.Sha256Of(tools.Ffprobe), "9.9-fake"), ("ffmpeg", true, FakeTools.Sha256Of(tools.Ffmpeg), "9.9-fake")],
            job.External.Tools.Select(t => (t.Role, t.Available, t.Sha256!, t.Version!)));
        Assert.Equal("--enable-gpl --enable-fake", job.External.Tools[0].Configuration);
        Assert.Equal(["probe-streams", "decode", "decode"], job.External.Runs.Select(r => r.Purpose));
        Assert.All(job.External.Runs, r => Assert.Equal(("Exited", 0, "file:" + job.InputPath), (r.End, r.ExitCode, r.Arguments.Single(a => a.StartsWith("file:", StringComparison.Ordinal)))));
        Assert.Equal([(1, true, 60L), (2, true, 60L)], job.External.Decodes.Select(d => (d.Track, d.ReachedEnd, d.Frames!.Value)));

        // A decode that reported nothing completes the coverage and is never worded as a clean bill of health.
        var decoded = job.Coverage("decode");
        Assert.Equal(2, decoded.Length);
        Assert.All(decoded, c => Assert.Equal(("Complete", "complete"), (c.State, c.Reason)));
        Assert.All(decoded, c => Assert.EndsWith("This is not proof that the data is undamaged.", c.Detail));
        Assert.Contains("A decoder run that reports no errors is not proof that the file is undamaged.", job.Report.Summary.Scope);
        Assert.Contains("not proof that the file is undamaged", job.External.Caveat);
        Assert.DoesNotContain(job.Report.Findings, f => f.RuleId.StartsWith("decode.", StringComparison.Ordinal));

        var identified = job.Events.Where(e => e.Code == "tool-identified").ToArray();
        Assert.Equal(2, identified.Length);
        Assert.Contains(FakeTools.Sha256Of(tools.Ffmpeg), identified[1].Message);
        Assert.DoesNotContain(job.Events, e => e.Code == "tool-unavailable");
    }

    [Fact]
    public async Task A_tool_that_crashes_degrades_the_job_and_is_reported_with_its_exit_code()
    {
        using var files = new TestFiles();
        using var tools = new FakeTools();
        tools.Write("streams.txt", OneAudioStream);
        tools.Script("ffprobe", "outfile streams.txt");
        tools.Script("ffmpeg", """
            out frame=3
            out progress=continue
            err [aac @ 000001] [error] something inside the decoder
            exit 0xC0000005
            """);
        var options = new ExternalToolOptions { Decode = DecodeMode.Full, Ffprobe = new() { Path = tools.Ffprobe }, Ffmpeg = new() { Path = tools.Ffmpeg } };
        var job = await RunAsync(files, "aac_only.m4a", options);

        // With the default threshold the findings are warnings and one error; the job fails on the decoder's error line.
        Assert.Equal((1, InspectionState.Partial), (job.Exit, job.Report.Summary.State));
        var entry = Assert.Single(job.Coverage("decode"));
        Assert.Equal(("Partial", "tool-crashed", true), (entry.State, entry.Reason, entry.Degrades));
        Assert.Contains("crashed (exit code 0xC0000005)", entry.Detail);
        Assert.DoesNotContain("not proof", entry.Detail);
        Assert.Equal(["decode.error-messages", "decode.tool-failed"], job.Report.Findings.Where(f => f.RuleId.StartsWith("decode.", StringComparison.Ordinal)).Select(f => f.RuleId).Order());
        var run = Assert.Single(job.External.Runs, r => r.Purpose == "decode");
        Assert.Equal(("Exited", unchecked((int)0xC0000005), 1L), (run.End, run.ExitCode, run.StderrLines));
        Assert.Equal((false, 3L), (job.External.Decodes[0].ReachedEnd, job.External.Decodes[0].Frames!.Value));
    }

    [Fact]
    public async Task A_tool_that_hangs_is_stopped_at_the_tool_time_limit_and_the_job_still_completes()
    {
        using var files = new TestFiles();
        using var tools = new FakeTools();
        tools.Write("streams.txt", OneAudioStream);
        tools.Script("ffprobe", "outfile streams.txt");
        tools.Script("ffmpeg", "hang");
        var options = new ExternalToolOptions { Decode = DecodeMode.Full, ToolTimeoutSeconds = 2, Ffprobe = new() { Path = tools.Ffprobe }, Ffmpeg = new() { Path = tools.Ffmpeg } };
        var job = await RunAsync(files, "aac_only.m4a", options);

        Assert.Equal((2, InspectionState.Partial), (job.Exit, job.Report.Summary.State));
        var entry = Assert.Single(job.Coverage("decode"));
        Assert.Equal(("Partial", "tool-timeout", true), (entry.State, entry.Reason, entry.Degrades));
        Assert.Contains("was stopped at the time limit of 2 s", entry.Detail);
        var run = Assert.Single(job.External.Runs, r => r.Purpose == "decode");
        Assert.Equal(("TimedOut", null), (run.End, run.ExitCode));
        Assert.InRange(run.ElapsedMilliseconds, 2000, 15000);
    }

    [Fact]
    public async Task A_tool_that_does_not_match_its_pinned_hash_is_never_run()
    {
        using var files = new TestFiles();
        using var tools = new FakeTools();
        tools.Write("streams.txt", OneAudioStream);
        tools.Script("ffprobe", "outfile streams.txt");
        // Any start of the ffmpeg stand-in, even for its version, would leave this file behind.
        tools.Script("ffmpeg", "pid ran.pid", version: "pid ran.pid\n" + FakeTools.Version("ffmpeg"), codecs: "pid ran.pid");
        var options = new ExternalToolOptions
        {
            Probe = ProbeMode.Streams,
            Decode = DecodeMode.Sampled,
            Ffprobe = new() { Path = tools.Ffprobe },
            Ffmpeg = new() { Path = tools.Ffmpeg, Sha256 = new string('0', 64) }
        };
        var job = await RunAsync(files, "aac_only.m4a", options);

        Assert.False(File.Exists(tools.PathFor("ran.pid")));
        Assert.Equal((2, InspectionState.Partial), (job.Exit, job.Report.Summary.State));
        var entry = Assert.Single(job.Coverage("decode"));
        Assert.Equal(("Skipped", "tool-identity-mismatch", true), (entry.State, entry.Reason, entry.Degrades));
        Assert.Equal([true, false], job.External.Tools.Select(t => t.Available));
        Assert.Equal((null, "tool-identity-mismatch"), (job.External.Tools[1].Sha256, job.External.Tools[1].Reason));
        Assert.Equal(["probe-streams"], job.External.Runs.Select(r => r.Purpose));
        Assert.Empty(job.External.Decodes);
        var unavailable = Assert.Single(job.Events, e => e.Code == "tool-unavailable");
        Assert.Equal("warning", unavailable.Level);
        // The probe that could run did run.
        Assert.Equal(("Complete", "complete"), (job.Coverage("probe")[0].State, job.Coverage("probe")[0].Reason));
    }
}

/// <summary>Where a real FFmpeg build for the comparison tests is, if there is one. Nothing is downloaded and PATH is not searched.</summary>
internal static class RealFfmpeg
{
    public const string Missing = @"No FFmpeg build at artifacts\tools\ffmpeg\bin (or MP4ENTERPRISE_FFMPEG_BIN); the comparison with a real build was not run.";

    public static string? Bin { get; } = Find();
    public static string Ffprobe => Path.Combine(Bin!, "ffprobe.exe");
    public static string Ffmpeg => Path.Combine(Bin!, "ffmpeg.exe");

    private static string? Find()
    {
        static bool Has(string directory) => File.Exists(Path.Combine(directory, "ffprobe.exe")) && File.Exists(Path.Combine(directory, "ffmpeg.exe"));

        if (Environment.GetEnvironmentVariable("MP4ENTERPRISE_FFMPEG_BIN") is { Length: > 0 } configured && Path.IsPathFullyQualified(configured))
            return Has(configured) ? configured : null;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (!File.Exists(Path.Combine(directory.FullName, "Mp4Enterprise.slnx"))) continue;
            var bin = Path.Combine(directory.FullName, "artifacts", "tools", "ffmpeg", "bin");
            return Has(bin) ? bin : null;
        }
        return null;
    }
}

public sealed class RealFfmpegFactAttribute : FactAttribute
{
    public RealFfmpegFactAttribute()
    {
        if (RealFfmpeg.Bin is null) Skip = RealFfmpeg.Missing;
    }
}

public sealed class RealFfmpegTheoryAttribute : TheoryAttribute
{
    public RealFfmpegTheoryAttribute()
    {
        if (RealFfmpeg.Bin is null) Skip = RealFfmpeg.Missing;
    }
}

/// <summary>Identifies the real tools once for all tests of the class and holds them for that long.</summary>
public sealed class RealFfmpegTools : IDisposable
{
    private readonly FfmpegTools? tools = RealFfmpeg.Bin is null ? null : FfmpegTools.Open(new FfmpegToolPath(RealFfmpeg.Ffprobe), new FfmpegToolPath(RealFfmpeg.Ffmpeg));

    public IProbeBackend Prober => tools!.Prober!;
    public IDecodeBackend Decoder => tools!.Decoder!;
    public void Dispose() => tools?.Dispose();
}

/// <summary>
/// S09 against a real FFmpeg build, when one is present: the adapter's reading of real output, and the committed
/// fixtures as a differential check of the native sample index. Skipped, with a reason, when there is no build.
/// </summary>
[Trait("Category", "RealFfmpeg")]
public sealed class RealFfmpegTests(RealFfmpegTools tools) : IClassFixture<RealFfmpegTools>
{
    public static TheoryData<string> Fixtures()
    {
        var data = new TheoryData<string>();
        foreach (var path in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures")).Order())
            if (Path.GetExtension(path) is ".mp4" or ".mov" or ".m4a") data.Add(Path.GetFileName(path));
        return data;
    }

    private InspectionReport Inspect(string path, ProbeMode probe, DecodeMode decode, int windows = 5, double seconds = 2)
    {
        using var inspection = new MediaInspection(path);
        return inspection.Analyze(new InspectionLimits(), BitstreamMode.Off, external: new ExternalToolsPlan
        {
            Probe = probe,
            Decode = decode,
            Prober = tools.Prober,
            Decoder = tools.Decoder,
            SampleWindows = windows,
            SampleWindowSeconds = seconds,
            ToolTimeout = TimeSpan.FromMinutes(2)
        });
    }

    private static FindingDto[] External(InspectionReport report) =>
        report.Findings.Where(f => f.RuleId.StartsWith("probe.", StringComparison.Ordinal) || f.RuleId.StartsWith("decode.", StringComparison.Ordinal)).ToArray();

    [RealFfmpegFact]
    public void The_real_tools_identify_themselves()
    {
        foreach (var availability in new[] { tools.Prober.Availability, tools.Decoder.Availability })
        {
            var identity = availability.Identity!;
            Assert.Equal(availability.Role, identity.Program);
            Assert.Equal(64, identity.Sha256.Length);
            Assert.StartsWith(identity.Program + " version " + identity.Version, identity.VersionLine);
            Assert.False(string.IsNullOrEmpty(identity.Configuration));
            Assert.Contains(identity.Libraries, l => l.StartsWith("libavcodec ", StringComparison.Ordinal));
        }
        Assert.Equal([true, true], new[] { "h264", "aac" }.Select(c => tools.Decoder.CanDecode(c)!.Value));
        Assert.False(tools.Decoder.CanDecode("no-such-codec"));
    }

    [RealFfmpegTheory]
    [MemberData(nameof(Fixtures))]
    public void Every_fixture_agrees_with_ffprobe_packet_for_packet_and_decodes_without_messages(string fixture)
    {
        var report = Inspect(TestFiles.Fixture(fixture), ProbeMode.Packets, DecodeMode.Full);

        Assert.Empty(External(report));
        Assert.Equal(("Complete", "Complete"), (report.Coverage.Single(c => c is { Stage: "probe", Scope: "streams" }).State, report.Coverage.Single(c => c is { Stage: "probe", Scope: "packets" }).State));
        var external = report.ExternalTools!;
        Assert.Equal(report.Tracks.Count, external.Streams.Count);
        foreach (var stream in external.Streams)
        {
            // Every stream is matched by track ID, and every packet sits where the native index puts the sample.
            var track = report.Tracks[stream.Track - 1];
            Assert.Equal(("track-id", track.Samples, track.Samples, 0L, 0L), (stream.Association, stream.Packets!.Count, stream.Packets.Compared, stream.Packets.Mismatched, stream.Packets.NotJudged));
            Assert.Equal("Complete", report.Coverage.Single(c => c.Scope == "packet-cross-check" && c.Track == stream.Track).State);
        }
        foreach (var entry in report.Coverage.Where(c => c is { Stage: "decode", Track: > 0 }))
        {
            if (entry.State == "Skipped") Assert.Contains(entry.Reason, new[] { "not-applicable", "no-samples" });
            else Assert.EndsWith("This is not proof that the data is undamaged.", entry.Detail);
        }
        Assert.All(external.Runs, r => Assert.Equal(("Exited", 0), (r.End, r.ExitCode)));
        Assert.All(external.Decodes, d => Assert.True(d.ReachedEnd));
    }

    [RealFfmpegFact]
    public void A_decoder_that_exits_with_code_zero_can_still_have_reported_damage()
    {
        using var files = new TestFiles();
        var damaged = TestFiles.FixtureBytes("avc_aac_bframes.mp4");
        // Flip bits inside the media data only; every box and every sample table stays as it was.
        for (var i = 3000; i < 9000; i += 37) damaged[i] ^= 0x5A;
        var report = Inspect(files.Write("damaged.mp4", damaged), ProbeMode.Packets, DecodeMode.Full);

        // The container still lines up with the tool packet for packet, and the decoder finished with exit code zero...
        Assert.DoesNotContain(report.Findings, f => f.RuleId is "probe.packet-layout-mismatch" or "probe.packet-count-mismatch");
        var external = report.ExternalTools!;
        Assert.All(external.Runs.Where(r => r.Purpose == "decode"), r => Assert.Equal(("Exited", 0), (r.End, r.ExitCode)));
        Assert.All(external.Decodes, d => Assert.True(d.ReachedEnd));
        Assert.All(report.Coverage.Where(c => c is { Stage: "decode", Track: > 0 }), c => Assert.Equal("Complete", c.State));
        // ...and yet it said that the data is damaged. Only its messages show that; the exit code never does.
        Assert.Contains(report.Findings, f => f is { RuleId: "decode.error-messages", Severity: Severity.Error });
        Assert.Contains(external.Decodes, d => d.Errors > 0);
        Assert.True(report.Summary.Errors > 0);
    }

    [RealFfmpegFact]
    public void A_sampled_decode_runs_the_requested_windows_and_reports_the_rest_as_not_decoded()
    {
        var report = Inspect(TestFiles.Fixture("avc_timecode.mov"), ProbeMode.Streams, DecodeMode.Sampled, windows: 2, seconds: 0.5);

        var decoded = report.Coverage.Where(c => c is { Stage: "decode", Track: > 0, State: not "Skipped" }).ToArray();
        Assert.NotEmpty(decoded);
        Assert.All(decoded, c => Assert.Equal(("Partial", "sampled", false), (c.State, c.Reason, c.Degrades)));
        Assert.All(decoded, c => Assert.Contains("Everything outside the windows was not decoded", c.Detail));
        Assert.Equal(decoded.Length * 2, report.ExternalTools!.Decodes.Count);
        Assert.All(report.ExternalTools.Decodes, d => Assert.Equal((0.5, true), (d.DurationSeconds, d.ReachedEnd)));
        Assert.Contains(report.ExternalTools.Runs, r => r.Arguments.Contains("-ss"));
        Assert.Equal(InspectionState.Completed, report.Summary.State);
    }

    [RealFfmpegFact]
    public void A_file_ffprobe_cannot_open_is_a_failed_probe_and_nothing_is_decoded()
    {
        var report = Inspect(TestFiles.Fixture("avc_aac_cmaf_segment.m4s"), ProbeMode.Packets, DecodeMode.Full);

        Assert.Equal(["probe.tool-failed"], External(report).Select(f => f.RuleId));
        Assert.Equal([("streams", "Partial", "tool-exit-nonzero"), ("packets", "Skipped", "streams-unavailable")],
            report.Coverage.Where(c => c.Stage == "probe").Select(c => (c.Scope, c.State, c.Reason)));
        Assert.Equal(("Skipped", "streams-unavailable"), (report.Coverage.Single(c => c.Stage == "decode").State, report.Coverage.Single(c => c.Stage == "decode").Reason));
        Assert.Empty(report.ExternalTools!.Decodes);
        Assert.Equal(InspectionState.Partial, report.Summary.State);
    }
}
