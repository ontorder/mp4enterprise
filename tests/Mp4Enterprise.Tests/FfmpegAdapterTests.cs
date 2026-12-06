using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Mp4Enterprise.Adapters.FFmpeg;
using Mp4Enterprise.Engine.Features.ExternalTools;

namespace Mp4Enterprise.Tests;

/// <summary>
/// A directory with scripted stand-ins for ffprobe.exe and ffmpeg.exe (see tests/FakeMediaTool). By default both answer
/// "-version" like an FFmpeg 9.9 build and do nothing else.
/// </summary>
internal sealed class FakeTools : IDisposable
{
    public const string Codecs = """
        out Codecs:
        out  D..... = Decoding supported
        out  .E.... = Encoding supported
        out  -------
        out  DEV.LS h264                 H.264 / AVC / MPEG-4 AVC / MPEG-4 part 10
        out  D.A.L. aac                  AAC (Advanced Audio Coding)
        out  .EV.L. onlyenc              A codec this build can only encode
        """;

    public FakeTools()
    {
        DirectoryPath = Path.Combine(Path.GetTempPath(), "Mp4EnterpriseTests", "tools-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
        var built = Path.Combine(AppContext.BaseDirectory, "faketool");
        foreach (var name in new[] { "FakeMediaTool.dll", "FakeMediaTool.runtimeconfig.json", "FakeMediaTool.deps.json" })
            File.Copy(Path.Combine(built, name), PathFor(name));
        Ffprobe = PathFor("ffprobe.exe");
        Ffmpeg = PathFor("ffmpeg.exe");
        File.Copy(Path.Combine(built, "FakeMediaTool.exe"), Ffprobe);
        File.Copy(Path.Combine(built, "FakeMediaTool.exe"), Ffmpeg);
        Script("ffprobe");
        Script("ffmpeg");
    }

    public string DirectoryPath { get; }
    public string Ffprobe { get; }
    public string Ffmpeg { get; }
    public string PathFor(string name) => Path.Combine(DirectoryPath, name);

    public static string Version(string program) => $"""
        out {program} version 9.9-fake Copyright (c) 2000-2026 the fake developers
        out built with gcc 15.2.0 (Rev8, Built by MSYS2 project)
        out configuration: --enable-gpl --enable-fake
        out libavutil      60.  8.100 / 60.  8.100
        out libavcodec     62. 11.100 / 62. 11.100
        """;

    /// <summary>Writes what the tool does: one command per line, for the main run, for "-version" and for "-codecs".</summary>
    public void Script(string role, string run = "", string? version = null, string? codecs = null, string? packets = null)
    {
        var text = new StringBuilder();
        text.AppendLine("[version]").AppendLine(Outdent(version ?? Version(role)));
        text.AppendLine("[codecs]").AppendLine(Outdent(codecs ?? Codecs));
        if (packets is not null) text.AppendLine("[packets]").AppendLine(Outdent(packets));
        text.AppendLine("[run]").AppendLine(Outdent(run));
        File.WriteAllText(PathFor(role + ".script"), text.ToString());
    }

    public string Write(string name, string text)
    {
        File.WriteAllText(PathFor(name), text.ReplaceLineEndings("\n"));
        return PathFor(name);
    }

    public int Pid(string name) => int.Parse(File.ReadAllText(PathFor(name)));

    public static string Sha256Of(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static string Outdent(string text) => string.Join("\n", text.ReplaceLineEndings("\n").Split('\n').Select(l => l.StartsWith("        ", StringComparison.Ordinal) ? l[8..] : l));

    public void Dispose()
    {
        // A terminated process can keep its image file busy for a moment.
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(DirectoryPath, true); return; }
            catch (Exception exception) when (attempt < 40 && exception is IOException or UnauthorizedAccessException) { Thread.Sleep(50); }
        }
    }
}

/// <summary>How the tests ask a backend which build it is: the way an analysis with time to spare does.</summary>
internal static class ToolIdentifying
{
    public static readonly TimeSpan Unhurried = TimeSpan.FromSeconds(30);

    public static ToolAvailability Availability(this IExternalTool tool) => tool.Identify(Unhurried, Unhurried, default);

    /// <summary>Identifies both tools, as the engine does before it runs either.</summary>
    public static FfmpegTools Identified(this FfmpegTools tools)
    {
        tools.Prober?.Availability();
        tools.Decoder?.Availability();
        return tools;
    }
}

/// <summary>Keeps everything a run delivers. Every stdout line counts as progress unless told otherwise.</summary>
internal sealed class KeptOutput(bool stdoutIsProgress = true) : IToolOutput, IProbeObserver
{
    public List<string> Stdout { get; } = [];
    public List<string> Stderr { get; } = [];
    public List<ProbeStream> Streams { get; } = [];
    public List<ProbePacket> Packets { get; } = [];
    public List<ProbeFormat> Formats { get; } = [];
    public bool StopRequested => false;

    bool IToolOutput.Stdout(ReadOnlySpan<byte> line)
    {
        lock (Stdout) Stdout.Add(Encoding.UTF8.GetString(line));
        return stdoutIsProgress;
    }

    void IToolOutput.Stderr(string line)
    {
        lock (Stderr) Stderr.Add(line);
    }

    public void Stream(ProbeStream stream) => Streams.Add(stream);
    public void Format(ProbeFormat format) => Formats.Add(format);
    public void Packet(in ProbePacket packet) => Packets.Add(packet);
}

