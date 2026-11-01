using System.Buffers.Binary;
using System.Text;

namespace Mp4Enterprise.Tests;

internal sealed class TestFiles : IDisposable
{
    public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "Mp4EnterpriseTests", Guid.NewGuid().ToString("N"));
    public TestFiles() => Directory.CreateDirectory(DirectoryPath);
    public string PathFor(string name) => Path.Combine(DirectoryPath, name);

    public string Write(string name, byte[] bytes)
    {
        var path = PathFor(name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public static byte[] Box(string type, params byte[][] payloads)
    {
        var size = 8 + payloads.Sum(p => p.Length);
        var data = new byte[size];
        BinaryPrimitives.WriteUInt32BigEndian(data, (uint)size);
        Encoding.ASCII.GetBytes(type).CopyTo(data, 4);
        var offset = 8;
        foreach (var payload in payloads) { payload.CopyTo(data, offset); offset += payload.Length; }
        return data;
    }

    public static byte[] Join(params byte[][] values) => values.SelectMany(x => x).ToArray();
    public static byte[] Ftyp() => Box("ftyp", "isom\0\0\0\0"u8.ToArray());
    public void Dispose() => Directory.Delete(DirectoryPath, true);
}
