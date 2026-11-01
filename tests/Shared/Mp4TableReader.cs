using System.Buffers.Binary;

namespace Mp4Enterprise.TestSupport;

/// <summary>One sample as derived from the sample tables (or the trun runs) of a file. <see cref="Chunk"/> is the chunk index, or the moof ordinal for fragments.</summary>
internal sealed record TableSample(int Track, int Index, long Offset, long Size, long Dts, long Cts, long Duration, bool IsSync, int Chunk, int EntryIndex);

/// <summary>
/// Independent reader of classic stbl tables and of moof/traf/trun runs. It sits on <see cref="Mp4BoxWalker"/> and shares nothing with the
/// builder or the engine, so comparing its output with a builder layout or with an ffprobe oracle is a genuine cross-check.
/// Well-formed files only: anything inconsistent throws <see cref="InvalidDataException"/>.
/// </summary>
internal static class Mp4TableReader
{
    public static IReadOnlyList<TableSample> Read(byte[] file) => Read(file, new Mp4Layout(file.Length, 0, Mp4BoxWalker.Walk(file), []));

    /// <summary>Samples of every track in track (trak) order: from the stbl tables when the file has them, plus every moof run.</summary>
    public static IReadOnlyList<TableSample> Read(byte[] file, Mp4Layout layout, IReadOnlyList<uint>? trackIds = null)
    {
        var samples = new List<TableSample>();
        var traks = layout.Find("moov") is null ? [] : layout.Children("moov").Where(b => b.Type == "trak").ToArray();
        for (var t = 0; t < traks.Length; t++) ReadTable(file, layout, traks[t].Path, t, samples);
        ReadFragments(file, layout, trackIds ?? traks.Select(t => TrackId(file, layout.Box(t.Path + "/tkhd"))).ToArray(), samples);
        return samples;
    }

    private static void ReadTable(byte[] f, Mp4Layout layout, string trak, int track, List<TableSample> output)
    {
        var stbl = trak + "/mdia/minf/stbl";
        var sizes = ReadSizes(f, layout.Find(stbl + "/stsz"), layout.Find(stbl + "/stz2"));
        var offsets = ReadChunkOffsets(f, layout.Find(stbl + "/stco"), layout.Find(stbl + "/co64"));
        var stsc = ReadPairs(f, layout.Find(stbl + "/stsc"), 12, (p, i) => (U32(p, 8 + 12 * i), U32(p, 12 + 12 * i), U32(p, 16 + 12 * i)));
        var stts = ReadPairs(f, layout.Find(stbl + "/stts"), 8, (p, i) => (U32(p, 8 + 8 * i), U32(p, 12 + 8 * i), 0L));
        var ctts = layout.Find(stbl + "/ctts");
        var cttsRuns = ReadPairs(f, ctts, 8, (p, i) => (U32(p, 8 + 8 * i), U32(p, 12 + 8 * i), 0L));
        var signedCtts = ctts is not null && f[ctts.PayloadOffset] == 1;
        var stss = layout.Find(stbl + "/stss") is { } stssBox ? ReadPairs(f, stssBox, 4, (p, i) => (U32(p, 8 + 4 * i), 0L, 0L)).Select(e => e.Item1).ToHashSet() : null;

        var dts = new long[sizes.Length];
        var duration = new long[sizes.Length];
        var cts = new long[sizes.Length];
        Expand(stts, sizes.Length, (i, value) => duration[i] = value, "stts");
        long clock = 0;
        for (var i = 0; i < sizes.Length; i++) { dts[i] = clock; clock += duration[i]; }
        var offsetOf = new long[sizes.Length];
        for (var i = 0; i < sizes.Length; i++) cts[i] = dts[i];
        if (ctts is not null)
        {
            Expand(cttsRuns, sizes.Length, (i, value) => cts[i] = dts[i] + (signedCtts ? (int)value : value), "ctts");
        }

        var sampleIndex = 0;
        var chunkOf = new int[sizes.Length];
        var entryOf = new int[sizes.Length];
        for (var chunk = 0; chunk < offsets.Length; chunk++)
        {
            var run = stsc.LastOrDefault(r => r.Item1 <= chunk + 1);
            if (run == default) throw new InvalidDataException("stsc has no entry for chunk " + (chunk + 1));
            var position = offsets[chunk];
            for (var k = 0; k < run.Item2; k++)
            {
                if (sampleIndex >= sizes.Length) throw new InvalidDataException("stsc maps more samples than stsz has");
                offsetOf[sampleIndex] = position;
                chunkOf[sampleIndex] = chunk;
                entryOf[sampleIndex] = (int)run.Item3;
                position += sizes[sampleIndex++];
            }
        }

        if (sampleIndex != sizes.Length) throw new InvalidDataException($"stsc maps {sampleIndex} samples, stsz has {sizes.Length}");
        for (var i = 0; i < sizes.Length; i++)
        {
            output.Add(new TableSample(track, i, offsetOf[i], sizes[i], dts[i], cts[i], duration[i], stss is null || stss.Contains((uint)(i + 1)), chunkOf[i], entryOf[i]));
        }
    }

