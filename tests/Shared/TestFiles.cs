using System.Buffers.Binary;
using System.Text;

namespace Mp4Enterprise.TestSupport;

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
        Encoding.Latin1.GetBytes(type).CopyTo(data, 4);
        var offset = 8;
        foreach (var payload in payloads) { payload.CopyTo(data, offset); offset += payload.Length; }
        return data;
    }

    public static byte[] Join(params byte[][] values) => values.SelectMany(x => x).ToArray();
    public static byte[] Ftyp() => Box("ftyp", "isom\0\0\0\0"u8.ToArray());

    /// <summary>Path of a committed fixture copied next to the test assembly.</summary>
    public static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
    public static byte[] FixtureBytes(string name) => File.ReadAllBytes(Fixture(name));
    public void Dispose() => Directory.Delete(DirectoryPath, true);
}
