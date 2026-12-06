using Mp4Enterprise.Adapters.FFmpeg;
using Mp4Enterprise.Contracts;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine;
using Mp4Enterprise.Engine.Features.ExternalTools;
using Mp4Enterprise.Hosting;

namespace Mp4Enterprise.Worker;

internal sealed class InspectionSession : IAsyncDisposable
{
    private readonly InspectionRequest request;
    private readonly EventLog log;
    public MediaInspection Inspector { get; }
    private ProgressDto? progress;
    public ProgressDto? Progress => Volatile.Read(ref progress);
    private readonly CancellationTokenSource cancellation = new();
    public Task<JobResult> Completion { get; }

    private InspectionSession(InspectionRequest request, EventLog log, MediaInspection inspector)
    {
        this.request = request;
        this.log = log;
        Inspector = inspector;
        Completion = Task.Run(RunAsync);
    }

    public static async Task<InspectionSession> CreateAsync(InspectionRequest request)
    {
        request.Validate(false);
        var log = new EventLog(request.Logging, request.JobId);
        MediaInspection? inspector = null;
        try
        {
            await log.WriteAsync("application", "info", "initialization-started", "Worker schema 2; read-only container and sample/header analysis.");
            inspector = new MediaInspection(request.InputPath);
            await log.WriteAsync("application", "info", "source-opened", request.InputPath);
            await log.WriteAsync("application", "info", "initialization-completed", "Stable read-only source lease acquired.");
            return new InspectionSession(request, log, inspector);
        }
        catch (Exception ex)
        {
            inspector?.Dispose();
            try { await log.WriteAsync("application", "error", "initialization-failed", ex.Message); }
            finally { await log.DisposeAsync(); }
            throw;
        }
    }

    private async Task<JobResult> RunAsync()
    {
        FfmpegTools? tools = null;
        try
        {
            await log.WriteAsync("media", "info", "inspection-started", $"Bitstream mode: {request.Bitstream}; failOn: {request.FailOn}.");
            ExternalToolsPlan? plan = null;
            if (request.ExternalTools is { } external && (external.Probe != ProbeMode.Off || external.Decode != DecodeMode.Off))
            {
                // Identify the configured executables first: their hash and version are logged before either touches the file.
                tools = FfmpegTools.Open(ToolPath(external.Ffprobe), external.Decode != DecodeMode.Off ? ToolPath(external.Ffmpeg) : null, cancellation.Token);
                foreach (var tool in new[] { tools.Prober?.Availability, tools.Decoder?.Availability })
                {
                    if (tool?.Identity is { } identity)
                        await log.WriteAsync("media", "info", "tool-identified", $"{identity.VersionLine}; sha256 {identity.Sha256}; {identity.Path}");
                    else if (tool is not null)
                        await log.WriteAsync("media", "warning", "tool-unavailable", $"{tool.Role} at {tool.Path}: {tool.Reason}. {tool.Detail}");
                }
                plan = new ExternalToolsPlan
                {
                    Probe = external.Probe,
                    Decode = external.Decode,
                    Prober = tools.Prober,
                    Decoder = tools.Decoder,
                    SampleWindows = external.SampleWindows,
                    SampleWindowSeconds = external.SampleWindowSeconds,
                    ToolTimeout = TimeSpan.FromSeconds(external.ToolTimeoutSeconds),
                    StallTimeout = TimeSpan.FromSeconds(external.StallSeconds)
                };
            }
            var snapshot = Inspector.Analyze(request.Limits, request.Bitstream, new ProgressSink(this), cancellation.Token, plan);
            foreach (var finding in snapshot.Findings.Take(200))
                await log.WriteAsync("media", finding.Severity.ToString().ToLowerInvariant(), finding.RuleId,
                    finding.Offset is { } at ? $"Offset {at}: {finding.Message}" : finding.Message);
            await log.WriteAsync("media", "info", "inspection-finished",
                $"{snapshot.Summary.State}; {snapshot.Summary.BoxCount} boxes; {snapshot.Summary.SampleCount} samples; " +
                $"{snapshot.Summary.Errors} errors, {snapshot.Summary.Warnings} warnings. Logged at most 200 finding examples; full findings are in the report.");
            return new JobResult(2, request.JobId, snapshot.Summary.State.ToString().ToLowerInvariant(), snapshot, null)
            { ExitCode = Inspector.ExitCode(request.FailOn) };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await log.WriteAsync("application", "info", "inspection-cancelled", "Cancelled before an analysis snapshot could be published.");
            return new JobResult(2, request.JobId, "cancelled", null, null) { ExitCode = 5 };
        }
        catch (Exception ex)
        {
            try { await log.WriteAsync("application", "error", "inspection-failed", ex.Message); }
            catch (Exception) { /* A failed required log sink must fail the job, not trigger more logging. */ }
            return new JobResult(2, request.JobId, "failed", null, ex.Message) { ExitCode = 4 };
        }
        finally { tools?.Dispose(); }
    }

    private static FfmpegToolPath? ToolPath(ToolPathOptions? options) => options is null ? null : new FfmpegToolPath(options.Path, options.Sha256);

    public async Task CancelAsync()
    {
        cancellation.Cancel();
        await log.WriteAsync("application", "info", "cancel-requested", "Caller requested cancellation.");
    }

    public async Task ExportAsync(string path)
    {
        if (!Completion.IsCompleted) throw new InvalidOperationException("Inspection is still running.");
        var result = await Completion;
        await log.WriteAsync("application", "info", "report-publication-started", path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ResultFile.WriteAsync(path, result, timeout.Token);
        await log.WriteAsync("application", "info", "report-published", path);
    }

    public Task RecordActionAsync(string command) => log.WriteAsync("application",
        command is "status" or "outline.rows" or "help" ? "debug" : "info", "client-action", command, required: false);

    private sealed class ProgressSink(InspectionSession owner) : IProgress<ProgressDto>
    {
        public void Report(ProgressDto value)
        {
            Volatile.Write(ref owner.progress, value);
            if (value.Kind != "Progress")
                owner.log.WriteAsync("media", "info", value.Stage + "-" + value.Kind.ToLowerInvariant(), value.Message).GetAwaiter().GetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        cancellation.Cancel();
        try { await Completion; }
        finally
        {
            Inspector.Dispose();
            cancellation.Dispose();
            await log.DisposeAsync();
        }
    }
}
