using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Codecs.Aac;

/// <summary>An esds box found in an mp4a sample entry, with the bytes of its payload and the parsed descriptor chain.</summary>
internal sealed record AacConfigLocation(string Location, long PayloadOffset, long PayloadLength, byte[] Payload, AacEsdsInfo Info)
{
    /// <summary>True when every declared byte of the payload is present in <see cref="Payload"/>.</summary>
    public bool Complete => Payload.Length >= PayloadLength;
}

/// <summary>
/// Finds the esds box of an mp4a sample entry. ISO files keep it as a direct child of the entry; QuickTime sound
/// description version 1 and 2 keep it inside a <c>wave</c> child (beside <c>frma</c>, a pseudo mp4a box and a terminator).
/// The direct child is tried first, then <c>wave</c>, and the first esds that carries a decoder specific info wins;
/// when none does, the first esds found is returned so the caller can say what is wrong with it.
/// </summary>
internal static class AacConfigLocator
{
    public const string DirectLocation = "esds";
    public const string WaveLocation = "wave/esds";

    private const int MaxEsdsBytes = 16 * 1024;
    private const int MaxWaveBytes = 64 * 1024;
    private static readonly uint EsdsCode = Fcc.Of("esds");

    /// <summary>
    /// Locates the esds. Child payloads the scanner already copied are used as they are; when a payload is missing or
    /// shorter than declared and a <paramref name="source"/> is given, it is read from there (never more than 16 KiB for an esds).
    /// </summary>
    public static AacConfigLocation? Find(SampleEntryInfo entry, IMediaSource? source = null)
    {
        AacConfigLocation? firstFound = null;
        foreach (var child in entry.Children)
        {
            if (child.Type != DirectLocation) continue;
            var location = Load(DirectLocation, child.PayloadOffset, child.PayloadLength, child.Payload, source);
            if (location.Info.HasUsableConfig) return location;
            firstFound ??= location;
        }

        foreach (var child in entry.Children)
        {
            if (child.Type != "wave") continue;
            var wave = Bytes(child.PayloadOffset, child.PayloadLength, child.Payload, source, MaxWaveBytes);
            foreach (var box in new BoxEnumerator(wave))
            {
                if (box.TypeCode != EsdsCode) continue;
                var location = Load(WaveLocation, child.PayloadOffset + box.PayloadOffset, box.DeclaredSize - box.HeaderSize, box.Payload.ToArray(), null);
                if (location.Info.HasUsableConfig) return location;
                firstFound ??= location;
            }
        }
        return firstFound;
    }

    private static AacConfigLocation Load(string where, long offset, long length, byte[]? payload, IMediaSource? source)
    {
        var bytes = Bytes(offset, length, payload, source, MaxEsdsBytes);
        return new AacConfigLocation(where, offset, Math.Max(0, length), bytes, AacEsds.Read(bytes, offset, null));
    }

    private static byte[] Bytes(long offset, long length, byte[]? payload, IMediaSource? source, int cap)
    {
        var wanted = (int)Math.Clamp(length, 0, cap);
        if (wanted == 0) return [];
        if (payload is not null && payload.Length >= wanted) return payload.Length == wanted ? payload : payload.AsSpan(0, wanted).ToArray();
        if (source is not null && offset >= 0 && offset < source.Length)
        {
            var buffer = new byte[(int)Math.Min(wanted, source.Length - offset)];
            var read = source.Read(offset, buffer);
            return read == buffer.Length ? buffer : buffer.AsSpan(0, read).ToArray();
        }
        return payload ?? [];
    }
}
