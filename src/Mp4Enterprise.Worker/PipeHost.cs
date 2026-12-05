using System.Runtime.Versioning;
using Mp4Enterprise.Contracts;
using Mp4Enterprise.Hosting;

namespace Mp4Enterprise.Worker;

[SupportedOSPlatform("windows")]
internal static class PipeHost
{
    public static async Task RunAsync(string name)
    {
        await using var pipe = WindowsProcess.CreateLocalPipe(name);
        using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await pipe.WaitForConnectionAsync(connectTimeout.Token);
        InspectionSession? session = null;
        var greeted = false;
        try
        {
            while (pipe.IsConnected)
            {
                WorkerRequest message;
                try
                {
                    using var readTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
                    message = await PipeProtocol.ReadAsync<WorkerRequest>(pipe, readTimeout.Token);
                }
                catch (EndOfStreamException) { break; }
                WorkerResponse response;
                var shutdown = false;
                try
                {
                    if (message.SchemaVersion != 2 || string.IsNullOrEmpty(message.RequestId) || message.RequestId.Length > 100)
                        throw new ArgumentException("Invalid protocol version or request ID.");
                    if (!greeted && message.Command != "hello") throw new ArgumentException("Handshake required.");
                    if (session is not null) await session.RecordActionAsync(message.Command);
                    switch (message.Command)
                    {
                        case "hello":
                            if (greeted) throw new InvalidOperationException("Handshake already completed.");
                            greeted = true;
                            response = new() { RequestId = message.RequestId, Status = "ready" };
                            break;
                        case "open":
                            if (session is not null) throw new InvalidOperationException("One inspection per worker; open a new worker for another source.");
                            session = await InspectionSession.CreateAsync(message.Job ?? throw new ArgumentException("Job is required."));
                            response = new() { RequestId = message.RequestId, Status = "running" };
                            break;
                        case "status":
                            if (session is null) throw new InvalidOperationException("No inspection.");
                            if (!session.Completion.IsCompleted)
                            {
                                response = new() { RequestId = message.RequestId, Status = "running", Progress = session.Progress };
                                break;
                            }
                            var result = await session.Completion;
                            var snapshot = result.Inspection;
                            response = new()
                            {
                                RequestId = message.RequestId,
                                Status = result.Status,
                                Error = result.Error,
                                Summary = snapshot?.Summary,
                                Progress = session.Progress
                            };
                            break;
                        case "outline.open":
                        case "outline.rows":
                        case "outline.toggle":
                        case "outline.locate":
                        case "details":
                        case "help":
                            if (session is null || !session.Completion.IsCompleted) throw new InvalidOperationException("Analysis is not complete.");
                            session.Inspector.RequireRevision(message.RevisionId);
                            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                            {
                                response = new()
                                {
                                    RequestId = message.RequestId,
                                    Status = "ok",
                                    Outline = message.Command.StartsWith("outline.", StringComparison.Ordinal)
                                        ? session.Inspector.Outline(message.Command, message.View, message.ViewVersion,
                                            message.Offset, message.Count, message.Key, deadline.Token) : null,
                                    Details = message.Command == "details"
                                        ? session.Inspector.Details(message.Key ?? throw new ArgumentException("Key is required."),
                                            message.Offset, message.Count, message.FieldOffset, deadline.Token) : null,
                                    Help = message.Command == "help" ? session.Inspector.Help(message.Key ?? "") : null
                                };
                            }
                            break;
                        case "cancel":
                            if (session is not null) await session.CancelAsync();
                            response = new() { RequestId = message.RequestId, Status = "cancelling" };
                            break;
                        case "report.export":
                            if (session is null) throw new InvalidOperationException("No inspection.");
                            var completed = session.Completion.IsCompleted ? await session.Completion : null;
                            if (completed?.Inspection?.Summary.RevisionId != message.RevisionId || message.RevisionId is null)
                                throw new ArgumentException("Export requires the current published revision.");
                            await session.ExportAsync(message.OutputPath ?? throw new ArgumentException("OutputPath is required."));
                            response = new() { RequestId = message.RequestId, Status = "exported" };
                            break;
                        case "shutdown":
                            response = new() { RequestId = message.RequestId, Status = "closing" };
                            shutdown = true;
                            break;
                        default: throw new ArgumentException("Unknown command.");
                    }
                }
                catch (Exception ex)
                {
                    response = new() { RequestId = message.RequestId ?? "", Status = "error", Error = ex.Message };
                }
                using var writeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await PipeProtocol.WriteAsync(pipe, response, writeTimeout.Token);
                if (shutdown) break;
            }
        }
        finally
        {
            if (session is not null) await session.DisposeAsync();
        }
    }
}