/// <summary>
/// S09: the process boundary. A scripted executable stands in for the FFmpeg tools so that the cases no real tool can be
/// asked to produce (hanging, stalling, flooding, crashing, being another program) are exercised on every run.
/// </summary>
public sealed class ToolProcessTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

    private static ToolLaunch Launch(FakeTools tools, string run, params string[] arguments)
    {
        tools.Script("ffmpeg", run);
        return new ToolLaunch { Executable = tools.Ffmpeg, Arguments = arguments, Timeout = Generous, StallTimeout = Generous };
    }

    private static bool Gone(int pid)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited) return true;
            }
            catch (ArgumentException) { return true; }
            Thread.Sleep(25);
        }
        return false;
    }

    [Fact]
    public void A_run_delivers_both_streams_line_by_line_and_records_how_it_ended()
    {
        using var tools = new FakeTools();
        var output = new KeptOutput();
        var run = ToolProcess.Run(Launch(tools, """
            out first
            err [h264 @ 0x1] [error] one
            out second
            err two
            exit 0
            """, "-a", "b c"), output, default);

        Assert.Equal((ToolEnd.Exited, 0, true, false), (run.End, run.ExitCode, run.ExitedZero, run.Crashed));
        Assert.Equal(["first", "second"], output.Stdout);
        Assert.Equal(["[h264 @ 0x1] [error] one", "two"], output.Stderr);
        Assert.Equal(("ffmpeg.exe", 2L, 13L), (run.Program, run.StderrLines, run.StdoutBytes));
        Assert.Equal(output.Stderr, run.StderrKept);
        Assert.Equal(["-a", "b c"], run.Arguments);
        Assert.Null(run.Detail);
    }

    [Fact]
    public void Arguments_reach_the_tool_verbatim_without_a_shell_and_stdin_is_closed()
    {
        using var tools = new FakeTools();
        string[] arguments = ["-i", "file:C:\\a dir\\in \"quoted\" & %PATH% ^ 'x' ;.mp4", "-map", "0:1", "", "trailing\\"];
        var previous = Environment.GetEnvironmentVariable("FFREPORT");
        Environment.SetEnvironmentVariable("FFREPORT", "file=report.log:level=32");
        try
        {
            var output = new KeptOutput();
            var launch = Launch(tools, """
                args args.txt
                stdin
                cwd
                env FFREPORT
                env AV_LOG_FORCE_NOCOLOR
                """, arguments) with { Environment = ToolIdentification.Environment };
            var run = ToolProcess.Run(launch, output, default);

            Assert.True(run.ExitedZero);
            Assert.Equal(arguments, File.ReadAllLines(tools.PathFor("args.txt")));
            // Reading stdin returned at once: the tool can never wait for input.
            Assert.Equal(["stdin-bytes=0", "cwd=" + tools.DirectoryPath, "env FFREPORT=(unset)", "env AV_LOG_FORCE_NOCOLOR=1"], output.Stdout);
            Assert.False(File.Exists(tools.PathFor("report.log")));
        }
        finally { Environment.SetEnvironmentVariable("FFREPORT", previous); }
    }

    [Fact]
    public void A_tool_that_hangs_is_terminated_at_its_time_limit()
    {
        using var tools = new FakeTools();
        var launch = Launch(tools, """
            pid main.pid
            hang
            """) with { Timeout = TimeSpan.FromSeconds(2) };
        var run = ToolProcess.Run(launch, new KeptOutput(), default);

        Assert.Equal((ToolEnd.TimedOut, null, false), (run.End, run.ExitCode, run.ExitedZero));
        Assert.InRange(run.Elapsed, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(15));
        Assert.True(Gone(tools.Pid("main.pid")));
    }

    [Fact]
    public void A_tool_that_stops_making_progress_is_terminated_with_the_processes_it_started()
    {
        using var tools = new FakeTools();
        var output = new KeptOutput();
        var launch = Launch(tools, """
            pid main.pid
            child child.pid
            out started
            hang
            """) with { StallTimeout = TimeSpan.FromSeconds(2) };
        var run = ToolProcess.Run(launch, output, default);

        Assert.Equal(ToolEnd.Stalled, run.End);
        Assert.Equal(["started"], output.Stdout);
        Assert.InRange(run.Elapsed, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(15));
        Assert.True(Gone(tools.Pid("main.pid")));
        Assert.True(Gone(tools.Pid("child.pid")));
    }

    [Fact]
    public void Output_that_is_not_progress_does_not_keep_a_tool_alive()
    {
        using var tools = new FakeTools();
        // The tool writes a line every 100 ms, but the consumer does not count any of them as progress.
        var launch = Launch(tools, "heartbeat 100") with { StallTimeout = TimeSpan.FromSeconds(2) };
        var output = new KeptOutput(stdoutIsProgress: false);
        var run = ToolProcess.Run(launch, output, default);

        Assert.Equal(ToolEnd.Stalled, run.End);
        Assert.True(output.Stdout.Count >= 3);
    }

    [Fact]
    public void Cancellation_terminates_a_running_tool_promptly()
    {
        using var tools = new FakeTools();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var run = ToolProcess.Run(Launch(tools, """
            pid main.pid
            hang
            """), new KeptOutput(), cancel.Token);

        Assert.Equal(ToolEnd.Cancelled, run.End);
        Assert.InRange(run.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(15));
        Assert.True(Gone(tools.Pid("main.pid")));
    }

    [Fact]
    public void A_token_that_is_already_cancelled_ends_the_run_as_cancelled()
    {
        using var tools = new FakeTools();
        var run = ToolProcess.Run(Launch(tools, "hang"), new KeptOutput(), new CancellationToken(true));
        Assert.Equal(ToolEnd.Cancelled, run.End);
    }

    [Theory]
    [InlineData("flood-err 20000 [h264 @ 0x1] [error] the same complaint")]
    [InlineData("flood-out 20000 not a record")]
    public void A_tool_that_floods_a_pipe_is_stopped_and_only_the_first_lines_are_kept(string flood)
    {
        using var tools = new FakeTools();
        var output = new KeptOutput();
        var launch = Launch(tools, $"""
            pid main.pid
            {flood}
            hang
            """) with { MaxStderrBytes = 64 * 1024, MaxStdoutBytes = 64 * 1024, KeepStderrLines = 5 };
        var run = ToolProcess.Run(launch, output, default);

        Assert.Equal(ToolEnd.OutputLimit, run.End);
        Assert.True(Math.Max(run.StderrBytes, run.StdoutBytes) > 64 * 1024);
        Assert.True(run.StderrKept.Count <= 5);
        Assert.InRange(run.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(15));
        Assert.True(Gone(tools.Pid("main.pid")));
    }

    [Fact]
    public void An_overlong_line_is_cut_and_the_next_line_is_intact()
    {
        using var tools = new FakeTools();
        var output = new KeptOutput();
        var launch = Launch(tools, """
            long-err 100000
            err after
            """) with { MaxLineBytes = 64 };
        var run = ToolProcess.Run(launch, output, default);

        Assert.True(run.ExitedZero);
        Assert.Equal([new string('x', 64) + " [line cut]", "after"], output.Stderr);
        Assert.Equal(100_007, run.StderrBytes);
    }

    [Fact]
    public void Control_characters_in_tool_output_do_not_reach_a_report()
    {
        using var tools = new FakeTools();
        var output = new KeptOutput();
        tools.Write("raw.txt", "red \u001b[31malert\u001b[0m\ttab\u202Eright-to-left\n");
        var run = ToolProcess.Run(Launch(tools, "errfile raw.txt"), output, default);

        var line = Assert.Single(run.StderrKept);
        Assert.Equal("red  [31malert [0m tab right-to-left", line);
        Assert.DoesNotContain(line, char.IsControl);
        Assert.Equal("a b", ToolProcess.Clean("a\nb"));
        Assert.Equal("12345...", ToolProcess.Clean("1234567890", 5));
    }

    [Theory]
    [InlineData("exit 3", 3, false)]
    [InlineData("exit 0xC0000005", unchecked((int)0xC0000005), true)]
    [InlineData("exit 0xC00000FD", unchecked((int)0xC00000FD), true)]
    public void A_failing_exit_code_is_recorded_and_an_exception_status_is_a_crash(string exit, int code, bool crashed)
    {
        using var tools = new FakeTools();
        var run = ToolProcess.Run(Launch(tools, $"""
            err something went wrong
            {exit}
            """), new KeptOutput(), default);

        Assert.Equal((ToolEnd.Exited, code, false, crashed), (run.End, run.ExitCode, run.ExitedZero, run.Crashed));
        Assert.Equal(["something went wrong"], run.StderrKept);
    }

    [Fact]
    public void An_executable_that_cannot_be_started_is_a_recorded_failure_not_an_exception()
    {
        using var tools = new FakeTools();
        var missing = ToolProcess.Run(new ToolLaunch { Executable = tools.PathFor("absent.exe"), Arguments = ["-version"] }, new KeptOutput(), default);
        Assert.Equal((ToolEnd.StartFailed, null), (missing.End, missing.ExitCode));
        Assert.False(string.IsNullOrEmpty(missing.Detail));

        var notAProgram = tools.Write("notes.exe", "this is a text file");
        var run = ToolProcess.Run(new ToolLaunch { Executable = notAProgram, Arguments = [] }, new KeptOutput(), default);
        Assert.Equal(ToolEnd.StartFailed, run.End);
    }

    // ---- review round 2 ----

    [Fact]
    public void A_tool_that_exits_while_a_process_it_started_holds_its_output_did_not_end_cleanly()
    {
        using var tools = new FakeTools();
        var output = new KeptOutput();
        // The child inherits the pipes and outlives the tool: the tool's output cannot be read to its end.
        var held = ToolProcess.Run(Launch(tools, """
            child child.pid
            out frame=1
            out progress=end
            exit 0
            """) with { Timeout = TimeSpan.FromSeconds(1) }, output, default);

        // Exit code zero or not, a run whose output was not drained is not a run that ended by itself.
        Assert.Equal((ToolEnd.OutputIncomplete, null, false, false), (held.End, held.ExitCode, held.ExitedZero, held.Crashed));
        Assert.Contains("still held its output", held.Detail);
        // It is not waited for beyond what the run had left (and never for long), and what was left behind is terminated.
        Assert.InRange(held.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(4));
        Assert.True(Gone(tools.Pid("child.pid")));

        // The same output from a tool that leaves nothing behind.
        var clean = ToolProcess.Run(Launch(tools, """
            out frame=1
            out progress=end
            exit 0
            """) with { Timeout = TimeSpan.FromSeconds(10) }, new KeptOutput(), default);
        Assert.Equal((ToolEnd.Exited, 0, true), (clean.End, clean.ExitCode, clean.ExitedZero));
        Assert.Null(clean.Detail);
    }

    [Theory]
    [InlineData("flood-err 30 a-line", true)]
    [InlineData("flood-out 30 a-line", false)]
    public void A_tool_that_writes_more_than_its_limit_and_exits_at_once_is_still_over_the_limit(string flood, bool onStderr)
    {
        using var tools = new FakeTools();
        // The process is gone before anything looks at the counts; the limit is checked again once the pipes are drained.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var launch = Launch(tools, flood + "\nexit 0") with { MaxStderrBytes = onStderr ? 10 : 1 << 20, MaxStdoutBytes = onStderr ? 1 << 20 : 10 };
            var run = ToolProcess.Run(launch, new KeptOutput(), default);
            Assert.Equal((ToolEnd.OutputLimit, null, false), (run.End, run.ExitCode, run.ExitedZero));
            Assert.True((onStderr ? run.StderrBytes : run.StdoutBytes) > 10);
        }

        // The same output within the limits is an ordinary run.
        var within = ToolProcess.Run(Launch(tools, flood + "\nexit 0"), new KeptOutput(), default);
        Assert.Equal((ToolEnd.Exited, 0, true), (within.End, within.ExitCode, within.ExitedZero));
    }

    [Fact]
    public void Lines_a_caller_does_not_want_kept_are_still_delivered_and_counted()
    {
        using var tools = new FakeTools();
        var output = new KeptOutput();
        var launch = Launch(tools, """
            err [info] banner
            err [h264 @ 0x1] [error] one
            err [info] more banner
            err two
            """) with { KeepStderr = line => !line.Contains("[info]", StringComparison.Ordinal) };
        var run = ToolProcess.Run(launch, output, default);

        Assert.Equal(4, output.Stderr.Count);
        Assert.Equal((4L, true), (run.StderrLines, run.ExitedZero));
        Assert.Equal(["[h264 @ 0x1] [error] one", "two"], run.StderrKept);
    }
}

