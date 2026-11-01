using System.Buffers.Binary;
using System.Text;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>Byte-level builders for the boxes of hand-made movies; every stage whose tests need one precise defect shares them.</summary>
internal static class Mp4Bytes
{
    /// <summary>One edit list entry. <see cref="Rate"/> and <see cref="Fraction"/> are the integer and fraction halves of media_rate.</summary>
    public readonly record struct Edit(ulong Duration, long MediaTime, short Rate = 1, short Fraction = 0);

    public static byte[] U32(params uint[] values)
    {
        var bytes = new byte[values.Length * 4];
        for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i * 4), values[i]);
        return bytes;
    }

    public static byte[] Full(string type, byte version, params byte[][] body) =>
        TestFiles.Box(type, [new byte[] { version, 0, 0, 0 }, .. body]);

    public static byte[] Pairs(string type, byte version, params (uint A, uint B)[] runs) =>
        Full(type, version, U32((uint)runs.Length), U32(runs.SelectMany(r => new[] { r.A, r.B }).ToArray()));

    public static byte[] Stts(params (uint Count, uint Delta)[] runs) => Pairs("stts", 0, runs);
    public static byte[] Ctts(byte version, params (uint Count, uint Offset)[] runs) => Pairs("ctts", version, runs);

    public static byte[] Stsc(params (uint First, uint PerChunk, uint Description)[] runs) =>
        Full("stsc", 0, U32((uint)runs.Length), U32(runs.SelectMany(r => new[] { r.First, r.PerChunk, r.Description }).ToArray()));

    public static byte[] Stsz(params uint[] sizes) => Full("stsz", 0, U32(0, (uint)sizes.Length), U32(sizes));
    public static byte[] StszConstant(uint size, uint count) => Full("stsz", 0, U32(size, count));
    public static byte[] Stco(params uint[] offsets) => Full("stco", 0, U32((uint)offsets.Length), U32(offsets));
    public static byte[] Stss(params uint[] samples) => Full("stss", 0, U32((uint)samples.Length), U32(samples));

    public static byte[] Co64(params ulong[] offsets)
    {
        var bytes = new byte[offsets.Length * 8];
        for (var i = 0; i < offsets.Length; i++) BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(i * 8), offsets[i]);
        return Full("co64", 0, U32((uint)offsets.Length), bytes);
    }

    public static byte[] Stz2(int bits, params uint[] sizes)
    {
        var data = new List<byte>();
        if (bits == 4)
        {
            for (var i = 0; i < sizes.Length; i += 2)
                data.Add((byte)((sizes[i] << 4) | (i + 1 < sizes.Length ? sizes[i + 1] : 0)));
        }
        else
        {
            foreach (var size in sizes)
            {
                if (bits == 16) data.Add((byte)(size >> 8));
                data.Add((byte)size);
            }
        }
        return Full("stz2", 0, new byte[] { 0, 0, 0, (byte)bits }, U32((uint)sizes.Length), data.ToArray());
    }

    /// <summary>An edts box holding one elst of the given version.</summary>
    public static byte[] Edts(byte version, params Edit[] entries)
    {
        var size = version == 1 ? 20 : 12;
        var data = new byte[entries.Length * size];
        for (var i = 0; i < entries.Length; i++)
        {
            var at = i * size;
            var entry = entries[i];
            if (version == 1)
            {
                BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(at), entry.Duration);
                BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(at + 8), entry.MediaTime);
                at += 16;
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at), (uint)entry.Duration);
                BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(at + 4), (int)entry.MediaTime);
                at += 8;
            }
            BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(at), entry.Rate);
            BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(at + 2), entry.Fraction);
        }
        return TestFiles.Box("edts", Full("elst", version, U32((uint)entries.Length), data));
    }

    /// <summary>A sample-to-group box for the given grouping type (for example <c>rap </c>), with no entries.</summary>
    public static byte[] Sbgp(string grouping) => Full("sbgp", 0, Encoding.ASCII.GetBytes(grouping), U32(0));

    /// <summary>dinf whose single data reference is self-contained: the samples are in this file.</summary>
    public static byte[] InternalDinf() =>
        TestFiles.Box("dinf", Full("dref", 0, U32(1), TestFiles.Box("url ", new byte[] { 0, 0, 0, 1 })));

    /// <summary>dinf whose single data reference names a location outside this file.</summary>
    public static byte[] ExternalDinf() =>
        TestFiles.Box("dinf", Full("dref", 0, U32(1), TestFiles.Box("url ", new byte[] { 0, 0, 0, 0 }, "http://example.invalid/media\0"u8.ToArray())));

    /// <summary>The first occurrence of a box type renamed in place, as when a name is damaged but the size still fits.</summary>
    public static byte[] Renamed(byte[] data, string from, string to)
    {
        var copy = (byte[])data.Clone();
        var at = copy.AsSpan().IndexOf(Encoding.ASCII.GetBytes(from));
        if (at < 0) throw new InvalidOperationException($"No {from} box in the file.");
        Encoding.ASCII.GetBytes(to).CopyTo(copy.AsSpan(at));
        return copy;
    }
}

