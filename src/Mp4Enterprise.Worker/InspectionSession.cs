using Mp4Enterprise.Contracts;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine;
using Mp4Enterprise.Hosting;

namespace Mp4Enterprise.Worker;

internal sealed class InspectionSession : IAsyncDisposable
{
    private readonly InspectionRequest request;
    private readonly EventLog log;
    private readonly StructureInspector inspector;
    private readonly CancellationTokenSource cancellation = new();
    public Task<JobResult> Completion { get; }

    private InspectionSession(InspectionRequest request, EventLog log, StructureInspector inspector)
    {
        this.request = request;
        this.log = log;
        this.inspector = inspector;
        Completion = Task.Run(RunAsync);
    }

    public static async Task<InspectionSession> CreateAsync(InspectionRequest request)
    {
        request.Validate(false);
        var log = new EventLog(request.Logging, request.JobId);
        StructureInspector? inspector = null;
        try
        {
            await log.WriteAsync("application", "info", "initialization-started", "Worker schema 1; read-only header inspection.");
            inspector = new StructureInspector(request.InputPath);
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
        try
        {
            await log.WriteAsync("media", "info", "inspection-started", "Known-container box-header traversal; payload validation excluded.");
            var snapshot = await inspector.InspectAsync(request.Limits, cancellation.Token);
            await log.WriteAsync("media", "info", "format-observed", snapshot.Summary.FormatEvidence);
            foreach (var finding in snapshot.Findings)
                await log.WriteAsync("media", finding.Severity.ToString().ToLowerInvariant(), finding.RuleId,
                    finding.Offset is { } at ? $"Offset {at}: {finding.Message}" : finding.Message);
            await log.WriteAsync("media", "info", "inspection-finished",
                $"{snapshot.Summary.State}: {snapshot.Summary.StopReason}; {snapshot.Summary.BoxCount} headers.");
            return new JobResult(1, request.JobId, snapshot.Summary.State.ToString().ToLowerInvariant(), snapshot, null);
        }
        catch (Exception ex)
        {
            try { await log.WriteAsync("application", "error", "inspection-failed", ex.Message); }
            catch (Exception) { /* A failed required log sink must fail the job, not trigger more logging. */ }
            return new JobResult(1, request.JobId, "failed", null, ex.Message);
        }
    }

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

    public async ValueTask DisposeAsync()
    {
        cancellation.Cancel();
        try { await Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally
        {
            inspector.Dispose();
            cancellation.Dispose();
            await log.DisposeAsync();
        }
    }
}
