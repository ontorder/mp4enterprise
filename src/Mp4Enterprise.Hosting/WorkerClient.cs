using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Mp4Enterprise.Contracts;

namespace Mp4Enterprise.Hosting;

[SupportedOSPlatform("windows")]
public sealed class WorkerClient : IAsyncDisposable
{
    private readonly Process process;
    private readonly SafeFileHandle job;
    private readonly NamedPipeClientStream pipe;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Task stderrDrain;
    private readonly StringBuilder stderr = new();
    private bool disposed;

    private WorkerClient(Process process, SafeFileHandle job, NamedPipeClientStream pipe)
    {
        this.process = process;
        this.job = job;
        this.pipe = pipe;
        stderrDrain = DrainErrorsAsync();
    }

    public static async Task<WorkerClient> StartAsync(string executable, CancellationToken token)
    {
        var name = $"mp4enterprise-{Guid.NewGuid():N}";
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("--pipe");
        start.ArgumentList.Add(name);
        var process = Process.Start(start) ?? throw new IOException("Worker failed to start.");
        SafeFileHandle? job = null;
        NamedPipeClientStream? pipe = null;
        WorkerClient? client = null;
        try
        {
            job = WindowsProcess.CreateKillOnCloseJob(process);
            pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            client = new WorkerClient(process, job, pipe);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await pipe.ConnectAsync(timeout.Token);
            var hello = await client.SendAsync(new WorkerRequest { RequestId = Guid.NewGuid().ToString("N"), Command = "hello" }, timeout.Token);
            if (hello.Status != "ready") throw new IOException("Worker handshake failed.");
            return client;
        }
        catch
        {
            if (client is not null) await client.DisposeAsync();
            else
            {
                if (!process.HasExited) process.Kill(true);
                pipe?.Dispose();
                job?.Dispose();
                process.Dispose();
            }
            throw;
        }
    }

    public async Task<WorkerResponse> SendAsync(WorkerRequest request, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await PipeProtocol.WriteAsync(pipe, request, timeout.Token);
                var response = await PipeProtocol.ReadAsync<WorkerResponse>(pipe, timeout.Token);
                if (response.SchemaVersion != 2 || response.RequestId != request.RequestId)
                    throw new IOException("Worker protocol identity mismatch.");
                if (response.Status == "error") throw new InvalidOperationException(response.Error);
                return response;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                // A partially exchanged frame cannot safely be reused.
                pipe.Dispose();
                job.Dispose();
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private async Task DrainErrorsAsync()
    {
        var buffer = new char[512];
        try
        {
            int count;
            while ((count = await process.StandardError.ReadAsync(buffer)) > 0)
            {
                lock (stderr)
                {
                    stderr.Append(buffer, 0, count);
                    if (stderr.Length > 4096) stderr.Remove(0, stderr.Length - 4096);
                }
            }
        }
        catch (IOException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (disposed) return;
            disposed = true;
            pipe.Dispose();
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(deadline.Token);
            }
            catch (OperationCanceledException) { if (!process.HasExited) process.Kill(true); }
            finally { job.Dispose(); }
            await process.WaitForExitAsync();
            await stderrDrain;
            process.Dispose();
        }
        finally { gate.Release(); }
    }
}
