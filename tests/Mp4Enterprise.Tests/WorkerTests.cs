using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Mp4Enterprise.Contracts;
using Mp4Enterprise.Hosting;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Tests;

public sealed class WorkerTests
{
    private static string Executable => Path.Combine(AppContext.BaseDirectory, "worker", "Mp4Enterprise.Worker.exe");
    private static WorkerRequest Command(string name) => new() { RequestId = Guid.NewGuid().ToString("N"), Command = name };

    [Theory]
    [InlineData("file")]
    [InlineData("stdout")]
    public async Task WindowlessBatchProducesSameStructuredResultsAndLogs(string destination)
    {
        using var files = new TestFiles();
        var original = TestFiles.FixtureBytes("avc_aac_bframes.mp4");
        var source = files.Write("input with spaces \u00e8.mp4", original);
        var request = new InspectionRequest
        {
            JobId = "batch-test",
            InputPath = source,
            ResultPath = files.PathFor("result.json"),
            Logging = new() { Destination = destination, Path = destination == "file" ? files.PathFor("log.jsonl") : null }
        };
        var requestPath = files.Write("job.json", JsonSerializer.SerializeToUtf8Bytes(request, WireJson.Options));
        var (exit, stdout, stderr) = await RunBatchAsync(requestPath);
        Assert.Equal(0, exit);
        Assert.Empty(stderr);
        var result = WireJson.Read<JobResult>(File.ReadAllBytes(request.ResultPath));
        Assert.Equal("completed", result.Status);
        Assert.Equal(2, result.Inspection!.Summary.TrackCount);
        Assert.All(result.Inspection.Tracks, t => Assert.True(t.AnalyzedSamples > 0));
        var events = destination == "file" ? File.ReadAllText(request.Logging.Path!) : stdout;
        var records = events.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => WireJson.Read<LogEvent>(Encoding.UTF8.GetBytes(line))).ToArray();
        Assert.Contains(records, e => e.Code == "initialization-completed");
        Assert.Contains(records, e => e.Code == "report-published");
        Assert.Equal(original, File.ReadAllBytes(source));
        if (destination == "file") Assert.Empty(stdout);
    }

    [Fact]
    public async Task InvalidRequestFailsWithoutOpeningAWindowOrCreatingResult()
    {
        using var files = new TestFiles();
        var request = files.Write("bad.json", """{"jobId":"oops","unknownOption":true}"""u8.ToArray());
        var (exit, stdout, stderr) = await RunBatchAsync(request);
        Assert.Equal(3, exit);
        Assert.Empty(stdout);
        Assert.Contains("worker-failed", stderr);
        Assert.Single(Directory.GetFiles(files.DirectoryPath));
    }

    [Fact]
    public async Task OwnedJobTerminatesWorkerEvenBeforePipeConnection()
    {
        var start = new ProcessStartInfo(Executable) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--pipe");
        start.ArgumentList.Add($"test-{Guid.NewGuid():N}");
        using var process = Process.Start(start)!;
        using var job = WindowsProcess.CreateKillOnCloseJob(process);
        try
        {
            Assert.False(process.HasExited);
            job.Dispose();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(timeout.Token);
        }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } }
    }

    [Fact]
    public async Task InputAliasReportAndLogAreNeverOverwritten()
    {
        using var files = new TestFiles();
        var source = files.Write("input.mp4", TestFiles.Ftyp());
        var alias = files.PathFor("alias.json");
        Assert.True(CreateHardLink(alias, source, IntPtr.Zero));
        var request = new InspectionRequest
        {
            JobId = "alias",
            InputPath = source,
            ResultPath = alias,
            Logging = new() { Path = files.PathFor("log.jsonl") }
        };
        var path = files.Write("job.json", JsonSerializer.SerializeToUtf8Bytes(request, WireJson.Options));
        var outcome = await RunBatchAsync(path);
        Assert.Equal(4, outcome.Exit);
        Assert.Equal(TestFiles.Ftyp(), File.ReadAllBytes(source));
        request = request with { ResultPath = files.PathFor("new-result.json"), Logging = new() { Path = alias } };
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(request, WireJson.Options));
        Assert.Equal(4, (await RunBatchAsync(path)).Exit);
        Assert.Equal(TestFiles.Ftyp(), File.ReadAllBytes(source));
    }

    [Fact]
    public async Task PipePublishesPinnedPagesRejectsStaleRevisionAndExportsWithoutOverwrite()
    {
        using var files = new TestFiles();
        var source = files.Write("input.mp4", TestFiles.Join(TestFiles.Ftyp(),
            TestFiles.Box("moov", TestFiles.Box("trak")), TestFiles.Box("mdat")));
        await using var worker = await WorkerClient.StartAsync(Executable, default);
        var start = await worker.SendAsync(Command("open") with
        {
            Job = new() { JobId = "interactive", InputPath = source, Logging = new() { Path = files.PathFor("events.jsonl") } }
        });
        Assert.Equal("running", start.Status);
        var status = await WaitForResultAsync(worker);
        Assert.NotNull(status.Summary);
        var revision = status.Summary.RevisionId;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.SendAsync(Command("outline.open") with { RevisionId = "stale" }));
        var page = await worker.SendAsync(Command("outline.open") with { RevisionId = revision, View = "boxes" });
        Assert.Contains(page.Outline!.Rows, row => row.Label.Contains("moov", StringComparison.Ordinal));
        var expanded = await worker.SendAsync(Command("outline.toggle") with
        {
            RevisionId = revision,
            View = "boxes",
            ViewVersion = page.Outline.Version,
            Key = "box:1"
        });
        Assert.Contains(expanded.Outline!.Rows, row => row.Label.Contains("trak", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.SendAsync(Command("outline.rows") with
        { RevisionId = revision, View = "boxes", ViewVersion = page.Outline.Version }));
        var detail = await worker.SendAsync(Command("details") with { RevisionId = revision, Key = "box:1" });
        Assert.Equal("Ok", detail.Details!.Status);
        var destination = files.PathFor("result.json");
        await worker.SendAsync(Command("report.export") with { RevisionId = revision, OutputPath = destination });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.SendAsync(Command("report.export") with { RevisionId = revision, OutputPath = destination }));
        Assert.Equal(revision, (await worker.SendAsync(Command("status"))).Summary!.RevisionId);
        Assert.Throws<IOException>(() => File.OpenWrite(source).Dispose());
        await worker.DisposeAsync();
        using var unlocked = File.OpenWrite(source);
    }

    [Fact]
    public async Task CancelAndDisconnectReleaseSourceAndBoundedWorker()
    {
        using var files = new TestFiles();
        var boxes = Enumerable.Repeat(TestFiles.Box("free"), 50_000).ToArray();
        var source = files.Write("many.mp4", TestFiles.Join(TestFiles.Ftyp(), TestFiles.Join(boxes)));
        var worker = await WorkerClient.StartAsync(Executable, default);
        try
        {
            await worker.SendAsync(Command("open") with
            {
                Job = new()
                {
                    JobId = "cancel",
                    InputPath = source,
                    Limits = new() { MaxReadBytes = 200_000 },
                    Logging = new() { Path = files.PathFor("events.jsonl") }
                }
            });
            await worker.SendAsync(Command("cancel"));
            var status = await WaitForResultAsync(worker);
            Assert.Contains(status.Status, new[] { "cancelled", "partial", "completed" });
        }
        finally { await worker.DisposeAsync(); }
        using var unlocked = File.OpenWrite(source);
    }

    private static async Task<WorkerResponse> WaitForResultAsync(WorkerClient worker)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var response = await worker.SendAsync(Command("status"), deadline.Token);
            if (response.Status != "running") return response;
            await Task.Delay(25, deadline.Token);
        }
    }

    internal static async Task<(int Exit, string Stdout, string Stderr)> RunBatchAsync(string request)
    {
        var start = new ProcessStartInfo(Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("--request");
        start.ArgumentList.Add(request);
        using var process = Process.Start(start)!;
        using var job = WindowsProcess.CreateKillOnCloseJob(process);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            Assert.Equal(IntPtr.Zero, process.MainWindowHandle);
            return (process.ExitCode, await stdout, await stderr);
        }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newName, string existingName, IntPtr attributes);
}