/// <summary>S09: which build a configured executable is, established before it is trusted with a file.</summary>
public sealed class ToolIdentificationTests
{
    [Fact]
    public void A_tool_is_identified_by_its_bytes_its_banner_and_its_build()
    {
        using var tools = new FakeTools();
        using var opened = FfmpegTools.Open(new FfmpegToolPath(tools.Ffprobe), new FfmpegToolPath(tools.Ffmpeg));

        var probe = opened.Prober!.Availability();
        Assert.True(probe.Available);
        var identity = probe.Identity!;
        Assert.Equal(("ffprobe", tools.Ffprobe, new FileInfo(tools.Ffprobe).Length, FakeTools.Sha256Of(tools.Ffprobe)),
            (identity.Program, identity.Path, identity.Length, identity.Sha256));
        Assert.Equal(("9.9-fake", "ffprobe version 9.9-fake Copyright (c) 2000-2026 the fake developers", "--enable-gpl --enable-fake"),
            (identity.Version, identity.VersionLine, identity.Configuration));
        Assert.Equal(["libavutil 60.8.100", "libavcodec 62.11.100"], identity.Libraries);
        Assert.Empty(identity.Capabilities);

        var decoder = opened.Decoder!;
        Assert.Equal("ffmpeg", decoder.Availability().Identity!.Program);
        Assert.Equal(["decodable-codecs:2"], decoder.Availability().Identity!.Capabilities);
        Assert.Equal([true, true, false, false], new[] { "h264", "aac", "onlyenc", "never-heard-of" }.Select(c => decoder.CanDecode(c)!.Value));
    }

    [Fact]
    public void A_build_that_does_not_list_its_codecs_leaves_decodability_unknown()
    {
        using var tools = new FakeTools();
        tools.Script("ffmpeg", codecs: "exit 1");
        using var opened = FfmpegTools.Open(null, new FfmpegToolPath(tools.Ffmpeg));

        Assert.Null(opened.Prober);
        Assert.True(opened.Decoder!.Availability().Available);
        Assert.Equal(["codec-list-unavailable"], opened.Decoder!.Availability().Identity!.Capabilities);
        // Unknown is not "cannot": the engine then attempts the decode instead of assuming it away.
        Assert.Null(opened.Decoder!.CanDecode("h264"));
    }

