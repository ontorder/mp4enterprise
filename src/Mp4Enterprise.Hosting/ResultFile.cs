using System.Text.Json;
using Mp4Enterprise.Contracts;

namespace Mp4Enterprise.Hosting;

public static class ResultFile
{
    public static async Task WriteAsync(string destination, JobResult result, CancellationToken token)
    {
        InspectionRequest.RequireAbsolute(destination);
        destination = Path.GetFullPath(destination);
        if (File.Exists(destination)) throw new IOException("Result destination already exists; overwriting is forbidden.");
        var data = JsonSerializer.SerializeToUtf8Bytes(result, WireJson.Options);
        if (data.Length > 64 * 1024 * 1024) throw new IOException("Result size limit exceeded.");
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!,
            $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.partial");
        var created = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous))
            {
                created = true;
                await stream.WriteAsync(data, token);
                await stream.FlushAsync(token);
                stream.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, false);
        }
        finally
        {
            if (created && File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