/// <summary>
/// One track of a hand-made movie. The defaults describe a healthy track whose durations agree with its tables, so a
/// test changes one thing with <c>with</c> or <see cref="Table(byte[])"/> and expects exactly the findings that thing causes.
/// Tables whose bytes depend on where the media data starts are given as functions of that position.
/// </summary>
internal sealed record TrackSpec
{
    public string Handler { get; init; } = "vide";
    public uint TrackId { get; init; } = 1;
    public uint TimeScale { get; init; } = 1000;
    /// <summary>Version of tkhd and mdhd (0 = 32-bit durations, 1 = 64-bit).</summary>
    public byte HeaderVersion { get; init; }
    public ulong MdhdDuration { get; init; } = 1000;
    public ulong TkhdDuration { get; init; } = 1000;
    public uint TkhdFlags { get; init; } = 3;
    /// <summary>FourCC of the single sample entry, or null for an stsd without entries.</summary>
    public string? Entry { get; init; } = "avc1";
    public byte[]? Edits { get; init; }
    public byte[] Dinf { get; init; } = Mp4Bytes.InternalDinf();
    public IReadOnlyList<Func<long, byte[]>> Tables { get; init; } = [];

    /// <summary>Ten video samples of 100 bytes and 100 ticks, one chunk at the start of this track's share of mdat, only the first a sync sample.</summary>
    public static TrackSpec Video(int slot = 0) => new()
    {
        TrackId = (uint)slot + 1,
        Tables =
        [
            _ => Mp4Bytes.Stts((10, 100)),
            _ => Mp4Bytes.Stsc((1, 10, 1)),
            _ => Mp4Bytes.Stsz(Enumerable.Repeat(100u, 10).ToArray()),
            b => Mp4Bytes.Stco(unchecked((uint)(b + slot * 1000))),
            _ => Mp4Bytes.Stss(1)
        ]
    };

    /// <summary>The same shape as <see cref="Video"/> for an audio track, where every sample is a sync sample and no stss is written.</summary>
    public static TrackSpec Audio(int slot = 1) => new()
    {
        Handler = "soun",
        Entry = "mp4a",
        TrackId = (uint)slot + 1,
        Tables =
        [
            _ => Mp4Bytes.Stts((10, 100)),
            _ => Mp4Bytes.Stsc((1, 10, 1)),
            _ => Mp4Bytes.Stsz(Enumerable.Repeat(100u, 10).ToArray()),
            b => Mp4Bytes.Stco(unchecked((uint)(b + slot * 1000)))
        ]
    };

    private static string TypeOf(byte[] box) => Encoding.ASCII.GetString(box, 4, 4);

    /// <summary>Replaces the table of the same type, or adds it.</summary>
    public TrackSpec Table(Func<long, byte[]> make)
    {
        var type = TypeOf(make(0));
        return this with { Tables = [.. Tables.Where(t => TypeOf(t(0)) != type), make] };
    }

    public TrackSpec Table(byte[] box) => Table(_ => box);

    public TrackSpec Without(string type) => this with { Tables = [.. Tables.Where(t => TypeOf(t(0)) != type)] };