    [Fact]
    public void A_pinned_hash_must_match_the_bytes_of_the_executable()
    {
        using var tools = new FakeTools();
        var actual = FakeTools.Sha256Of(tools.Ffprobe);
        using (var pinned = FfmpegTools.Open(new FfmpegToolPath(tools.Ffprobe, actual.ToUpperInvariant()), null))
            Assert.True(pinned.Prober!.Availability().Available);

        var other = new string('0', 64);
        using var mismatch = FfmpegTools.Open(new FfmpegToolPath(tools.Ffprobe, other), null);
        var availability = mismatch.Prober!.Availability();
        Assert.Equal((false, "tool-identity-mismatch", null), (availability.Available, availability.Reason, availability.Identity));
        Assert.Contains(actual, availability.Detail);
        Assert.Contains(other, availability.Detail);
        // The mismatching file was not run to ask for its version.
        Assert.Throws<InvalidOperationException>(() => mismatch.Prober!.Probe(new ProbeRequest(@"C:\x.mp4", false, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), 0), new KeptOutput(), default));
    }

    public static TheoryData<string, string, string> NotTheTool() => new()
    {
        // ffmpeg where ffprobe was configured: both are FFmpeg tools, but the role is checked.
        { FakeTools.Version("ffmpeg"), "tool-unrecognized", "does not identify it as ffprobe" },
        { "out Usage: something else entirely", "tool-unrecognized", "something else entirely" },
        { "", "tool-unrecognized", "does not identify it as ffprobe" },
        { "err unrecognized option\nexit 1", "tool-version-failed", "exited with code 1" },
        { "exit 0xC0000005", "tool-version-failed", "exited with code" }
    };

    [Theory]
    [MemberData(nameof(NotTheTool))]
    public void An_executable_that_is_not_the_expected_program_is_unavailable_with_a_reason(string version, string reason, string detail)
    {
        using var tools = new FakeTools();
        tools.Script("ffprobe", version: version);
        using var opened = FfmpegTools.Open(new FfmpegToolPath(tools.Ffprobe), null);

        var availability = opened.Prober!.Availability();
        Assert.Equal((false, reason, null), (availability.Available, availability.Reason, availability.Identity));
        Assert.Contains(detail, availability.Detail);
    }

    [Fact]
    public void A_path_that_is_missing_relative_or_not_a_program_is_unavailable_with_a_reason()
    {
        using var tools = new FakeTools();
        string Reason(string path)
        {
            using var opened = FfmpegTools.Open(new FfmpegToolPath(path), null);
            return opened.Prober!.Availability().Reason!;
        }

        Assert.Equal("tool-not-found", Reason(tools.PathFor("absent.exe")));
        Assert.Equal("tool-not-found", Reason(tools.PathFor(@"no-such-directory\ffprobe.exe")));
        // Nothing is looked up on PATH or relative to the current directory.
        Assert.Equal("tool-path-invalid", Reason("ffprobe.exe"));
        Assert.Equal("tool-path-invalid", Reason(@"tools\ffprobe.exe"));
        Assert.Equal("tool-path-invalid", Reason(""));
        Assert.Equal("tool-unreadable", Reason(tools.DirectoryPath));
        Assert.Equal("tool-version-failed", Reason(tools.Write("ffprobe-notes.exe", "this is a text file")));
    }

    [Fact]
    public void The_identified_executable_cannot_be_replaced_while_it_is_in_use()
    {
        using var tools = new FakeTools();
        var opened = FfmpegTools.Open(new FfmpegToolPath(tools.Ffprobe), new FfmpegToolPath(tools.Ffmpeg));
        try
        {
            // Configuring a tool reads and holds nothing; from its identification on, the file identified is the file run.
            using (File.Open(tools.Ffprobe, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            opened.Identified();
            foreach (var path in new[] { tools.Ffprobe, tools.Ffmpeg })
            {
                Assert.ThrowsAny<IOException>(() => File.WriteAllBytes(path, [1, 2, 3]));
                Assert.ThrowsAny<IOException>(() => File.Delete(path));
                Assert.ThrowsAny<IOException>(() => File.Move(path, path + ".moved"));
            }
            // It still runs while it is held.
            tools.Script("ffprobe", "exit 0");
            var outcome = opened.Prober!.Probe(new ProbeRequest(@"C:\x.mp4", false, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20), 0), new KeptOutput(), default);
            Assert.True(outcome.Run.ExitedZero);
        }
        finally { opened.Dispose(); }
        // Once released, the file is an ordinary file again.
        using (File.Open(tools.Ffmpeg, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    [Fact]
    public void Cancelling_during_identification_leaves_the_tool_unavailable()
    {
        using var tools = new FakeTools();
        using var opened = FfmpegTools.Open(new FfmpegToolPath(tools.Ffprobe), null);
        Assert.Equal("cancelled", opened.Prober!.Identify(ToolIdentifying.Unhurried, ToolIdentifying.Unhurried, new CancellationToken(true)).Reason);
    }

    // ---- review round 2: identification is bounded by the time the caller gives it ----

    [Fact]
    public void Configuring_a_tool_reads_and_runs_nothing()
    {
        using var tools = new FakeTools();
        tools.Script("ffprobe", version: "pid ran.pid\n" + FakeTools.Version("ffprobe"));
        using var opened = FfmpegTools.Open(new FfmpegToolPath(tools.Ffprobe), new FfmpegToolPath(tools.PathFor("absent.exe")));

        Assert.Equal(("ffprobe", tools.Ffprobe, "ffmpeg"), (opened.Prober!.Role, opened.Prober.Path, opened.Decoder!.Role));
        Assert.False(File.Exists(tools.PathFor("ran.pid")));
        // Nothing may be asked of a tool that was not identified.
        Assert.Throws<InvalidOperationException>(() => opened.Prober.Probe(new ProbeRequest(@"C:\x.mp4", false, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), 0), new KeptOutput(), default));
        Assert.Throws<InvalidOperationException>(() => opened.Decoder.CanDecode("h264"));
        Assert.False(File.Exists(tools.PathFor("ran.pid")));

        Assert.True(opened.Prober.Availability().Available);
        Assert.True(File.Exists(tools.PathFor("ran.pid")));
        Assert.Equal("tool-not-found", opened.Decoder.Availability().Reason);
    }

    [Fact]
    public void A_tool_that_is_slow_to_answer_for_its_version_is_unavailable_within_the_time_it_was_given()
    {
        using var tools = new FakeTools();
        tools.Script("ffprobe", version: "sleep 2000\n" + FakeTools.Version("ffprobe"));
        var second = TimeSpan.FromSeconds(1);

        using var hurried = FfmpegTools.Open(new FfmpegToolPath(tools.Ffprobe), null);
        var watch = Stopwatch.StartNew();
        var availability = hurried.Prober!.Identify(second, second, default);
        watch.Stop();
        Assert.Equal((false, "tool-timeout", null), (availability.Available, availability.Reason, availability.Identity));
        Assert.Contains("'ffprobe.exe -version' did not answer within the 1 s allowed for identifying the tool.", availability.Detail);
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(5));
        // The first answer is final: asking again with more time does not run the tool again, and it stays unusable.
        watch.Restart();
        Assert.Same(availability, hurried.Prober.Identify(ToolIdentifying.Unhurried, ToolIdentifying.Unhurried, default));
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromMilliseconds(500));
        Assert.Throws<InvalidOperationException>(() => hurried.Prober.Probe(new ProbeRequest(@"C:\x.mp4", false, second, second, 0), new KeptOutput(), default));

        // The same executable, given the time it needs.
        using var patient = FfmpegTools.Open(new FfmpegToolPath(tools.Ffprobe), null);
        Assert.True(patient.Prober!.Availability().Available);
    }

    [Fact]
    public void A_codec_list_that_does_not_arrive_in_time_leaves_decodability_unknown_and_does_not_extend_the_time()
    {
        using var tools = new FakeTools();
        tools.Script("ffmpeg", codecs: "sleep 4000\n" + FakeTools.Codecs);
        using var opened = FfmpegTools.Open(null, new FfmpegToolPath(tools.Ffmpeg));

        var watch = Stopwatch.StartNew();
        var availability = opened.Decoder!.Identify(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), default);
        watch.Stop();
        // The version identified the build in time; the list that was too slow is simply not known.
        Assert.True(availability.Available);
        Assert.Equal(["codec-list-unavailable"], availability.Identity!.Capabilities);
        Assert.Null(opened.Decoder.CanDecode("h264"));
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromMilliseconds(3900));
    }
}

