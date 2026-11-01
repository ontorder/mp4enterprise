using System.Diagnostics;
using System.Text.Json;
using Mp4Enterprise.Contracts;

namespace Mp4Enterprise.Hosting;

public sealed class EventLog : IAsyncDisposable
{
    private const long MaxBytes = 8 * 1024 * 1024;
    private readonly Stream stream;
    private readonly bool ownsStream;
    private readonly string jobId;
    private readonly string minimum;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly SemaphoreSlim gate = new(1, 1);
    private long sequence;
    private long bytes;

    public EventLog(LogOptions options, string jobId)
    {
        this.jobId = jobId;
        minimum = options.MinimumLevel;
        if (options.Destination == "file")
        {
            InspectionRequest.RequireAbsolute(options.Path);
            stream = new FileStream(options.Path!, FileMode.CreateNew, FileAccess.Write,
                FileShare.Read, 4096, FileOptions.Asynchronous);
            ownsStream = true;
        }
        else if (options.Destination == "stdout")
        {
            WindowsProcess.RequireStandardOutput();
            stream = Console.OpenStandardOutput();
        }
        else throw new ArgumentException("Unsupported log destination.");
    }

    public async Task WriteAsync(string category, string level, string code, string message, bool required = true)
    {
        if (!required && Rank(level) < Rank(minimum)) return;
        await gate.WaitAsync();
        try
        {
            var item = new LogEvent(1, DateTimeOffset.UtcNow, Environment.ProcessId, ++sequence,
                clock.Elapsed.TotalMilliseconds, jobId, category, level, code,
                message.Length > 1024 ? message[..1024] : message);
            var data = JsonSerializer.SerializeToUtf8Bytes(item, WireJson.Options);
            if (bytes + data.Length + 1 > MaxBytes) throw new IOException("Session log quota exceeded.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await stream.WriteAsync(data, timeout.Token).AsTask().WaitAsync(timeout.Token);
            await stream.WriteAsync("\n"u8.ToArray(), timeout.Token).AsTask().WaitAsync(timeout.Token);
            await stream.FlushAsync(timeout.Token).WaitAsync(timeout.Token);
            bytes += data.Length + 1;
        }
        finally { gate.Release(); }
    }

    private static int Rank(string level) => level switch
    {
        "debug" => 0,
        "info" => 1,
        "warning" => 2,
        "error" => 3,
        _ => throw new ArgumentException("Invalid log level.")
    };

    public async ValueTask DisposeAsync()
    {
        if (ownsStream) await stream.DisposeAsync();
        gate.Dispose();
    }
}
