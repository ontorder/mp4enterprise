using System.Text;
using System.Text.Json;
using Mp4Enterprise.Contracts;
using Mp4Enterprise.Hosting;
using Mp4Enterprise.TestSupport;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine;

namespace Mp4Enterprise.Tests;

public sealed class ContractAndOutputTests
{
    [Theory]
    [InlineData("""{"schemaVersion":1,"schemaVersion":2,"jobId":"a","inputPath":"C:\\in.mp4","logging":{}}""")]
    [InlineData("""{"jobId":"a","inputPath":"C:\\in.mp4","logging":{},"repair":true}""")]
    [InlineData("""{"jobId":"a","inputPath":"C:\\in.mp4","logging":{"destination":"stdout","typo":1}}""")]
    public void RejectsDuplicateAndUnknownFields(string json) =>
        Assert.Throws<JsonException>(() => WireJson.Read<InspectionRequest>(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void RejectsUnsupportedOperationsAndRelativeOrCollidingPaths()
    {
        var request = new InspectionRequest { JobId = "test", InputPath = @"C:\in.mp4", ResultPath = @"C:\out.json", Logging = new() { Destination = "stdout" } };
        request.Validate(true);
        Assert.Throws<ArgumentException>(() => (request with { InputPath = "in.mp4" }).Validate(true));
        Assert.Throws<ArgumentException>(() => (request with { Operation = "repair" }).Validate(true));
        Assert.Throws<ArgumentException>(() => (request with { ResultPath = request.InputPath }).Validate(true));
        Assert.Throws<ArgumentException>(() => (request with { SchemaVersion = 1 }).Validate(true));
    }

    [Fact]
    public void RejectsDeviceAndNetworkPathsBeforeOpeningThem()
    {
        Assert.Throws<ArgumentException>(() => InspectionRequest.RequireAbsolute(@"\\.\pipe\blocked"));
        Assert.Throws<ArgumentException>(() => InspectionRequest.RequireAbsolute(@"\\server\share\input.mp4"));
        Assert.Throws<ArgumentException>(() => InspectionRequest.RequireAbsolute(@"C:\input.mp4:other"));
        Assert.Throws<ArgumentException>(() => InspectionRequest.RequireAbsolute(@"C:\NUL.mp4"));
    }

    [Fact]
    public async Task ReportsNeverOverwriteExistingFilesAndCancelledWritesLeaveNoPartial()
    {
        using var files = new TestFiles();
        var path = files.Write("input.mp4", [1, 2, 3]);
        var result = new JobResult(2, "test", "failed", null, "example");
        await Assert.ThrowsAsync<IOException>(() => ResultFile.WriteAsync(path, result, default));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ResultFile.WriteAsync(files.PathFor("cancelled.json"), result, cancelled.Token));
        Assert.Single(Directory.GetFiles(files.DirectoryPath));
        var output = files.PathFor("report.json");
        await ResultFile.WriteAsync(output, result, default);
        Assert.Equal("test", WireJson.Read<JobResult>(File.ReadAllBytes(output)).JobId);
        await Assert.ThrowsAsync<IOException>(() => ResultFile.WriteAsync(output, result, default));
    }

    [Fact]
    public async Task ConcurrentPublicationHasOnlyOneWinner()
    {
        using var files = new TestFiles();
        var destination = files.PathFor("race.json");
        var result = new JobResult(2, "test", "failed", null, null);
        async Task<bool> Publish()
        {
            try { await ResultFile.WriteAsync(destination, result, default); return true; }
            catch (IOException) { return false; }
        }

        var outcomes = await Task.WhenAll(Publish(), Publish());
        Assert.Single(outcomes, x => x);
        Assert.Single(Directory.GetFiles(files.DirectoryPath));
    }

    [Fact]
    public async Task Oversized_report_is_streamed_to_a_cap_and_leaves_no_partial_file()
    {
        using var files = new TestFiles();
        using var inspector = new MediaInspection(files.Write("input.mp4", TestFiles.FixtureBytes("avc_aac_bframes.mp4")));
        var report = inspector.Analyze(new(), BitstreamMode.Off);
        var example = new FindingDto("fnd:0", "test.example", Severity.Info, FindingBasis.Heuristic,
            new string('x', 1024), "file", null, null, 1);
        var oversized = report with { Findings = Enumerable.Repeat(example, 70_000).ToArray() };
        var output = files.PathFor("large.json");
        var result = new JobResult(2, "large", "completed", oversized, null);
        var error = await Assert.ThrowsAsync<IOException>(() => ResultFile.WriteAsync(output, result, default));
        Assert.Contains("size limit", error.Message);
        Assert.Single(Directory.GetFiles(files.DirectoryPath));
    }

    [Fact]
    public void Schema_two_failure_result_has_stable_json()
    {
        var result = new JobResult(2, "job", "failed", null, "example") { ExitCode = 4 };
        Assert.Equal("""{"schemaVersion":2,"jobId":"job","status":"failed","inspection":null,"error":"example","exitCode":4}""",
            JsonSerializer.Serialize(result, WireJson.Options));
    }

    [Fact]
    public async Task PipeRejectsOversizedFrameBeforeAllocatingPayload()
    {
        using var stream = new MemoryStream(BitConverter.GetBytes(int.MaxValue));
        await Assert.ThrowsAsync<IOException>(() => PipeProtocol.ReadAsync<WorkerRequest>(stream, default));
    }

    [Fact]
    public async Task EventLogUsesStructuredBoundedRecordsAndExclusiveFiles()
    {
        using var files = new TestFiles();
        var path = files.PathFor("events.jsonl");
        await using (var log = new EventLog(new() { Path = path }, "job"))
        {
            await log.WriteAsync("application", "info", "initialized", "hello\nworld");
            await log.WriteAsync("media", "warning", "finding", new string('x', 5000));
            Assert.Throws<IOException>(() => new EventLog(new() { Path = path }, "second"));
        }
        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Length);
        var first = WireJson.Read<LogEvent>(Encoding.UTF8.GetBytes(lines[0]));
        var second = WireJson.Read<LogEvent>(Encoding.UTF8.GetBytes(lines[1]));
        Assert.Equal(1, first.Sequence);
        Assert.Equal(2, second.Sequence);
        Assert.Equal(1024, second.Message.Length);
        Assert.Equal(TimeSpan.Zero, first.Timestamp.Offset);
    }
}