/// <summary>S09: how the FFprobe and FFmpeg backends ask their questions and read the answers.</summary>
public sealed class FfmpegBackendTests
{
    private const string Media = @"C:\media\a file & more.mp4";

    internal const string StreamListing = """
        [STREAM]
        index=0
        codec_name=h264
        profile=High
        codec_type=video
        width=320
        height=240
        pix_fmt=yuv420p
        id=0x1
        time_base=1/15360
        start_pts=0
        duration_ts=30720
        nb_frames=60
        [/STREAM]
        [STREAM]
        index=1
        codec_name=aac
        profile=LC
        codec_type=audio
        sample_rate=44100
        channels=2
        id=0x2
        time_base=1/44100
        start_pts=N/A
        duration_ts=N/A
        nb_frames=N/A
        [/STREAM]
        [STREAM_GROUP]
        index=0
        id=0x9
        [STREAM]
        index=0
        codec_name=repeated-inside-a-group
        id=0x1
        [/STREAM]
        [/STREAM_GROUP]
        [FORMAT]
        format_name=mov,mp4,m4a,3gp,3g2,mj2
        nb_streams=2
        start_time=0.000000
        duration=2.000000
        [/FORMAT]
        """;

    private static void Feed(IToolOutput output, string text)
    {
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
            output.Stdout(Encoding.UTF8.GetBytes(line.TrimStart()));
    }

    // ---- what is asked ----

    [Fact]
    public void Ffprobe_is_asked_for_generated_values_of_one_local_iso_file()
    {
        var streams = FfprobeBackend.Arguments(Media, false);
        var packets = FfprobeBackend.Arguments(Media, true);

        foreach (var arguments in new[] { streams, packets })
        {
            Assert.Equal("file:" + Media, arguments[^1]);
            Assert.Equal(["-f", "mov"], arguments.SkipWhile(a => a != "-f").Take(2));
            Assert.Equal(["-protocol_whitelist", "file"], arguments.SkipWhile(a => a != "-protocol_whitelist").Take(2));
            Assert.Equal(["-ignore_editlist", "1"], arguments.SkipWhile(a => a != "-ignore_editlist").Take(2));
            Assert.Equal(["-v", "error"], arguments.SkipWhile(a => a != "-v").Take(2));
            // No tag, title or other text stored in the file is requested.
            Assert.DoesNotContain(arguments, a => a.Contains("tags", StringComparison.Ordinal) || a.Contains("-show_format", StringComparison.Ordinal) || a.Contains("-show_streams", StringComparison.Ordinal));
        }
        Assert.Contains(streams, a => a.StartsWith("stream=index,id,codec_type", StringComparison.Ordinal) && a.Contains(":format=", StringComparison.Ordinal));
        Assert.Contains("packet=stream_index,pts,dts,duration,size,pos,flags", packets);
        Assert.DoesNotContain(streams, a => a.StartsWith("packet=", StringComparison.Ordinal));
    }

    [Fact]
    public void Ffmpeg_is_asked_to_decode_one_stream_into_nothing()
    {
        var whole = FfmpegDecodeBackend.Arguments(new DecodeRequest(Media, 1, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(30)));
        Assert.Equal(["-nostdin", "-hide_banner", "-nostats", "-loglevel", "level+info", "-max_error_rate", "1", "-f", "mov", "-protocol_whitelist", "file",
            "-ignore_editlist", "1", "-i", "file:" + Media, "-map", "0:1", "-progress", "pipe:1", "-f", "null", "-"], whole);

        var window = FfmpegDecodeBackend.Arguments(new DecodeRequest(Media, 0, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(30)) { StartSeconds = 1.4232199546, DurationSeconds = 2 });
        var input = window.ToList().IndexOf("-i");
        // The window is an input option, so the tool seeks instead of decoding everything before it; and the start is
        // a timestamp of the stream, so the tool is told not to add the file's own start time to it.
        Assert.Equal(["-seek_timestamp", "1", "-ss", "1.42322", "-t", "2"], window.Skip(input - 6).Take(6));
        Assert.DoesNotContain("-seek_timestamp", whole);
        var late = FfmpegDecodeBackend.Arguments(new DecodeRequest(Media, 0, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(30)) { StartSeconds = 100.4, DurationSeconds = 0.5 });
        Assert.Equal(["-seek_timestamp", "1", "-ss", "100.4", "-t", "0.5"], late.SkipWhile(a => a != "-seek_timestamp").Take(6));
        Assert.Equal(["-f", "null", "-"], window.TakeLast(3));
        // No output file, no overwrite switch, no hardware acceleration, no filter.
        foreach (var arguments in new[] { whole, window })
            Assert.DoesNotContain(arguments, a => a is "-y" or "-hwaccel" or "-vf" or "-af" or "-c" or "-xerror");
    }

    // ---- reading ffprobe ----