    /// <summary>Chunk offsets in stco, relative to the first byte of the media data (negative values point before it).</summary>
    public TrackSpec Chunks(params long[] relative) =>
        Table(b => Mp4Bytes.Stco(relative.Select(r => unchecked((uint)(b + r))).ToArray()));

    /// <summary>Sets stts and makes mdhd and tkhd agree with it (the movie and media timescales are equal in these movies).</summary>
    public TrackSpec Timed(params (uint Count, uint Delta)[] runs)
    {
        var total = runs.Aggregate(0UL, (sum, run) => sum + (ulong)run.Count * run.Delta);
        return Table(_ => Mp4Bytes.Stts(runs)) with { MdhdDuration = total, TkhdDuration = total };
    }
}

/// <summary>A hand-made movie: a list of tracks laid out in one file. The default is a clean, fast-start file with one video track.</summary>
internal sealed record MovieSpec
{
    public uint TimeScale { get; init; } = 1000;
    /// <summary>Null means the longest track duration, which is what a correct muxer writes.</summary>
    public ulong? MvhdDuration { get; init; }
    public byte MvhdVersion { get; init; }
    /// <summary>Null means one more than the highest track ID.</summary>
    public uint? NextTrackId { get; init; }
    public IReadOnlyList<TrackSpec> Tracks { get; init; } = [TrackSpec.Video()];
    /// <summary>Bytes of media data; zero means 1000 per track.</summary>
    public int MdatSize { get; init; }
    public bool Ftyp { get; init; } = true;
    public bool MoovFirst { get; init; } = true;
    public bool Fragmented { get; init; }
    /// <summary>Bytes placed before everything else.</summary>
    public byte[] Prefix { get; init; } = [];

    public static MovieSpec Of(params TrackSpec[] tracks) => new() { Tracks = tracks };

    public byte[] Build() => SyntheticMovie.Build(this);
}

internal static class SyntheticMovie
{
    public static byte[] Build(MovieSpec spec)
    {
        var ftyp = spec.Ftyp ? TestFiles.Ftyp() : [];
        var mdat = TestFiles.Box("mdat", new byte[spec.MdatSize > 0 ? spec.MdatSize : Math.Max(1, spec.Tracks.Count) * 1000]);
        // Chunk offsets are fixed width, so building once without the position tells how large moov is.
        var moovSize = Moov(spec, 0).Length;
        var payloadStart = spec.Prefix.Length + ftyp.Length + (spec.MoovFirst ? moovSize : 0) + 8;
        var moov = Moov(spec, payloadStart);
        return spec.MoovFirst ? TestFiles.Join(spec.Prefix, ftyp, moov, mdat) : TestFiles.Join(spec.Prefix, ftyp, mdat, moov);
    }

    private static byte[] Moov(MovieSpec spec, long payloadStart)
    {
        var duration = spec.MvhdDuration ?? spec.Tracks.Select(t => t.TkhdDuration).DefaultIfEmpty(0UL).Max();
        var next = spec.NextTrackId ?? spec.Tracks.Select(t => t.TrackId).DefaultIfEmpty(0u).Max() + 1;
        var children = new List<byte[]> { Mvhd(spec, duration, next) };
        children.AddRange(spec.Tracks.Select(t => Trak(t, payloadStart)));
        if (spec.Fragmented)
            children.Add(TestFiles.Box("mvex", [.. spec.Tracks.Select(t => Mp4Bytes.Full("trex", 0, Mp4Bytes.U32(t.TrackId, 1, 0, 0, 0)))]));
        return TestFiles.Box("moov", [.. children]);
    }

