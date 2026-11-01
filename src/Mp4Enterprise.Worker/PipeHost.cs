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
                    if (message.SchemaVersion != 1 || string.IsNullOrEmpty(message.RequestId) || message.RequestId.Length > 100)
                        throw new ArgumentException("Invalid protocol version or request ID.");
                    switch (message.Command)
                    {
                        case "inspect":
                            if (session is not null) throw new InvalidOperationException("One inspection per worker; open a new worker for another source.");
                            session = await InspectionSession.CreateAsync(message.Job ?? throw new ArgumentException("Job is required."));
                            response = new() { RequestId = message.RequestId, Status = "running" };
                            break;
                        case "status":
                        case "page":
                            if (session is null) throw new InvalidOperationException("No inspection.");
                            if (!session.Completion.IsCompleted)
                            {
                                response = new() { RequestId = message.RequestId, Status = "running" };
                                break;
                            }
                            var result = await session.Completion;
                            var snapshot = result.Inspection;
                            if (message.Command == "page")
                            {
                                if (snapshot is null || message.RevisionId != snapshot.Summary.RevisionId)
                                    throw new ArgumentException("Unavailable or mismatched evidence revision.");
                                if (message.Count is < 1 or > 200 || message.Offset < 0 || message.Offset > snapshot.Boxes.Count)
                                    throw new ArgumentException("Invalid page bounds.");
                            }
                            response = new()
                            {
                                RequestId = message.RequestId,
                                Status = result.Status,
                                Error = result.Error,
                                Summary = snapshot?.Summary,
                                Boxes = message.Command == "page" ? snapshot!.Boxes.Skip(message.Offset).Take(message.Count).ToArray() : null,
                                Findings = message.Command == "status" ? snapshot?.Findings : null
                            };
                            break;
                        case "cancel":
                            if (session is not null) await session.CancelAsync();
                            response = new() { RequestId = message.RequestId, Status = "cancelling" };
                            break;
                        case "export":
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
