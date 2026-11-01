using System.Buffers.Binary;
using System.Text.Json;
using Mp4Enterprise.Contracts;

namespace Mp4Enterprise.Hosting;

public static class PipeProtocol
{
    public const int MaxMessageBytes = WireJson.MaxRequestBytes;

    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > MaxMessageBytes) throw new IOException("Invalid pipe message length.");
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, token);
        return WireJson.Read<T>(data);
    }

    public static async Task WriteAsync<T>(Stream stream, T value, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, WireJson.Options);
        if (bytes.Length > MaxMessageBytes) throw new IOException("Pipe response exceeds message limit.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(bytes, token);
        await stream.FlushAsync(token);
    }
}
