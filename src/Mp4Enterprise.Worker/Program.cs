using System.Text.Json;
using Mp4Enterprise.Contracts;
using Mp4Enterprise.Core;
using Mp4Enterprise.Hosting;

namespace Mp4Enterprise.Worker;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        WindowsProcess.SuppressErrorDialogs();
        try
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
                throw new PlatformNotSupportedException("Windows x64 is required.");
            if (args.Length != 2 || args[0] is not ("--request" or "--pipe"))
                throw new ArgumentException("Usage: Mp4Enterprise.Worker.exe --request <absolute-json-path> | --pipe <name>");
            if (args[0] == "--pipe")
            {
                await PipeHost.RunAsync(args[1]);
                return 0;
            }
            InspectionRequest.RequireAbsolute(args[1]);
            await using var requestFile = new FileStream(args[1], FileMode.Open, FileAccess.Read, FileShare.Read);
            if (requestFile.Length > WireJson.MaxRequestBytes) throw new JsonException("Request exceeds size limit.");
            var bytes = new byte[(int)requestFile.Length];
            await requestFile.ReadExactlyAsync(bytes);
            var request = WireJson.Read<InspectionRequest>(bytes);
            request.Validate(true);
            await using var session = await InspectionSession.CreateAsync(request);
            var result = await session.Completion;
            await session.ExportAsync(request.ResultPath!);
            return result.Inspection?.Summary.State switch
            {
                InspectionState.Completed => 0,
                InspectionState.Partial => 2,
                InspectionState.Cancelled => 5,
                _ => 4
            };
        }
        catch (Exception ex)
        {
            try
            {
                var entry = new LogEvent(1, DateTimeOffset.UtcNow, Environment.ProcessId, 1, 0,
                    "bootstrap", "application", "error", "worker-failed",
                    ex.Message.Length > 1024 ? ex.Message[..1024] : ex.Message);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, WireJson.Options);
                var stderr = Console.OpenStandardError();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await stderr.WriteAsync(bytes, timeout.Token);
                await stderr.WriteAsync("\n"u8.ToArray(), timeout.Token);
            }
            catch (Exception) { /* No valid stderr is possible for a windowless launch. */ }
            return ex is ArgumentException or JsonException ? 3 : 4;
        }
    }
}
