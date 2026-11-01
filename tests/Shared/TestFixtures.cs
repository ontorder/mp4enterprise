using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Mp4Enterprise.TestSupport;

/// <summary>One file listed in fixtures-manifest.json: the fixture binary itself or one of its ffprobe oracles.</summary>
internal sealed record FixtureFile(string Name, string Kind, long Bytes, string Sha256);

/// <summary>
/// Per-stream facts recorded by the generator from the ffprobe oracles. <see cref="Packets"/> counts the rows of packets.csv (edit list applied),
/// <see cref="RawPackets"/> those of raw.packets.csv (every sample of the sample tables). Width/height/sampleRate/channels are 0 when not applicable.
/// </summary>
internal sealed record FixtureStream(int Index, string? CodecType, string? CodecName, string? CodecTag, int Packets, int RawPackets, int Width, int Height, int SampleRate, int Channels);

internal sealed record FixtureFacts(string[] TopLevelBoxes, FixtureStream[] Streams);

/// <summary>Rules that must not fire on the fixture: nothing above <see cref="SeverityAbove"/> and none of <see cref="RuleIds"/>.</summary>
internal sealed record FixtureMustNotFire(string SeverityAbove, string[] RuleIds);

/// <summary>
/// A fixture as described by the manifest. <see cref="Container"/> is classic, fragmented, init or segment; <see cref="Synthetic"/> is
/// "none" or says what is not real-encoder output; <see cref="OracleSource"/> are the files ffprobe read (init + segment for a segment).
/// </summary>
internal sealed record FixtureEntry(
    string Name,
    string Role,
    string Origin,
    string Synthetic,
    string Container,
    bool Decodes,
    string[] OracleSource,
    long PositionBase,
    string[] Commands,
    FixtureFacts Facts,
    FixtureMustNotFire MustNotFire,
    FixtureFile[] Files)
{
    public string Stem => Path.GetFileNameWithoutExtension(Name);
    public bool IsSynthetic => !string.Equals(Synthetic, "none", StringComparison.Ordinal);

    /// <summary>Name of the file of the given kind: fixture, packets, frames, streams or rawPackets.</summary>
    public string FileOfKind(string kind) => Files.Single(f => f.Kind == kind).Name;

    /// <summary>The bytes the oracles were produced from: the fixture itself, or the init segment followed by the media segment.</summary>
    public byte[] OracleBytes() => OracleSource.SelectMany(TestFixtures.ReadBytes).ToArray();
}

internal sealed record FixtureManifest(int Schema, FixtureEntry[] Fixtures);

/// <summary>A row of an ffprobe packets oracle (<c>stream_index,pts,dts,duration,size,pos,flags</c>); N/A values are null.</summary>
internal sealed record OraclePacket(int Stream, long? Pts, long? Dts, long? Duration, long Size, long? Pos, string Flags)
{
    public bool IsKey => Flags.StartsWith('K');
}

/// <summary>Access to the committed fixtures copied next to the test assembly, their manifest and their ffprobe oracles. BCL only.</summary>
internal static class TestFixtures
{
    private static readonly Lazy<FixtureManifest> LazyManifest = new(() => LoadManifest(PathOf("fixtures-manifest.json")));

    public static string FolderPath => Path.Combine(AppContext.BaseDirectory, "Fixtures");
    public static string PathOf(string file) => Path.Combine(FolderPath, file);
    public static byte[] ReadBytes(string file) => File.ReadAllBytes(PathOf(file));

    public static FixtureManifest Manifest => LazyManifest.Value;
    public static FixtureEntry Get(string name) => Manifest.Fixtures.Single(f => f.Name == name);

    public static string Sha256(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static Mp4Layout LayoutOf(byte[] file) => new(file.Length, 0, Mp4BoxWalker.Walk(file), []);

    public static IReadOnlyList<OraclePacket> ReadPackets(string csvFile)
    {
        var rows = new List<OraclePacket>();
        foreach (var line in File.ReadAllLines(PathOf(csvFile)))
        {
            if (line.Length == 0) continue;
            var f = line.Split(',');
            if (f.Length < 7) throw new InvalidDataException($"{csvFile}: expected 7 columns in '{line}'");
            rows.Add(new OraclePacket(int.Parse(f[0], CultureInfo.InvariantCulture), Number(f[1]), Number(f[2]), Number(f[3]), long.Parse(f[4], CultureInfo.InvariantCulture), Number(f[5]), f[6]));
        }

        return rows;
    }

    /// <summary>The ffprobe -show_streams -show_format document; the file starts with a UTF-8 byte order mark, which ReadAllText strips.</summary>
    public static JsonDocument ReadStreamsJson(string jsonFile) => JsonDocument.Parse(File.ReadAllText(PathOf(jsonFile)));

    private static long? Number(string text) => text == "N/A" ? null : long.Parse(text, CultureInfo.InvariantCulture);

    private static FixtureManifest LoadManifest(string path) =>
        JsonSerializer.Deserialize<FixtureManifest>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
        ?? throw new InvalidDataException("fixtures-manifest.json is empty");
}