    private static void WriteDuration(byte[] payload, int at, ulong duration, bool wide)
    {
        if (wide) BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(at), duration);
        else BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(at), (uint)duration);
    }

    private static void WriteIdentityMatrix(byte[] payload, int at)
    {
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(at), 0x00010000);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(at + 16), 0x00010000);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(at + 32), 0x40000000);
    }

    private static byte[] Mvhd(MovieSpec spec, ulong duration, uint nextTrackId)
    {
        var wide = spec.MvhdVersion == 1;
        var payload = new byte[wide ? 112 : 100];
        payload[0] = spec.MvhdVersion;
        var timescaleAt = wide ? 20 : 12;
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(timescaleAt), spec.TimeScale);
        WriteDuration(payload, timescaleAt + 4, duration, wide);
        var rateAt = timescaleAt + (wide ? 12 : 8);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(rateAt), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(rateAt + 4), 0x0100);
        WriteIdentityMatrix(payload, rateAt + 16);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(payload.Length - 4), nextTrackId);
        return TestFiles.Box("mvhd", payload);
    }

    private static byte[] Tkhd(TrackSpec track)
    {
        var wide = track.HeaderVersion == 1;
        var payload = new byte[wide ? 96 : 84];
        payload[0] = track.HeaderVersion;
        payload[1] = (byte)(track.TkhdFlags >> 16);
        payload[2] = (byte)(track.TkhdFlags >> 8);
        payload[3] = (byte)track.TkhdFlags;
        var idAt = wide ? 20 : 12;
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(idAt), track.TrackId);
        WriteDuration(payload, idAt + 8, track.TkhdDuration, wide);
        var layerAt = idAt + 8 + (wide ? 8 : 4) + 8;
        if (track.Handler == "soun") BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(layerAt + 4), 0x0100);
        WriteIdentityMatrix(payload, layerAt + 8);
        if (track.Handler == "vide")
        {
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(layerAt + 44), 96u << 16);
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(layerAt + 48), 64u << 16);
        }
        return TestFiles.Box("tkhd", payload);
    }

    private static byte[] Mdhd(TrackSpec track)
    {
        var wide = track.HeaderVersion == 1;
        var payload = new byte[wide ? 36 : 24];
        payload[0] = track.HeaderVersion;
        var timescaleAt = wide ? 20 : 12;
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(timescaleAt), track.TimeScale);
        WriteDuration(payload, timescaleAt + 4, track.MdhdDuration, wide);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(timescaleAt + 4 + (wide ? 8 : 4)), 0x55C4);
        return TestFiles.Box("mdhd", payload);
    }

    private static byte[] Hdlr(TrackSpec track)
    {
        var payload = new byte[25];
        Encoding.ASCII.GetBytes(track.Handler).CopyTo(payload.AsSpan(8));
        return TestFiles.Box("hdlr", payload);
    }

    private static readonly HashSet<string> AudioEntries = ["mp4a", "ac-3", "ec-3", "alac", "Opus", "sowt", "twos"];

    private static byte[] SampleEntry(TrackSpec track)
    {
        var name = track.Entry!;
        byte[] payload;
        if (AudioEntries.Contains(name))
        {
            payload = new byte[28];
            payload[7] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(16), 2);
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(18), 16);
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(24), 44100u << 16);
        }
        else
        {
            payload = new byte[78];
            payload[7] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(24), 96);
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(26), 64);
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(28), 0x00480000);
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(32), 0x00480000);
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(40), 1);
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(74), 0x0018);
            BinaryPrimitives.WriteInt16BigEndian(payload.AsSpan(76), -1);
        }
        return TestFiles.Box(name, payload);
    }

    private static byte[] Trak(TrackSpec track, long payloadStart)
    {
        var stsd = track.Entry is null ? Mp4Bytes.Full("stsd", 0, Mp4Bytes.U32(0)) : Mp4Bytes.Full("stsd", 0, Mp4Bytes.U32(1), SampleEntry(track));
        var stbl = TestFiles.Box("stbl", [stsd, .. track.Tables.Select(make => make(payloadStart))]);
        var mediaHeader = track.Handler == "soun"
            ? Mp4Bytes.Full("smhd", 0, new byte[4])
            : TestFiles.Box("vmhd", new byte[] { 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0 });
        var minf = TestFiles.Box("minf", mediaHeader, track.Dinf, stbl);
        var mdia = TestFiles.Box("mdia", Mdhd(track), Hdlr(track), minf);
        return track.Edits is null ? TestFiles.Box("trak", Tkhd(track), mdia) : TestFiles.Box("trak", Tkhd(track), track.Edits, mdia);
    }
}
