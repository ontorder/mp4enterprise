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

    private static async Task<Job> RunAsync(TestFiles files, string fixture, ExternalToolOptions external, string failOn = "error", InspectionLimits? limits = null)
    {
        var request = new InspectionRequest
        {
            JobId = "external-tools",
            InputPath = files.Write("input " + fixture, TestFiles.FixtureBytes(fixture)),
            ResultPath = files.PathFor("result.json"),
            FailOn = failOn,
            Limits = limits ?? new(),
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

    // ---- review round 2 ----

    [Fact]
    public async Task A_decode_whose_output_was_held_open_by_a_leftover_process_is_not_complete_coverage()
    {
        using var files = new TestFiles();
        using var tools = new FakeTools();
        tools.Write("streams.txt", OneAudioStream);
        tools.Script("ffprobe", "outfile streams.txt");
        // The tool says it finished and exits with code zero, but a process it started keeps its output open.
        tools.Script("ffmpeg", """
            child child.pid
            out frame=1
            out out_time_us=40000
            out progress=end
            exit 0
            """);
        var options = new ExternalToolOptions { Decode = DecodeMode.Full, ToolTimeoutSeconds = 1, StallSeconds = 1, Ffprobe = new() { Path = tools.Ffprobe }, Ffmpeg = new() { Path = tools.Ffmpeg } };
        var job = await RunAsync(files, "aac_only.m4a", options);

        Assert.Equal((2, InspectionState.Partial), (job.Exit, job.Report.Summary.State));
        var entry = Assert.Single(job.Coverage("decode"));
        Assert.Equal(("Partial", "tool-output-incomplete", true), (entry.State, entry.Reason, entry.Degrades));
        Assert.DoesNotContain("not proof", entry.Detail);
        var run = Assert.Single(job.External.Runs, r => r.Purpose == "decode");
        Assert.Equal(("OutputIncomplete", null), (run.End, run.ExitCode));
        Assert.Contains("still held its output", run.Detail);
        // It was not waited for beyond the second the run was allowed, plus the time to terminate what was left.
        Assert.InRange(run.ElapsedMilliseconds, 0, 4000);
    }

    [Theory]
    [InlineData("out not-ffprobe-output", "1 line of its output could not be read as part of a record")]
    [InlineData("out [PACKET]\nout stream_index=0\nout size=500\nout pos=100", "its output ended inside a record")]
    public async Task Packet_output_that_is_garbage_or_stops_inside_a_record_is_incomplete_coverage(string packets, string why)
    {
        using var files = new TestFiles();
        using var tools = new FakeTools();
        tools.Write("streams.txt", OneAudioStream);
        tools.Script("ffprobe", "outfile streams.txt", packets: packets);
        var job = await RunAsync(files, "aac_only.m4a", new() { Probe = ProbeMode.Packets, Ffprobe = new() { Path = tools.Ffprobe } });

        Assert.Equal((2, InspectionState.Partial), (job.Exit, job.Report.Summary.State));
        var entry = Assert.Single(job.Coverage("probe"), c => c.Scope == "packets");
        Assert.Equal(("Partial", "tool-output-malformed", true), (entry.State, entry.Reason, entry.Degrades));
        Assert.Contains(why, entry.Detail);
        var check = Assert.Single(job.Coverage("probe"), c => c.Scope == "packet-cross-check");
        Assert.Equal(("Skipped", "probe-incomplete"), (check.State, check.Reason));
        // The run itself is recorded as it was: it exited with code zero. No packet count is reported as a difference.
        Assert.Equal(("Exited", 0), (job.External.Runs[1].End, job.External.Runs[1].ExitCode));
        Assert.DoesNotContain(job.Report.Findings, f => f.RuleId.StartsWith("probe.packet", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_tool_that_is_slow_to_identify_itself_is_stopped_at_the_configured_limit_and_makes_the_job_partial()
    {
        using var files = new TestFiles();
        using var tools = new FakeTools();
        tools.Write("streams.txt", OneAudioStream);
        // Two seconds to answer "-version", with one second allowed for any tool run and time to spare in the job.
        tools.Script("ffprobe", "pid ran.pid\noutfile streams.txt", version: "sleep 2000\n" + FakeTools.Version("ffprobe"));
        var options = new ExternalToolOptions { Probe = ProbeMode.Streams, ToolTimeoutSeconds = 1, StallSeconds = 1, Ffprobe = new() { Path = tools.Ffprobe } };
        var job = await RunAsync(files, "aac_only.m4a", options, limits: new InspectionLimits { TimeoutSeconds = 60 });

        Assert.Equal((2, InspectionState.Partial), (job.Exit, job.Report.Summary.State));
        var tool = Assert.Single(job.External.Tools);
        Assert.Equal(("ffprobe", false, "tool-timeout", null), (tool.Role, tool.Available, tool.Reason, tool.Sha256));
        Assert.Contains("within the 1 s allowed for identifying the tool", tool.Detail);
        var entry = Assert.Single(job.Coverage("probe"));
        Assert.Equal(("Skipped", "tool-timeout", true), (entry.State, entry.Reason, entry.Degrades));

        // With one second for the whole job as well, it is the job's limit that cuts the identification short.
        using var hurriedFiles = new TestFiles();
        var hurried = await RunAsync(hurriedFiles, "aac_only.m4a", options, limits: new InspectionLimits { TimeoutSeconds = 1 });
        Assert.Equal((2, false, "tool-timeout"), (hurried.Exit, hurried.External.Tools[0].Available, hurried.External.Tools[0].Reason));
        Assert.Equal(("Skipped", "time-budget", true), (hurried.Coverage("probe")[0].State, hurried.Coverage("probe")[0].Reason, hurried.Coverage("probe")[0].Degrades));
        Assert.Empty(hurried.External.Runs);
        // The tool was never run on the file.
        Assert.Empty(job.External.Runs);
        Assert.False(File.Exists(tools.PathFor("ran.pid")));
        Assert.Equal("warning", Assert.Single(job.Events, e => e.Code == "tool-unavailable").Level);
        Assert.DoesNotContain(job.Events, e => e.Code == "tool-identified");

        // The same tool answering at once, under the same limits.
        using var promptFiles = new TestFiles();
        tools.Script("ffprobe", "outfile streams.txt");
        var prompt = await RunAsync(promptFiles, "aac_only.m4a", options, limits: new InspectionLimits { TimeoutSeconds = 1 });
        Assert.Equal((0, true), (prompt.Exit, Assert.Single(prompt.External.Tools).Available));
        Assert.Equal(("Complete", "complete"), (prompt.Coverage("probe")[0].State, prompt.Coverage("probe")[0].Reason));
    }

    [Fact]
    public async Task Identifying_a_tool_and_running_it_share_the_job_time_limit()
    {
        using var files = new TestFiles();
        using var tools = new FakeTools();
        // The tool takes a moment to answer "-version" and then never finishes listing the streams.
        tools.Script("ffprobe", "hang", version: "sleep 200\n" + FakeTools.Version("ffprobe"));
        var options = new ExternalToolOptions { Probe = ProbeMode.Streams, ToolTimeoutSeconds = 1, Ffprobe = new() { Path = tools.Ffprobe } };

        // One second for the job and one second per tool run: the listing gets what identification left of the job's second.
        var job = await RunAsync(files, "aac_only.m4a", options, limits: new InspectionLimits { TimeoutSeconds = 1 });
        Assert.Equal((2, InspectionState.Partial), (job.Exit, job.Report.Summary.State));
        Assert.True(Assert.Single(job.External.Tools).Available);
        var run = Assert.Single(job.External.Runs);
        Assert.Equal(("probe-streams", "TimedOut", null), (run.Purpose, run.End, run.ExitCode));
        // It was stopped before a full second of its own had passed...
        Assert.InRange(run.ElapsedMilliseconds, 1, 990);
        // ...and what stopped it is reported as the job's time limit, not the tool's.
        var entry = Assert.Single(job.Coverage("probe"));
        Assert.Equal(("Partial", "time-budget", true), (entry.State, entry.Reason, entry.Degrades));
        Assert.Contains("all the time the analysis had left", entry.Detail);

        // The same tool in a job with time to spare is stopped at the tool limit and reported against it.
        using var spareFiles = new TestFiles();
        var spare = await RunAsync(spareFiles, "aac_only.m4a", options, limits: new InspectionLimits { TimeoutSeconds = 60 });
        var whole = Assert.Single(spare.External.Runs);
        Assert.Equal("TimedOut", whole.End);
        Assert.InRange(whole.ElapsedMilliseconds, 1000, 15000);
        Assert.Equal(("Partial", "tool-timeout", true), (spare.Coverage("probe")[0].State, spare.Coverage("probe")[0].Reason, spare.Coverage("probe")[0].Degrades));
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
    private readonly FfmpegTools? tools = RealFfmpeg.Bin is null ? null : FfmpegTools.Open(new FfmpegToolPath(RealFfmpeg.Ffprobe), new FfmpegToolPath(RealFfmpeg.Ffmpeg)).Identified();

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
        foreach (var availability in new[] { tools.Prober.Availability(), tools.Decoder.Availability() })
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

    /// <summary>
    /// Encodes 2.4 s of a test pattern into a fragmented MP4 and moves the decode time of every fragment (tfdt) by
    /// <paramref name="offsetSeconds"/>: the file a recorder writes when it joins a stream that is already running.
    /// </summary>
    private static string Fragmented(TestFiles files, string name, int offsetSeconds)
    {
        var path = files.PathFor(name);
        var start = new System.Diagnostics.ProcessStartInfo(RealFfmpeg.Ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var argument in new[]
        {
            "-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=64x64:rate=25", "-t", "2.4", "-c:v", "mpeg4",
            "-movflags", "frag_keyframe+empty_moov+default_base_moof+skip_trailer", "-f", "mp4", path
        })
            start.ArgumentList.Add(argument);
        using (var process = System.Diagnostics.Process.Start(start)!)
        {
            var errors = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(60_000), "ffmpeg did not finish writing the test file.");
            Assert.True(process.ExitCode == 0, errors);
        }

        var data = File.ReadAllBytes(path);
        uint timescale = 0;
        var fragments = 0;
        void Walk(int from, int to)
        {
            for (var at = from; at + 8 <= to;)
            {
                var size = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
                var type = Encoding.ASCII.GetString(data, at + 4, 4);
                if (size < 8 || at + size > to) break;
                if (type is "moov" or "trak" or "mdia" or "moof" or "traf") Walk(at + 8, at + size);
                else if (type == "mdhd") timescale = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at + (data[at + 8] == 1 ? 28 : 20)));
                else if (type == "tfdt")
                {
                    Assert.Equal(1, data[at + 8]);
                    var time = data.AsSpan(at + 12, 8);
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(time,
                        System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(time) + (ulong)offsetSeconds * timescale);
                    fragments++;
                }
                at += size;
            }
        }
        Walk(0, data.Length);
        Assert.True(timescale > 0 && fragments > 1, "The generated file is not the fragmented file this test needs.");
        File.WriteAllBytes(path, data);
        return path;
    }

    [RealFfmpegTheory]
    [InlineData(100)]
    [InlineData(0)]
    public void Sample_windows_of_a_fragmented_file_are_decoded_wherever_its_timestamps_start(int offsetSeconds)
    {
        using var files = new TestFiles();
        var report = Inspect(Fragmented(files, $"offset{offsetSeconds}.mp4", offsetSeconds), ProbeMode.Streams, DecodeMode.Sampled, windows: 5, seconds: 0.2);

        var stream = Assert.Single(report.ExternalTools!.Streams);
        var unit = 1.0 / double.Parse(stream.TimeBase!.Split('/')[1], System.Globalization.CultureInfo.InvariantCulture);
        var (first, last) = (stream.StartPts!.Value * unit, stream.DurationTs!.Value * unit);
        Assert.InRange(first, offsetSeconds, offsetSeconds + 0.1);
        Assert.InRange(last, offsetSeconds + 2.3, offsetSeconds + 2.5);

        // Every window lies inside the stream and every one of them decoded frames.
        var decodes = report.ExternalTools.Decodes;
        Assert.Equal(5, decodes.Count);
        Assert.All(decodes, d =>
        {
            Assert.InRange(d.StartSeconds!.Value, first, last - 0.2 + 0.001);
            Assert.True(d.ReachedEnd);
            Assert.True(d.Frames > 0, $"The window at {d.StartSeconds} s decoded no frame.");
        });
        Assert.All(report.ExternalTools.Runs.Where(r => r.Purpose == "decode"), r => Assert.Contains("-seek_timestamp", r.Arguments));
        var entry = Assert.Single(report.Coverage, c => c is { Stage: "decode", Track: 1 });
        Assert.Equal(("Partial", "sampled", false), (entry.State, entry.Reason, entry.Degrades));
        Assert.Contains("5 window(s) of 0.2 s, each with decoded output", entry.Detail);
        // And nothing the tool printed for an empty range turned into a finding.
        Assert.Empty(External(report));
        Assert.Equal(InspectionState.Completed, report.Summary.State);
    }

    [RealFfmpegFact]
    public void A_window_outside_the_stream_decodes_nothing_and_the_real_tool_says_so_without_a_decoder_warning()
    {
        using var files = new TestFiles();
        var path = Fragmented(files, "offset100.mp4", 100);
        var request = new DecodeRequest(path, 0, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(30)) { DurationSeconds = 0.5 };

        // Timestamp 250 s is after everything in the file (100 s to 102.4 s): the tool finds nothing there and ends normally...
        var beyond = tools.Decoder.Decode(request with { StartSeconds = 250 }, default);
        Assert.Equal((true, true, false), (beyond.Run.ExitedZero, beyond.ReachedEnd, beyond.ProducedOutput));
        Assert.Equal((0L, 0L), (beyond.Errors, beyond.Warnings));
        Assert.True(beyond.OutputSideLines > 0);

        // ...while a timestamp inside the stream decodes.
        var inside = tools.Decoder.Decode(request with { StartSeconds = 101 }, default);
        Assert.Equal((true, true), (inside.ReachedEnd, inside.ProducedOutput));
        Assert.True(inside.Frames >= 10);
    }
}