    [Fact]
    public void Stream_records_are_read_at_the_top_level_only_and_unprinted_values_stay_unknown()
    {
        var kept = new KeptOutput();
        var parser = new ProbeOutputParser(kept, 0);
        Feed(parser, StreamListing);

        Assert.Equal((3L, 0L, false), (parser.Records, parser.IgnoredLines, parser.InsideRecord));
        Assert.Equal(2, kept.Streams.Count);
        var video = kept.Streams[0];
        Assert.Equal((0, "0x1", "video", "h264", "High", 320, 240, "yuv420p"), (video.Index, video.Id, video.CodecType, video.CodecName, video.Profile, video.Width, video.Height, video.PixelFormat));
        Assert.Equal((1L, 15360L, 0L, 30720L, 60L), (video.TimeBaseNumerator, video.TimeBaseDenominator, video.StartPts, video.DurationTs, video.Frames));
        Assert.Equal((null, null), (video.SampleRate, video.Channels));
        var audio = kept.Streams[1];
        Assert.Equal((1, "0x2", "aac", 44100, 2), (audio.Index, audio.Id, audio.CodecName, audio.SampleRate, audio.Channels));
        // "N/A" is not zero.
        Assert.Equal((null, null, null, null, null), (audio.StartPts, audio.DurationTs, audio.Frames, audio.Width, audio.PixelFormat));
        Assert.Equal(new ProbeFormat("mov,mp4,m4a,3gp,3g2,mj2", 2, "0.000000", "2.000000"), Assert.Single(kept.Formats));
    }

    [Fact]
    public void Packet_records_are_delivered_one_by_one_up_to_the_limit()
    {
        const string Packets = """
            [PACKET]
            stream_index=0
            pts=1024
            dts=0
            duration=512
            size=3187
            pos=48
            flags=K__
            [/PACKET]
            [PACKET]
            stream_index=1
            pts=N/A
            dts=N/A
            duration=N/A
            size=N/A
            pos=N/A
            flags=_DC
            [/PACKET]
            [PACKET]
            stream_index=0
            pts=99999999999999999999
            size=12
            pos=-1
            flags=___
            [/PACKET]
            [PACKET]
            pts=5
            [/PACKET]
            """;
        var kept = new KeptOutput();
        var parser = new ProbeOutputParser(kept, 10);
        Feed(parser, Packets);

        Assert.Equal(new ProbePacket(0, 1024, 0, 512, 3187, 48, true, false, false), kept.Packets[0]);
        Assert.Equal(new ProbePacket(1, null, null, null, null, null, false, true, true), kept.Packets[1]);
        // A number that does not fit is unknown, not truncated; a negative position is passed on as printed.
        Assert.Equal(new ProbePacket(0, null, null, null, 12, -1, false, false, false), kept.Packets[2]);
        // A packet that names no stream is not attributed to one.
        Assert.Equal((3, 3L, 1L, false), (kept.Packets.Count, parser.Records, parser.IgnoredLines, parser.PacketLimitReached));

        var limited = new KeptOutput();
        var two = new ProbeOutputParser(limited, 2);
        Feed(two, Packets);
        Assert.Equal((2, true, true), (limited.Packets.Count, two.PacketLimitReached, two.StopRequested));
    }

    [Fact]
    public void Output_that_is_not_ffprobe_output_yields_no_records()
    {
        var kept = new KeptOutput();
        var parser = new ProbeOutputParser(kept, 10);
        Feed(parser, """
            <html>not what was asked for</html>
            [/STREAM]
            index=7
            [STREAM]
            codec_name=h264
            just some words
            [/STREAM]
            [STREAM]
            index=one
            [/STREAM]
            [A][B][C][D][E][F][G][H][I][J][K][L][M][N][O][P][Q][R][S]
            [STREAM]
            index=3
            """);

        // No stream is invented from a record without an index, a non-numeric index, or a record that never closes.
        Assert.Empty(kept.Streams);
        Assert.Empty(kept.Packets);
        Assert.Equal((0L, 7L), (parser.Records, parser.IgnoredLines));
        // And the output stopped inside a record, which is said, not passed over.
        Assert.True(parser.InsideRecord);
    }

    [Fact]
    public void The_probe_backend_runs_the_tool_and_streams_its_records()
    {
        using var tools = new FakeTools();
        tools.Write("streams.txt", StreamListing);
        var packetLines = new StringBuilder();
        for (var i = 0; i < 500; i++) packetLines.Append($"[PACKET]\nstream_index={i % 2}\nsize={100 + i}\npos={1000 + i}\nflags=K__\n[/PACKET]\n");
        tools.Write("packets.txt", packetLines.ToString());
        tools.Script("ffprobe", run: """
            args args.txt
            outfile streams.txt
            """, packets: """
            pid packets.pid
            outfile packets.txt
            hang
            """);
        using var opened = FfmpegTools.Open(new FfmpegToolPath(tools.Ffprobe), null).Identified();

        var streams = new KeptOutput();
        var listing = opened.Prober!.Probe(new ProbeRequest(Media, false, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), 0), streams, default);
        Assert.Equal((true, 3L, 0L, false), (listing.Run.ExitedZero, listing.Records, listing.IgnoredLines, listing.PacketLimitReached));
        Assert.Equal(["0x1", "0x2"], streams.Streams.Select(s => s.Id));
        Assert.Equal(FfprobeBackend.Arguments(Media, false), File.ReadAllLines(tools.PathFor("args.txt")));
        Assert.Equal(listing.Run.Arguments, FfprobeBackend.Arguments(Media, false));