    private static void Expand((long, long, long)[] runs, int count, Action<int, long> set, string name)
    {
        var index = 0;
        foreach (var (n, value, _) in runs)
        {
            for (var k = 0; k < n; k++)
            {
                if (index >= count) throw new InvalidDataException($"{name} describes more than {count} samples");
                set(index++, value);
            }
        }

        if (index != count) throw new InvalidDataException($"{name} describes {index} samples, expected {count}");
    }

    private static (long, long, long)[] ReadPairs(byte[] f, BoxLayout? box, int entrySize, Func<ReadOnlySpan<byte>, int, (long, long, long)> read)
    {
        if (box is null) return [];
        var payload = f.AsSpan((int)box.PayloadOffset, (int)box.PayloadSize);
        var count = (int)U32(payload, 4);
        if (8L + (long)count * entrySize > payload.Length) throw new InvalidDataException($"{box.Type} claims {count} entries but is {payload.Length} bytes");
        var result = new (long, long, long)[count];
        for (var i = 0; i < count; i++) result[i] = read(payload, i);
        return result;
    }

    private static long[] ReadSizes(byte[] f, BoxLayout? stsz, BoxLayout? stz2)
    {
        if (stsz is not null)
        {
            var p = f.AsSpan((int)stsz.PayloadOffset, (int)stsz.PayloadSize);
            var constant = U32(p, 4);
            var sizes = new long[U32(p, 8)];
            for (var i = 0; i < sizes.Length; i++) sizes[i] = constant != 0 ? constant : U32(p, 12 + 4 * i);
            return sizes;
        }

        if (stz2 is null) return [];
        var q = f.AsSpan((int)stz2.PayloadOffset, (int)stz2.PayloadSize);
        var field = q[7];
        var result = new long[U32(q, 8)];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = field switch
            {
                4 => (q[12 + i / 2] >> (i % 2 == 0 ? 4 : 0)) & 0xF,
                8 => q[12 + i],
                16 => BinaryPrimitives.ReadUInt16BigEndian(q[(12 + 2 * i)..]),
                _ => throw new InvalidDataException($"stz2 field size {field}"),
            };
        }

        return result;
    }

    private static long[] ReadChunkOffsets(byte[] f, BoxLayout? stco, BoxLayout? co64)
    {
        var box = stco ?? co64;
        if (box is null) return [];
        var p = f.AsSpan((int)box.PayloadOffset, (int)box.PayloadSize);
        var result = new long[U32(p, 4)];
        for (var i = 0; i < result.Length; i++) result[i] = box == stco ? U32(p, 8 + 4 * i) : (long)BinaryPrimitives.ReadUInt64BigEndian(p[(8 + 8 * i)..]);
        return result;
    }

    private static void ReadFragments(byte[] f, Mp4Layout layout, IReadOnlyList<uint> trackIds, List<TableSample> output)
    {
        var trex = new Dictionary<uint, (uint Entry, uint Duration, uint Size, uint Flags)>();
        foreach (var box in layout.Boxes.Where(b => b.Type == "trex"))
        {
            var p = f.AsSpan((int)box.PayloadOffset, (int)box.PayloadSize);
            trex[(uint)U32(p, 4)] = ((uint)U32(p, 8), (uint)U32(p, 12), (uint)U32(p, 16), (uint)U32(p, 20));
        }

        var counters = new Dictionary<int, int>();
        var clocks = new Dictionary<int, long>();
        var moofs = layout.TopLevel.Where(b => b.Type == "moof").ToArray();
        for (var fragment = 0; fragment < moofs.Length; fragment++)
        {
            var moof = moofs[fragment];
            foreach (var traf in layout.Children(moof.Path).Where(b => b.Type == "traf"))
            {
                var tfhd = layout.Box(traf.Path + "/tfhd");
                var h = f.AsSpan((int)tfhd.PayloadOffset, (int)tfhd.PayloadSize);
                var flags = (int)U32(h, 0) & 0xFFFFFF;
                var id = (uint)U32(h, 4);
                var track = IndexOfTrack(trackIds, id);
                trex.TryGetValue(id, out var defaults);
                var pos = 8;
                var baseOffset = moof.Offset;
                if ((flags & 0x1) != 0) { baseOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(h[pos..]); pos += 8; }
                var entry = defaults.Entry == 0 ? 1u : defaults.Entry;
                if ((flags & 0x2) != 0) { entry = (uint)U32(h, pos); pos += 4; }
                var duration = defaults.Duration;
                if ((flags & 0x8) != 0) { duration = (uint)U32(h, pos); pos += 4; }
                var size = defaults.Size;
                if ((flags & 0x10) != 0) { size = (uint)U32(h, pos); pos += 4; }
                var sampleFlags = defaults.Flags;
                if ((flags & 0x20) != 0) sampleFlags = (uint)U32(h, pos);

                var clock = clocks.GetValueOrDefault(track);
                if (layout.Find(traf.Path + "/tfdt") is { } tfdt)
                {
                    var d = f.AsSpan((int)tfdt.PayloadOffset, (int)tfdt.PayloadSize);
                    clock = d[0] == 1 ? (long)BinaryPrimitives.ReadUInt64BigEndian(d[4..]) : U32(d, 4);
                }

                var next = counters.GetValueOrDefault(track);
                foreach (var trun in layout.Children(traf.Path).Where(b => b.Type == "trun"))
                {
                    var r = f.AsSpan((int)trun.PayloadOffset, (int)trun.PayloadSize);
                    var version = r[0];
                    var rf = (int)U32(r, 0) & 0xFFFFFF;
                    var count = (int)U32(r, 4);
                    var at = 8;
                    var dataPos = baseOffset;
                    if ((rf & 0x1) != 0) { dataPos += (int)U32(r, at); at += 4; }
                    uint? firstFlags = null;
                    if ((rf & 0x4) != 0) { firstFlags = (uint)U32(r, at); at += 4; }
                    for (var i = 0; i < count; i++)
                    {
                        var d = (rf & 0x100) != 0 ? U32(r, at) : duration; if ((rf & 0x100) != 0) at += 4;
                        var s = (rf & 0x200) != 0 ? U32(r, at) : size; if ((rf & 0x200) != 0) at += 4;
                        var sf = (rf & 0x400) != 0 ? (uint)U32(r, at) : i == 0 && firstFlags is { } ff ? ff : sampleFlags; if ((rf & 0x400) != 0) at += 4;
                        long co = 0;
                        if ((rf & 0x800) != 0) { co = version == 0 ? U32(r, at) : (int)U32(r, at); at += 4; }
                        output.Add(new TableSample(track, next++, dataPos, s, clock, clock + co, d, (sf & 0x10000) == 0, fragment, (int)entry));
                        dataPos += s;
                        clock += d;
                    }
                }

                counters[track] = next;
                clocks[track] = clock;
            }
        }
    }

    private static int IndexOfTrack(IReadOnlyList<uint> ids, uint id)
    {
        for (var i = 0; i < ids.Count; i++)
        {
            if (ids[i] == id) return i;
        }

        throw new InvalidDataException($"track id {id} is not in the moov");
    }

    private static uint TrackId(byte[] f, BoxLayout tkhd) => (uint)U32(f.AsSpan((int)tkhd.PayloadOffset, (int)tkhd.PayloadSize), f[tkhd.PayloadOffset] == 1 ? 20 : 12);
    private static long U32(ReadOnlySpan<byte> p, int offset) => BinaryPrimitives.ReadUInt32BigEndian(p[offset..]);
}