        // The tool would go on for ever; it is stopped as soon as the packet limit is reached.
        var packets = new KeptOutput();
        var limited = opened.Prober.Probe(new ProbeRequest(Media, true, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), 120), packets, default);
        Assert.Equal((ToolEnd.OutputLimit, true, 120L), (limited.Run.End, limited.PacketLimitReached, limited.Records));
        Assert.Equal(120, packets.Packets.Count);
        Assert.Equal(new ProbePacket(1, null, null, null, 219, 1119, true, false, false), packets.Packets[^1]);
    }

    [Fact]
    public void A_probe_that_fails_reports_the_exit_code_and_the_tools_own_message()
    {
        using var tools = new FakeTools();
        tools.Script("ffprobe", """
            err [mov,mp4,m4a,3gp,3g2,mj2 @ 000001] moov atom not found
            err file:C:\media\x.mp4: Invalid data found when processing input
            exit 1
            """);
        using var opened = FfmpegTools.Open(new FfmpegToolPath(tools.Ffprobe), null).Identified();
        var kept = new KeptOutput();
        var outcome = opened.Prober!.Probe(new ProbeRequest(Media, false, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), 0), kept, default);

        Assert.Equal((ToolEnd.Exited, 1, 0L, 2L), (outcome.Run.End, outcome.Run.ExitCode, outcome.Records, outcome.Run.StderrLines));
        Assert.Contains("moov atom not found", outcome.Run.StderrKept[0]);
        Assert.Empty(kept.Streams);
    }

    // ---- reading ffmpeg ----

    public static TheoryData<string, string, string, string, bool, bool> LogLines() => new()
    {
        { "[h264 @ 000001c5e0a4b2c0] [error] error while decoding MB 5 3, bytestream -7", "error", "h264", "error while decoding MB # #, bytestream -#", false, false },
        { "[h264 @ 0x55d0] [info] concealing 120 DC, 120 AC, 120 MV errors in P frame", "info", "h264", "concealing # DC, # AC, # MV errors in P frame", false, true },
        { "[vist#0:0/h264 @ 000001] [dec:h264 @ 000002] [warning] corrupt decoded frame", "warning", "vist#0:0/h264", "corrupt decoded frame", false, true },
        { "[aac @ 000003] [warning] Could not update timestamps for skipped samples.", "warning", "aac", "Could not update timestamps for skipped samples.", false, false },
        { "[null @ 000004] [error] Application provided invalid, non monotonically increasing dts to muxer in stream 0: 3 >= 3", "error", "null", "Application provided invalid, non monotonically increasing dts to muxer in stream #: # >= #", true, false },
        { "[vost#0:0/wrapped_avframe @ 000005] [warning] More than 1000 frames duplicated", "warning", "vost#0:0/wrapped_avframe", "More than # frames duplicated", true, false },
        { "[out#0/null @ 000006] [info] video:25KiB audio:0KiB", "info", "out#0/null", "video:#KiB audio:#KiB", true, false },
        // What the tool says when a range held nothing to decode comes from the stages after the decoder.
        { "[vf#0:0 @ 000008] [warning] No filtered frames for output stream, trying to initialize anyway.", "warning", "vf#0:0", "No filtered frames for output stream, trying to initialize anyway.", true, false },
        { "[af#0:0 @ 000009] [warning] No filtered frames for output stream, trying to initialize anyway.", "warning", "af#0:0", "No filtered frames for output stream, trying to initialize anyway.", true, false },
        { "[out#0/null @ 00000a] [warning] Output file is empty, nothing was encoded(check -ss / -t / -frames parameters if used)", "warning", "out#0/null", "Output file is empty, nothing was encoded(check -ss / -t / -frames parameters if used)", true, false },
        { "[fatal] Error opening input files: Invalid data found when processing input", "fatal", "ffmpeg", "Error opening input files: Invalid data found when processing input", false, false },
        { "[mov,mp4,m4a,3gp,3g2,mj2 @ 000007] [error] stream 0, offset 0x1a2b: partial file", "error", "mov,mp4,m4a,3gp,3g2,mj2", "stream #, offset #: partial file", false, false },
        { "a line without any bracket", "", "ffmpeg", "a line without any bracket", false, false },
        { "[not closed", "", "ffmpeg", "[not closed", false, false }
    };

    [Theory]
    [MemberData(nameof(LogLines))]
    public void A_log_line_is_split_into_level_component_and_a_number_free_wording(string line, string level, string component, string pattern, bool outputSide, bool concealment)
    {
        var parsed = FfmpegLogLine.Parse(line);
        Assert.Equal((level, component, pattern, outputSide, concealment), (parsed.Level, parsed.Component, parsed.Pattern, parsed.OutputSide, parsed.IsConcealment));
    }

    [Fact]
    public void A_decode_run_reports_progress_the_end_and_what_the_decoder_said()
    {
        using var tools = new FakeTools();
        tools.Write("log.txt", """
            Input #0, mov,mp4,m4a,3gp,3g2,mj2, from 'file:x':
            [h264 @ 000001] [error] error while decoding MB 5 3, bytestream -7
            [h264 @ 000001] [error] error while decoding MB 9 1, bytestream -12
            [h264 @ 000001] [info] concealing 120 DC, 120 AC, 120 MV errors in P frame
            [vist#0:0/h264 @ 000002] [dec:h264 @ 000003] [warning] corrupt decoded frame
            [aac @ 000004] [warning] Could not update timestamps for skipped samples.
            [null @ 000005] [error] Application provided invalid, non monotonically increasing dts to muxer in stream 0: 3 >= 3
            [info] frame=   57 fps=0.0 q=-0.0 Lsize=N/A time=00:00:01.90 bitrate=N/A speed= 120x

            """);
        tools.Script("ffmpeg", """
            args args.txt
            errfile log.txt
            out frame=20
            out out_time_us=666666
            out progress=continue
            out frame=57
            out out_time_us=1900000
            out progress=end
            """);
        using var opened = FfmpegTools.Open(null, new FfmpegToolPath(tools.Ffmpeg)).Identified();
        var request = new DecodeRequest(Media, 0, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        var outcome = opened.Decoder!.Decode(request, default);

        Assert.Equal(FfmpegDecodeBackend.Arguments(request), File.ReadAllLines(tools.PathFor("args.txt")));
        // The tool exited with code zero and reached the end although it reported damage: neither is a verdict.
        Assert.Equal((true, true, 57L, 1_900_000L), (outcome.Run.ExitedZero, outcome.ReachedEnd, outcome.Frames, outcome.OutTimeMicroseconds));
        Assert.Equal((2L, 1L, 2L, 1L, 2L, 0L), (outcome.Errors, outcome.Warnings, outcome.Concealment, outcome.OutputSideLines, outcome.OtherLines, outcome.LinesNotListed));
        var top = outcome.Messages[0];
        Assert.Equal((DecodeMessageKind.Error, "error", "h264", "error while decoding MB # #, bytestream -#", "error while decoding MB 5 3, bytestream -7", 2L, false),
            (top.Kind, top.Level, top.Component, top.Text, top.Example, top.Count, top.OutputSide));
        Assert.Equal(2, outcome.Messages.Count(m => m.Kind == DecodeMessageKind.Concealment));
        Assert.Single(outcome.Messages, m => m.OutputSide);
        Assert.Equal(5, outcome.Messages.Count);
    }

    [Fact]
    public void A_decode_that_only_repeats_its_progress_is_stopped_as_stalled_and_one_that_advances_is_not()
    {
        using var tools = new FakeTools();
        using var opened = FfmpegTools.Open(null, new FfmpegToolPath(tools.Ffmpeg)).Identified();
        var request = new DecodeRequest(Media, 0, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(2));

        // Alive and talking, but the frame count and the output time never move.
        tools.Script("ffmpeg", "heartbeat 100");
        var stalled = opened.Decoder!.Decode(request, default);
        Assert.Equal((ToolEnd.Stalled, false, 1L), (stalled.Run.End, stalled.ReachedEnd, stalled.Frames));

        // Slower than the stall limit in total, but every block advances.
        tools.Script("ffmpeg", """
            advance 12 250
            out progress=end
            """);
        var advancing = opened.Decoder.Decode(request, default);
        Assert.Equal((ToolEnd.Exited, 0, true, 12L), (advancing.Run.End, advancing.Run.ExitCode, advancing.ReachedEnd, advancing.Frames));
        Assert.True(advancing.Run.Elapsed > TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void A_decoder_that_logs_without_end_keeps_exact_counts_in_bounded_memory()
    {
        var reader = new DecodeOutputReader();
        for (var i = 0; i < 5_000; i++) reader.Stderr($"[h264 @ 000001] [error] complaint number {i} of the same kind");
        for (var i = 0; i < 200; i++) reader.Stderr($"[h264 @ 000001] [warning] {new string((char)('a' + i % 26), 1 + i / 26)} is a wording of its own");
        var outcome = reader.Outcome(new ToolRun("ffmpeg.exe", [], ToolEnd.Exited, 0, TimeSpan.Zero));

        Assert.Equal((5_000L, 200L), (outcome.Errors, outcome.Warnings));
        Assert.Equal(64, outcome.Messages.Count);
        Assert.Equal(5_000, outcome.Messages[0].Count);
        // Every counted line is either in a listed wording or counted as not listed.
        Assert.Equal(5_200, outcome.Messages.Sum(m => m.Count) + outcome.LinesNotListed);
        Assert.False(outcome.ReachedEnd);
    }

    [Fact]
    public void A_decode_that_crashes_or_is_cancelled_says_so()
    {
        using var tools = new FakeTools();
        using var opened = FfmpegTools.Open(null, new FfmpegToolPath(tools.Ffmpeg)).Identified();
        var request = new DecodeRequest(Media, 0, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

        tools.Script("ffmpeg", """
            out frame=3
            out progress=continue
            exit 0xC0000005
            """);
        var crashed = opened.Decoder!.Decode(request, default);
        Assert.Equal((true, false, 3L), (crashed.Run.Crashed, crashed.ReachedEnd, crashed.Frames));

        tools.Script("ffmpeg", "hang");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var cancelled = opened.Decoder.Decode(request, cancel.Token);
        Assert.Equal((ToolEnd.Cancelled, false, null), (cancelled.Run.End, cancelled.ReachedEnd, cancelled.Frames));
    }

    // ---- review round 2 ----

    [Theory]
    [InlineData("out not-ffprobe-output", 1L, false)]
    [InlineData("out [PACKET]\nout stream_index=0\nout size=500\nout pos=100", 0L, true)]
    public void A_probe_whose_output_is_not_understood_or_stops_inside_a_record_says_so_whatever_its_exit_code(string packets, long ignored, bool inside)
    {
        using var tools = new FakeTools();
        tools.Script("ffprobe", packets: packets);
        using var opened = FfmpegTools.Open(new FfmpegToolPath(tools.Ffprobe), null).Identified();
        var request = new ProbeRequest(Media, true, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), 1000);

        var kept = new KeptOutput();
        var outcome = opened.Prober!.Probe(request, kept, default);
        Assert.Equal((true, 0L, ignored, inside), (outcome.Run.ExitedZero, outcome.Records, outcome.IgnoredLines, outcome.EndedInsideRecord));
        Assert.Empty(kept.Packets);

        // The record once it is closed.
        tools.Script("ffprobe", packets: "out [PACKET]\nout stream_index=0\nout size=500\nout pos=100\nout [/PACKET]");
        var whole = new KeptOutput();
        var complete = opened.Prober.Probe(request, whole, default);
        Assert.Equal((true, 1L, 0L, false), (complete.Run.ExitedZero, complete.Records, complete.IgnoredLines, complete.EndedInsideRecord));
        Assert.Equal(new ProbePacket(0, null, null, null, 500, 100, false, false, false), Assert.Single(whole.Packets));
    }

    [Fact]
    public void A_decode_of_a_range_that_holds_nothing_reports_no_output_and_no_decoder_warning()
    {
        using var tools = new FakeTools();
        // What FFmpeg 9 prints for a window in which it finds nothing to decode.
        tools.Write("log.txt", """
            [vf#0:0 @ 000001] [warning] No filtered frames for output stream, trying to initialize anyway.
            [out#0/null @ 000002] [warning] Output file is empty, nothing was encoded(check -ss / -t / -frames parameters if used)
            [out#0/null @ 000002] [info] video:0KiB audio:0KiB subtitle:0KiB other streams:0KiB global headers:0KiB muxing overhead: unknown
            [info] frame=    0 fps=0.0 q=0.0 Lsize=N/A time=N/A bitrate=N/A speed=N/A

            """);
        tools.Script("ffmpeg", """
            errfile log.txt
            out frame=0
            out out_time_us=N/A
            out progress=end
            """);
        using var opened = FfmpegTools.Open(null, new FfmpegToolPath(tools.Ffmpeg)).Identified();
        var empty = opened.Decoder!.Decode(new DecodeRequest(Media, 0, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30)) { StartSeconds = 50.2, DurationSeconds = 2 }, default);

        Assert.Equal((true, true, 0L, null, false), (empty.Run.ExitedZero, empty.ReachedEnd, empty.Frames, empty.OutTimeMicroseconds, empty.ProducedOutput));
        // The warnings are those of the stages after the decoder; they are counted apart and never as decoder warnings.
        Assert.Equal((0L, 0L, 0L, 2L), (empty.Errors, empty.Warnings, empty.Concealment, empty.OutputSideLines));

        tools.Script("ffmpeg", """
            out frame=50
            out out_time_us=2000000
            out progress=end
            """);
        var decoded = opened.Decoder.Decode(new DecodeRequest(Media, 0, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30)) { StartSeconds = 0, DurationSeconds = 2 }, default);
        Assert.Equal((true, 50L, true), (decoded.ReachedEnd, decoded.Frames, decoded.ProducedOutput));
    }

    [Fact]
    public void The_lines_kept_with_a_decode_run_are_what_the_tool_complained_about_not_its_banner()
    {
        using var tools = new FakeTools();
        var log = new StringBuilder();
        for (var i = 0; i < 60; i++) log.Append($"[info]     title           : text {i} stored in the file\n");
        log.Append("[h264 @ 000001] [error] the one complaint\n");
        log.Append("[aac @ 000002] [warning] and a warning\n");
        tools.Write("log.txt", log.ToString());
        tools.Script("ffmpeg", """
            errfile log.txt
            out frame=5
            out progress=end
            """);
        using var opened = FfmpegTools.Open(null, new FfmpegToolPath(tools.Ffmpeg)).Identified();
        var outcome = opened.Decoder!.Decode(new DecodeRequest(Media, 0, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30)), default);

        Assert.Equal(62, outcome.Run.StderrLines);
        Assert.Equal(["[h264 @ 000001] [error] the one complaint", "[aac @ 000002] [warning] and a warning"], outcome.Run.StderrKept);
        Assert.Equal((1L, 1L, 60L), (outcome.Errors, outcome.Warnings, outcome.OtherLines));
    }
}
