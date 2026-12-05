using System.Buffers.Binary;
using System.Text;

namespace Mp4Enterprise.TestSupport;

/// <summary>Big-endian byte writer with box nesting. Records every box it opens so the layout is known without re-parsing.</summary>
internal sealed class BoxWriter
{
    private readonly long _base;
    private readonly List<RawBox> _boxes = [];
    private readonly Stack<(int Index, int Start, bool Large)> _open = new();
    private byte[] _buffer = new byte[1024];
    private int _length;

    public BoxWriter(long baseOffset = 0) => _base = baseOffset;

    public int Length => _length;
    public long Position => _base + _length;
    public IReadOnlyList<RawBox> Boxes => _boxes;
    public byte[] ToArray() => _buffer.AsSpan(0, _length).ToArray();

    public void Begin(string type, bool large = false)
    {
        CheckType(type);
        var parent = _open.Count == 0 ? -1 : _open.Peek().Index;
        var start = _length;
        _boxes.Add(new RawBox(type, Position, 0, large ? 16 : 8, _open.Count, parent));
        _open.Push((_boxes.Count - 1, start, large));
        if (large)
        {
            U32(1);
            FourCc(type);
            U64(0UL);
        }
        else
        {
            U32(0);
            FourCc(type);
        }
    }

    public void End()
    {
        var (index, start, large) = _open.Pop();
        var size = _length - start;
        _boxes[index].Size = size;
        if (large) BinaryPrimitives.WriteUInt64BigEndian(_buffer.AsSpan(start + 8), (ulong)size);
        else BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(start), (uint)size);
    }

    public void FullBegin(string type, int version, int flags)
    {
        Begin(type);
        U8(version);
        U24(flags);
    }

    public void Leaf(string type, ReadOnlySpan<byte> payload)
    {
        Begin(type);
        Bytes(payload);
        End();
    }

    public void U8(long v) { Check(v, 0, 0xFF); Reserve(1)[0] = (byte)v; }
    public void I8(long v) { Check(v, sbyte.MinValue, sbyte.MaxValue); Reserve(1)[0] = (byte)(sbyte)v; }
    public void U16(long v) { Check(v, 0, 0xFFFF); BinaryPrimitives.WriteUInt16BigEndian(Reserve(2), (ushort)v); }
    public void I16(long v) { Check(v, short.MinValue, short.MaxValue); BinaryPrimitives.WriteInt16BigEndian(Reserve(2), (short)v); }

    public void U24(long v)
    {
        Check(v, 0, 0xFFFFFF);
        var span = Reserve(3);
        span[0] = (byte)(v >> 16);
        span[1] = (byte)(v >> 8);
        span[2] = (byte)v;
    }

    public void U32(long v) { Check(v, 0, uint.MaxValue); BinaryPrimitives.WriteUInt32BigEndian(Reserve(4), (uint)v); }
    public void I32(long v) { Check(v, int.MinValue, int.MaxValue); BinaryPrimitives.WriteInt32BigEndian(Reserve(4), (int)v); }
    public void U64(long v) { Check(v, 0, long.MaxValue); BinaryPrimitives.WriteUInt64BigEndian(Reserve(8), (ulong)v); }
    public void U64(ulong v) => BinaryPrimitives.WriteUInt64BigEndian(Reserve(8), v);
    public void I64(long v) => BinaryPrimitives.WriteInt64BigEndian(Reserve(8), v);

    public void FourCc(string type)
    {
        CheckType(type);
        Encoding.Latin1.GetBytes(type, Reserve(4));
    }

    public void Bytes(ReadOnlySpan<byte> bytes) => bytes.CopyTo(Reserve(bytes.Length));

    public void Zeros(int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count), count, "negative size");
        Reserve(count).Clear();
    }

    private static void CheckType(string type)
    {
        if (type.Length != 4 || type.Any(c => c > 0xFF)) throw new ArgumentException($"'{type}' is not a four-character code");
    }

    private static void Check(long v, long min, long max)
    {
        if (v < min || v > max) throw new ArgumentOutOfRangeException(nameof(v), v, $"value out of range {min}..{max}");
    }

    private Span<byte> Reserve(int count)
    {
        if (_length + count > _buffer.Length) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + count));
        var span = _buffer.AsSpan(_length, count);
        _length += count;
        return span;
    }
}

/// <summary>Deterministic sample payloads: SplitMix64 seeded per (seed, track, sample), so changing one sample never changes another.</summary>
internal static class Mp4Payload
{
    public static byte[] Random(ulong seed, int track, int sample, int size)
    {
        var bytes = new byte[size];
        var state = Mix(seed, track, sample);
        for (var i = 0; i < size; i++) bytes[i] = (byte)Next(ref state);
        return bytes;
    }

    /// <summary>Length-prefixed NAL units with non-zero payload bytes; the NAL header byte is 0x65 (IDR slice) for sync samples and 0x41 otherwise.</summary>
    public static byte[] AvcNals(ulong seed, int track, int sample, int[] nalSizes, int lengthSize, bool sync)
    {
        var state = Mix(seed, track, sample);
        var w = new BoxWriter();
        foreach (var nal in nalSizes)
        {
            if (nal < 1) throw new ArgumentException("a NAL unit needs at least its header byte");
            if (lengthSize < 4 && nal >= 1L << (8 * lengthSize)) throw new ArgumentException($"NAL of {nal} bytes does not fit a {lengthSize}-byte length");
            for (var i = lengthSize - 1; i >= 0; i--) w.U8((nal >> (8 * i)) & 0xFF);
            w.U8(sync ? 0x65 : 0x41);
            for (var i = 1; i < nal; i++) w.U8(1 + (long)(Next(ref state) % 255));
        }

        return w.ToArray();
    }

    /// <summary>Splits a total sample size into NAL sizes (header byte included) so that prefixes plus NALs sum to the total.</summary>
    public static int[] SplitNals(int totalSize, int nalCount, int lengthSize)
    {
        var payload = totalSize - nalCount * lengthSize;
        if (nalCount < 1 || payload < nalCount) throw new ArgumentException($"sample size {totalSize} is too small for {nalCount} NAL unit(s) with {lengthSize}-byte lengths");
        var sizes = new int[nalCount];
        for (var i = 0; i < nalCount; i++) sizes[i] = payload / nalCount + (i < payload % nalCount ? 1 : 0);
        return sizes;
    }

    private static ulong Mix(ulong seed, int track, int sample) =>
        unchecked(seed * 0x9E3779B97F4A7C15UL + (ulong)track * 0xBF58476D1CE4E5B9UL + (ulong)sample * 0x94D049BB133111EBUL + 0x2545F4914F6CDD1DUL);

    private static ulong Next(ref ulong state)
    {
        unchecked
        {
            state += 0x9E3779B97F4A7C15UL;
            var z = state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }
}

/// <summary>
/// Programmable MP4 writer: turns an <see cref="Mp4Spec"/> into bytes plus an <see cref="Mp4Layout"/> that records the exact offset of every
/// box and sample. Output is deterministic (same spec, same bytes). Invalid specs throw <see cref="ArgumentException"/>.
/// </summary>
internal static class Mp4Builder
{
    /// <summary>Progressive file, or the complete fragmented file (ftyp, moov with mvex, all moof/mdat pairs) when the spec has fragments.</summary>
    public static BuiltMp4 Build(Mp4Spec spec) => new BuildContext(spec).BuildFile();

    /// <summary>Fragmented spec only: the init segment (ftyp + moov with mvex and empty sample tables).</summary>
    public static BuiltMp4 BuildInit(Mp4Spec spec) => new BuildContext(spec).BuildFragmented(FragmentOutput.Init, 0);

    /// <summary>Fragmented spec only: one media segment (styp + moof + mdat, no ftyp/moov); fragment is 0-based.</summary>
    public static BuiltMp4 BuildSegment(Mp4Spec spec, int fragment) => new BuildContext(spec).BuildFragmented(FragmentOutput.Segment, fragment);

    private enum FragmentOutput { File, Init, Segment }

    private sealed class SampleInfo
    {
        public int Size;
        public uint Duration;
        public long Dts;
        public long Cts;
        public bool Sync;
        public int Entry;
        public byte[] Data = [];
        public byte? Sdtp;
    }

    private readonly record struct ChunkInfo(int First, int Count, int Entry);

    private sealed class TrackPlan(Mp4TrackSpec spec, int index, uint id)
    {
        public Mp4TrackSpec Spec { get; } = spec;
        public int Index { get; } = index;
        public uint Id { get; } = id;
        public List<SampleInfo> Samples { get; } = [];
        public List<ChunkInfo> Chunks { get; } = [];
        public long MediaDuration { get; set; }

        public TrackPlan AsEmpty() => new(Spec, Index, Id);
    }

    private sealed class BuildContext
    {
        private readonly Mp4Spec _spec;
        private readonly List<TrackPlan> _tracks = [];

        public BuildContext(Mp4Spec spec)
        {
            _spec = spec;
            Validate();
            for (var ti = 0; ti < spec.Tracks.Count; ti++) _tracks.Add(PlanTrack(spec.Tracks[ti], ti));
            if (spec.Fragments is null)
            {
                var groups = spec.MdatChunkCounts;
                var totalChunks = _tracks.Sum(t => t.Chunks.Count);
                if (groups is not null && groups.Sum() != totalChunks) throw new ArgumentException($"MdatChunkCounts sums to {groups.Sum()} but there are {totalChunks} chunks");
            }
        }

        private void Validate()
        {
            if (_spec.Brand is { } brand && brand.Length != 4) throw new ArgumentException("brand must be four characters");
            if (_spec.Mdats < 1) throw new ArgumentException("Mdats must be at least 1");
            if (_spec.MdatChunkCounts is { } counts && (counts.Length != _spec.Mdats || counts.Any(c => c < 0))) throw new ArgumentException("MdatChunkCounts must have one non-negative entry per mdat");
            foreach (var (name, size) in new[] { ("FreePadding", _spec.FreePadding), ("FreeBetweenMdats", _spec.FreeBetweenMdats), ("FreeAtEnd", _spec.FreeAtEnd) })
            {
                if (size != 0 && size < 8) throw new ArgumentException($"{name} must be 0 or at least 8 bytes");
            }

            if (_spec.FreeType.Length != 4) throw new ArgumentException("FreeType must be four characters");
            if (_spec.Fragments is { SamplesPerFragment: < 1 }) throw new ArgumentException("SamplesPerFragment must be at least 1");
        }

        private TrackPlan PlanTrack(Mp4TrackSpec spec, int index)
        {
            if (spec.Handler.Length != 4) throw new ArgumentException("handler must be four characters");
            if (spec.SamplesPerChunk < 1) throw new ArgumentException("SamplesPerChunk must be at least 1");
            var rawStsd = spec.Raw.ContainsKey("stsd") || spec.Raw.ContainsKey("mdia/minf/stbl/stsd");
            if (spec.Entries.Count == 0 && !rawStsd) throw new ArgumentException($"track {index} has no sample entry");
            var plan = new TrackPlan(spec, index, spec.TrackId ?? (uint)(index + 1));
            var lengthSize = spec.Entries.OfType<Mp4AvcEntry>().FirstOrDefault()?.LengthSize ?? 4;
            long dts = 0;
            for (var si = 0; si < spec.Samples.Count; si++)
            {
                var s = spec.Samples[si];
                if (s.Size < 0) throw new ArgumentException($"track {index} sample {si}: negative size");
                if (s.EntryIndex < 1 || (!rawStsd && s.EntryIndex > spec.Entries.Count)) throw new ArgumentException($"track {index} sample {si}: entry index {s.EntryIndex} out of range");
                var data = s.Data ?? spec.Payload switch
                {
                    Mp4PayloadKind.AvcNal => Mp4Payload.AvcNals(_spec.Seed, index, si, s.NalSizes ?? Mp4Payload.SplitNals(s.Size, Math.Max(1, spec.NalsPerSample), lengthSize), lengthSize, s.IsSync),
                    Mp4PayloadKind.Text => TextSample(si),
                    _ => Mp4Payload.Random(_spec.Seed, index, si, s.Size),
                };
                plan.Samples.Add(new SampleInfo
                {
                    Size = data.Length,
                    Duration = s.Duration,
                    Dts = dts,
                    Cts = dts + s.CompositionOffset,
                    Sync = s.IsSync,
                    Entry = s.EntryIndex,
                    Data = data,
                    Sdtp = s.Sdtp,
                });
                dts += s.Duration;
            }

            plan.MediaDuration = dts;
            var first = 0;
            var chunkNo = 0;
            while (first < plan.Samples.Count)
            {
                var limit = spec.ChunkSizes is { Length: > 0 } sizes ? sizes[Math.Min(chunkNo, sizes.Length - 1)] : spec.SamplesPerChunk;
                if (limit < 1) throw new ArgumentException("chunk sizes must be at least 1");
                var count = 1;
                while (count < limit && first + count < plan.Samples.Count && plan.Samples[first + count].Entry == plan.Samples[first].Entry) count++;
                plan.Chunks.Add(new ChunkInfo(first, count, plan.Samples[first].Entry));
                first += count;
                chunkNo++;
            }

            return plan;
        }

        private static byte[] TextSample(int index)
        {
            var text = Encoding.UTF8.GetBytes($"Caption {index + 1}");
            var bytes = new byte[2 + text.Length];
            BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)text.Length);
            text.CopyTo(bytes, 2);
            return bytes;
        }

        public BuiltMp4 BuildFile() => _spec.Fragments is null ? BuildProgressive() : BuildFragmented(FragmentOutput.File, 0);

        private BuiltMp4 Finish(BoxWriter w, List<SampleLayout> samples)
        {
            var bytes = w.ToArray();
            var ordered = samples.OrderBy(s => s.Track).ThenBy(s => s.Index).ToArray();
            return new BuiltMp4(bytes, new Mp4Layout(bytes.Length, _tracks.Count, Mp4Layout.WithPaths(w.Boxes), ordered));
        }

        // ---- progressive layout ----

        private List<(int Track, int Chunk)> Placement()
        {
            var total = _tracks.Sum(t => t.Chunks.Count);
            if (_spec.ChunkOrder is { } order)
            {
                var seen = new HashSet<(int, int)>(order);
                if (order.Count != total || seen.Count != total || order.Any(o => o.Track < 0 || o.Track >= _tracks.Count || o.Chunk < 0 || o.Chunk >= _tracks[o.Track].Chunks.Count))
                {
                    throw new ArgumentException("ChunkOrder must list every (track, chunk) exactly once");
                }

                return order;
            }

            var list = new List<(int, int)>();
            if (_spec.Interleave == Mp4Interleave.Sequential)
            {
                for (var t = 0; t < _tracks.Count; t++)
                {
                    for (var c = 0; c < _tracks[t].Chunks.Count; c++) list.Add((t, c));
                }
            }
            else
            {
                var rounds = _tracks.Count == 0 ? 0 : _tracks.Max(t => t.Chunks.Count);
                for (var r = 0; r < rounds; r++)
                {
                    for (var t = 0; t < _tracks.Count; t++)
                    {
                        if (r < _tracks[t].Chunks.Count) list.Add((t, r));
                    }
                }
            }

            return list;
        }

        private int[] MdatGroups(int chunkCount)
        {
            if (_spec.MdatChunkCounts is { } explicitCounts) return explicitCounts;
            var groups = new int[_spec.Mdats];
            for (var g = 0; g < groups.Length; g++) groups[g] = chunkCount / groups.Length + (g < chunkCount % groups.Length ? 1 : 0);
            return groups;
        }

        private long ChunkBytes(int track, int chunk)
        {
            var plan = _tracks[track];
            var c = plan.Chunks[chunk];
            long sum = 0;
            for (var i = c.First; i < c.First + c.Count; i++) sum += plan.Samples[i].Size;
            return sum;
        }

        private BuiltMp4 BuildProgressive()
        {
            var w = new BoxWriter();
            var samples = new List<SampleLayout>();
            WriteFtyp(w);
            if (_spec.FreePadding > 0) WriteFree(w, _spec.FreePadding);

            var placements = Placement();
            var groups = MdatGroups(placements.Count);
            var moovStart = w.Position;
            long moovSize = 0;
            if (_spec.MoovFirst)
            {
                var scratch = new BoxWriter(moovStart);
                WriteMoov(scratch, _tracks.Select(t => new long[t.Chunks.Count]).ToArray(), false);
                moovSize = scratch.Length;
            }

            var offsets = _tracks.Select(t => new long[t.Chunks.Count]).ToArray();
            var pos = moovStart + moovSize;
            var next = 0;
            for (var g = 0; g < groups.Length; g++)
            {
                if (g > 0 && _spec.FreeBetweenMdats > 0) pos += _spec.FreeBetweenMdats;
                if (_spec.Wide) pos += 8;
                pos += _spec.LargeMdatHeader ? 16 : 8;
                for (var k = 0; k < groups[g]; k++)
                {
                    var (t, c) = placements[next++];
                    offsets[t][c] = pos;
                    pos += ChunkBytes(t, c);
                }
            }

            if (_spec.MoovFirst)
            {
                WriteMoov(w, offsets, false);
                if (w.Position != moovStart + moovSize) throw new InvalidOperationException("moov size changed between layout passes");
            }

            next = 0;
            for (var g = 0; g < groups.Length; g++)
            {
                if (g > 0 && _spec.FreeBetweenMdats > 0) WriteFree(w, _spec.FreeBetweenMdats);
                if (_spec.Wide) w.Leaf("wide", []);
                w.Begin("mdat", _spec.LargeMdatHeader);
                for (var k = 0; k < groups[g]; k++)
                {
                    var (t, c) = placements[next++];
                    if (w.Position != offsets[t][c]) throw new InvalidOperationException("chunk offset mismatch");
                    var chunk = _tracks[t].Chunks[c];
                    for (var i = chunk.First; i < chunk.First + chunk.Count; i++)
                    {
                        var s = _tracks[t].Samples[i];
                        samples.Add(new SampleLayout(t, i, w.Position, s.Size, s.Dts, s.Cts, s.Duration, s.Sync, c, s.Entry));
                        w.Bytes(s.Data);
                    }
                }

                w.End();
            }

            if (!_spec.MoovFirst) WriteMoov(w, offsets, false);
            if (_spec.FreeAtEnd > 0) WriteFree(w, _spec.FreeAtEnd);
            return Finish(w, samples);
        }

        // ---- fragmented layout ----

        public BuiltMp4 BuildFragmented(FragmentOutput output, int fragment)
        {
            var f = _spec.Fragments ?? throw new ArgumentException("the spec has no Fragments");
            var count = _tracks.Count == 0 ? 0 : _tracks.Max(t => (t.Samples.Count + f.SamplesPerFragment - 1) / f.SamplesPerFragment);
            if (output == FragmentOutput.Segment && (fragment < 0 || fragment >= count)) throw new ArgumentOutOfRangeException(nameof(fragment), fragment, $"the spec has {count} fragment(s)");
            var w = new BoxWriter();
            var samples = new List<SampleLayout>();
            if (output != FragmentOutput.Segment)
            {
                WriteFtyp(w);
                WriteMoov(w, null, true);
            }

            if (output != FragmentOutput.Init)
            {
                var from = output == FragmentOutput.Segment ? fragment : 0;
                var to = output == FragmentOutput.Segment ? fragment : count - 1;
                for (var fi = from; fi <= to; fi++) WriteFragment(w, f, fi, output == FragmentOutput.Segment || f.Cmaf, samples);
            }

            return Finish(w, samples);
        }

        private void WriteFragment(BoxWriter w, Mp4FragmentSpec f, int fi, bool styp, List<SampleLayout> samples)
        {
            if (styp)
            {
                w.Begin("styp");
                w.FourCc(f.StypBrand);
                w.U32(0);
                foreach (var brand in f.StypCompatibleBrands) w.FourCc(brand);
                w.End();
            }

            var parts = new List<(TrackPlan Track, int From, int To)>();
            foreach (var t in _tracks)
            {
                var from = fi * f.SamplesPerFragment;
                if (from < t.Samples.Count) parts.Add((t, from, Math.Min(t.Samples.Count, from + f.SamplesPerFragment)));
            }

            var moofStart = w.Position;
            var scratch = new BoxWriter(moofStart);
            WriteMoof(scratch, f, fi, parts, null);
            var offsets = new long[parts.Count];
            var relative = scratch.Length + 8L;
            for (var p = 0; p < parts.Count; p++)
            {
                offsets[p] = relative;
                for (var i = parts[p].From; i < parts[p].To; i++) relative += parts[p].Track.Samples[i].Size;
            }

            WriteMoof(w, f, fi, parts, offsets);
            w.Begin("mdat");
            foreach (var (track, from, to) in parts)
            {
                for (var i = from; i < to; i++)
                {
                    var s = track.Samples[i];
                    samples.Add(new SampleLayout(track.Index, i, w.Position, s.Size, s.Dts, s.Cts, s.Duration, s.Sync, fi, s.Entry));
                    w.Bytes(s.Data);
                }
            }

            w.End();
        }

        private static void WriteMoof(BoxWriter w, Mp4FragmentSpec f, int fi, List<(TrackPlan Track, int From, int To)> parts, long[]? dataOffsets)
        {
            w.Begin("moof");
            w.FullBegin("mfhd", 0, 0);
            w.U32(fi + 1);
            w.End();
            for (var p = 0; p < parts.Count; p++)
            {
                var (track, from, to) = parts[p];
                var run = track.Samples.GetRange(from, to - from);
                var first = run[0];
                var entryFlag = first.Entry != 1 ? 0x02 : 0;
                w.Begin("traf");
                w.FullBegin("tfhd", 0, 0x020000 | entryFlag);
                w.U32(track.Id);
                if (entryFlag != 0) w.U32(first.Entry);
                w.End();
                w.FullBegin("tfdt", f.TfdtVersion1 ? 1 : 0, 0);
                if (f.TfdtVersion1) w.U64(first.Dts);
                else w.U32(first.Dts);
                w.End();
                var anyCts = run.Any(s => s.Cts != s.Dts);
                var negative = run.Any(s => s.Cts < s.Dts);
                w.FullBegin("trun", negative ? 1 : 0, 0x000001 | 0x000100 | 0x000200 | 0x000400 | (anyCts ? 0x000800 : 0));
                w.U32(run.Count);
                w.I32(dataOffsets?[p] ?? 0);
                foreach (var s in run)
                {
                    w.U32(s.Duration);
                    w.U32(s.Size);
                    w.U32(s.Sync ? 0x02000000 : 0x01010000);
                    if (anyCts) w.I32(s.Cts - s.Dts);
                }

                w.End();
                w.End();
            }

            w.End();
        }

        // ---- top level boxes ----

        private void WriteFtyp(BoxWriter w)
        {
            var brand = _spec.Brand ?? (_spec.QuickTime ? "qt  " : "isom");
            var minor = _spec.MinorVersion ?? (_spec.QuickTime ? 0x200u : 512u);
            List<string> compatible = _spec.CompatibleBrands
                ?? (_spec.QuickTime ? ["qt  "] : brand == "isom" ? ["isom", "iso2", "avc1", "mp41"] : [brand, "isom"]);
            w.Begin("ftyp");
            w.FourCc(brand);
            w.U32(minor);
            foreach (var c in compatible) w.FourCc(c);
            w.End();
        }

        private void WriteFree(BoxWriter w, int totalSize)
        {
            w.Begin(_spec.FreeType);
            w.Zeros(totalSize - 8);
            w.End();
        }

        private void WriteMoov(BoxWriter w, long[][]? offsets, bool init)
        {
            w.Begin("moov");
            if (!TryRaw(_spec.Raw, "mvhd", "mvhd", w)) WriteMvhd(w, init);
            for (var t = 0; t < _tracks.Count; t++) WriteTrak(w, _tracks[t], offsets?[t] ?? [], init);
            if (init)
            {
                w.Begin("mvex");
                if (_spec.Fragments?.MehdDuration is { } mehd)
                {
                    w.FullBegin("mehd", mehd > uint.MaxValue ? 1 : 0, 0);
                    if (mehd > uint.MaxValue) w.U64(mehd);
                    else w.U32(mehd);
                    w.End();
                }

                foreach (var track in _tracks)
                {
                    w.FullBegin("trex", 0, 0);
                    w.U32(track.Id);
                    w.U32(1);
                    w.U32(0);
                    w.U32(0);
                    w.U32(0);
                    w.End();
                }

                w.End();
            }

            if (_spec.Udta is { } items)
            {
                w.Begin("udta");
                foreach (var item in items) w.Leaf(item.Type, item.Payload);
                if (_spec.UdtaTerminator) w.U32(0);
                w.End();
            }

            w.End();
        }

        private long TrackMovieDuration(TrackPlan t)
        {
            if (t.Spec.TrackDuration is { } explicitDuration) return explicitDuration;
            if (t.Spec.Edits is { } edits) return edits.Sum(e => e.SegmentDuration);
            return t.Spec.Timescale == 0 ? 0 : t.MediaDuration * _spec.Movie.Timescale / t.Spec.Timescale;
        }

        private void WriteMvhd(BoxWriter w, bool init)
        {
            var m = _spec.Movie;
            var duration = m.Duration ?? (init || _tracks.Count == 0 ? 0 : _tracks.Max(TrackMovieDuration));
            var version = m.Version ?? (duration > uint.MaxValue || m.CreationTime > uint.MaxValue || m.ModificationTime > uint.MaxValue ? 1 : 0);
            w.FullBegin("mvhd", version, 0);
            if (version == 1)
            {
                w.U64(m.CreationTime);
                w.U64(m.ModificationTime);
                w.U32(m.Timescale);
                w.U64(duration);
            }
            else
            {
                w.U32(m.CreationTime);
                w.U32(m.ModificationTime);
                w.U32(m.Timescale);
                w.U32(duration);
            }

            w.U32(m.Rate);
            w.U16(m.Volume);
            w.Zeros(10);
            foreach (var v in m.Matrix) w.I32(v);
            w.Zeros(24);
            w.U32(m.NextTrackId ?? (_tracks.Count == 0 ? 1 : _tracks.Max(t => t.Id) + 1));
            w.End();
        }

        private void WriteTrak(BoxWriter w, TrackPlan full, long[] chunkOffsets, bool init)
        {
            var s = full.Spec;
            var t = init ? full.AsEmpty() : full;
            w.Begin("trak");
            if (!TryRaw(s.Raw, "tkhd", "tkhd", w)) WriteTkhd(w, full, init);
            if (s.Edits is not null || s.Raw.ContainsKey("elst") || s.Raw.ContainsKey("edts/elst")) WriteEdts(w, s);
            w.Begin("mdia");
            if (!TryRaw(s.Raw, "mdia/mdhd", "mdhd", w)) WriteMdhd(w, full, init);
            if (!TryRaw(s.Raw, "mdia/hdlr", "hdlr", w)) WriteHdlr(w, _spec.QuickTime ? "mhlr" : null, s.Handler, s.HandlerName ?? DefaultHandlerName(s.Handler));
            w.Begin("minf");
            WriteMediaHeader(w, s.Handler);
            if (_spec.QuickTime && !TryRaw(s.Raw, "mdia/minf/hdlr", "hdlr", w)) WriteHdlr(w, "dhlr", "url ", "DataHandler");
            if (!TryRaw(s.Raw, "mdia/minf/dinf", "dinf", w)) WriteDinf(w, s);
            WriteStbl(w, t, chunkOffsets);
            w.End();
            w.End();
            w.End();
        }

        private static string DefaultHandlerName(string handler) => handler switch
        {
            "vide" => "VideoHandler",
            "soun" => "SoundHandler",
            "sbtl" => "SubtitleHandler",
            "tmcd" => "TimeCodeHandler",
            _ => "DataHandler",
        };

        private void WriteTkhd(BoxWriter w, TrackPlan t, bool init)
        {
            var s = t.Spec;
            var duration = init ? s.TrackDuration ?? 0 : TrackMovieDuration(t);
            var version = s.TkhdVersion ?? (duration > uint.MaxValue ? 1 : 0);
            w.FullBegin("tkhd", version, s.TkhdFlags);
            if (version == 1)
            {
                w.U64(0L);
                w.U64(0L);
                w.U32(t.Id);
                w.U32(0);
                w.U64(duration);
            }
            else
            {
                w.U32(0);
                w.U32(0);
                w.U32(t.Id);
                w.U32(0);
                w.U32(duration);
            }

            w.Zeros(8);
            w.I16(s.Layer);
            w.I16(s.AlternateGroup);
            w.I16(s.Volume ?? (s.Handler == "soun" ? 0x0100 : 0));
            w.U16(0);
            foreach (var v in s.Matrix) w.I32(v);
            var entry = s.Entries.FirstOrDefault();
            w.U32(s.WidthFixed ?? (uint)((entry?.Width ?? 0) << 16));
            w.U32(s.HeightFixed ?? (uint)((entry?.Height ?? 0) << 16));
            w.End();
        }

        private static void WriteEdts(BoxWriter w, Mp4TrackSpec s)
        {
            w.Begin("edts");
            if (!TryRaw(s.Raw, "edts/elst", "elst", w))
            {
                var edits = s.Edits ?? [];
                var version = s.ElstVersion ?? (edits.Any(e => e.SegmentDuration > uint.MaxValue || e.MediaTime > int.MaxValue || e.MediaTime < int.MinValue) ? 1 : 0);
                w.FullBegin("elst", version, 0);
                w.U32(edits.Count);
                foreach (var e in edits)
                {
                    if (version == 1)
                    {
                        w.U64(e.SegmentDuration);
                        w.I64(e.MediaTime);
                    }
                    else
                    {
                        w.U32(e.SegmentDuration);
                        w.I32(e.MediaTime);
                    }

                    w.I16(e.MediaRateInteger);
                    w.I16(e.MediaRateFraction);
                }

                w.End();
            }

            w.End();
        }

        private static void WriteMdhd(BoxWriter w, TrackPlan t, bool init)
        {
            var s = t.Spec;
            var duration = s.MediaDuration ?? (init ? 0 : t.MediaDuration);
            var version = s.MdhdVersion ?? (duration > uint.MaxValue ? 1 : 0);
            w.FullBegin("mdhd", version, 0);
            if (version == 1)
            {
                w.U64(0L);
                w.U64(0L);
                w.U32(s.Timescale);
                w.U64(duration);
            }
            else
            {
                w.U32(0);
                w.U32(0);
                w.U32(s.Timescale);
                w.U32(duration);
            }

            w.U16(s.Language);
            w.U16(0);
            w.End();
        }

        private void WriteHdlr(BoxWriter w, string? componentType, string handler, string name)
        {
            w.FullBegin("hdlr", 0, 0);
            if (componentType is null) w.U32(0);
            else w.FourCc(componentType);
            w.FourCc(handler);
            w.Zeros(12);
            var text = Encoding.Latin1.GetBytes(name);
            if (_spec.QuickTime)
            {
                w.U8(text.Length);
                w.Bytes(text);
            }
            else
            {
                w.Bytes(text);
                w.U8(0);
            }

            w.End();
        }

        private static void WriteMediaHeader(BoxWriter w, string handler)
        {
            switch (handler)
            {
                case "vide":
                    w.FullBegin("vmhd", 0, 1);
                    w.Zeros(8);
                    w.End();
                    break;
                case "soun":
                    w.FullBegin("smhd", 0, 0);
                    w.Zeros(4);
                    w.End();
                    break;
                case "tmcd":
                    w.Begin("gmhd");
                    w.FullBegin("gmin", 0, 0);
                    w.U16(0x0040);
                    w.U16(0x8000);
                    w.U16(0x8000);
                    w.U16(0x8000);
                    w.Zeros(4);
                    w.End();
                    w.Begin("text");
                    foreach (var m in new uint[] { 0x00010000, 0, 0, 0, 0x00010000, 0, 0, 0, 0x40000000 }) w.U32(m);
                    w.End();
                    w.Begin("tmcd");
                    w.FullBegin("tcmi", 0, 0);
                    w.Zeros(2);          // text font
                    w.Zeros(2);          // text face
                    w.U16(12);           // text size
                    w.Zeros(2);          // reserved
                    w.Zeros(6);          // text colour
                    w.Bytes([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]); // background colour
                    var font = "Lucida Grande"u8;
                    w.U8(font.Length);
                    w.Bytes(font);
                    w.End();
                    w.End();
                    w.End();
                    break;
                default:
                    w.FullBegin("nmhd", 0, 0);
                    w.End();
                    break;
            }
        }

        private static void WriteDinf(BoxWriter w, Mp4TrackSpec s)
        {
            w.Begin("dinf");
            if (!TryRaw(s.Raw, "mdia/minf/dinf/dref", "dref", w))
            {
                w.FullBegin("dref", 0, 0);
                w.U32(s.Dref.Count);
                foreach (var e in s.Dref)
                {
                    w.FullBegin(e.Type, 0, e.Flags);
                    if (e.Location.Length > 0)
                    {
                        w.Bytes(Encoding.UTF8.GetBytes(e.Location));
                        w.U8(0);
                    }

                    w.End();
                }

                w.End();
            }

            w.End();
        }

        // ---- sample tables ----

        private static void WriteStbl(BoxWriter w, TrackPlan t, long[] chunkOffsets)
        {
            var s = t.Spec;
            w.Begin("stbl");
            if (!TryRaw(s.Raw, "mdia/minf/stbl/stsd", "stsd", w)) WriteStsd(w, s);
            WriteStts(w, t);
            WriteStss(w, t);
            WriteCtts(w, t);
            WriteCslg(w, t);
            WriteSdtp(w, t);
            WriteStsc(w, t);
            WriteStsz(w, t);
            WriteChunkOffsets(w, t, chunkOffsets);
            w.End();
        }

        private static bool Raw(Mp4TrackSpec s, string type, BoxWriter w) => TryRaw(s.Raw, "mdia/minf/stbl/" + type, type, w);

        private static void WriteStsd(BoxWriter w, Mp4TrackSpec s)
        {
            w.FullBegin("stsd", 0, 0);
            w.U32(s.Entries.Count);
            foreach (var entry in s.Entries) entry.Write(w);
            w.End();
        }

        private static void WriteStts(BoxWriter w, TrackPlan t)
        {
            if (Raw(t.Spec, "stts", w)) return;
            var runs = t.Spec.Stts;
            if (runs is null)
            {
                runs = [];
                foreach (var s in t.Samples)
                {
                    if (runs.Count > 0 && runs[^1].Delta == s.Duration) runs[^1] = runs[^1] with { Count = runs[^1].Count + 1 };
                    else runs.Add(new Mp4SttsEntry(1, s.Duration));
                }
            }

            w.FullBegin("stts", 0, 0);
            w.U32(runs.Count);
            foreach (var r in runs)
            {
                w.U32(r.Count);
                w.U32(r.Delta);
            }

            w.End();
        }

        private static void WriteStss(BoxWriter w, TrackPlan t)
        {
            if (Raw(t.Spec, "stss", w)) return;
            var s = t.Spec;
            var write = s.StssMode switch
            {
                Mp4TableMode.Omit => false,
                Mp4TableMode.Force => true,
                _ => s.StssEntries is not null || t.Samples.Any(x => !x.Sync),
            };
            if (!write) return;
            var list = s.StssEntries ?? Enumerable.Range(0, t.Samples.Count).Where(i => t.Samples[i].Sync).Select(i => (uint)(i + 1)).ToList();
            w.FullBegin("stss", 0, 0);
            w.U32(list.Count);
            foreach (var n in list) w.U32(n);
            w.End();
        }

        private static void WriteCtts(BoxWriter w, TrackPlan t)
        {
            if (Raw(t.Spec, "ctts", w)) return;
            var s = t.Spec;
            var runs = s.Ctts;
            if (runs is null)
            {
                runs = [];
                foreach (var x in t.Samples)
                {
                    var offset = x.Cts - x.Dts;
                    if (runs.Count > 0 && runs[^1].Offset == offset) runs[^1] = runs[^1] with { Count = runs[^1].Count + 1 };
                    else runs.Add(new Mp4CttsEntry(1, offset));
                }
            }

            var write = s.CttsMode switch
            {
                Mp4TableMode.Omit => false,
                Mp4TableMode.Force => true,
                _ => s.Ctts is not null || runs.Any(r => r.Offset != 0),
            };
            if (!write) return;
            var version = s.CttsVersion ?? (runs.Any(r => r.Offset < 0) ? 1 : 0);
            w.FullBegin("ctts", version, 0);
            w.U32(runs.Count);
            foreach (var r in runs)
            {
                w.U32(r.Count);
                w.U32(r.Offset & 0xFFFFFFFFL);
            }

            w.End();
        }

        private static void WriteCslg(BoxWriter w, TrackPlan t)
        {
            var s = t.Spec;
            if (Raw(s, "cslg", w) || !(s.WriteCslg || s.CslgOverride is not null)) return;
            var v = s.CslgOverride;
            if (v is null)
            {
                if (t.Samples.Count == 0)
                {
                    v = new Mp4CslgValues(0, 0, 0, 0, 0);
                }
                else
                {
                    var least = t.Samples.Min(x => x.Cts - x.Dts);
                    var greatest = t.Samples.Max(x => x.Cts - x.Dts);
                    v = new Mp4CslgValues(Math.Max(0, -least), least, greatest, t.Samples.Min(x => x.Cts), t.Samples.Max(x => x.Cts + x.Duration));
                }
            }

            var all = new[] { v.Value.CompositionToDtsShift, v.Value.LeastDecodeToDisplayDelta, v.Value.GreatestDecodeToDisplayDelta, v.Value.CompositionStartTime, v.Value.CompositionEndTime };
            var version = s.CslgVersion ?? (all.Any(x => x is > int.MaxValue or < int.MinValue) ? 1 : 0);
            w.FullBegin("cslg", version, 0);
            foreach (var x in all)
            {
                if (version == 1) w.I64(x);
                else w.I32(x);
            }

            w.End();
        }

        private static void WriteSdtp(BoxWriter w, TrackPlan t)
        {
            var s = t.Spec;
            if (Raw(s, "sdtp", w) || !(s.WriteSdtp || s.SdtpEntries is not null)) return;
            w.FullBegin("sdtp", 0, 0);
            if (s.SdtpEntries is { } list)
            {
                foreach (var b in list) w.U8(b);
            }
            else
            {
                foreach (var x in t.Samples) w.U8(x.Sdtp ?? (x.Sync ? 0x20 : 0x10));
            }

            w.End();
        }

        private static void WriteStsc(BoxWriter w, TrackPlan t)
        {
            if (Raw(t.Spec, "stsc", w)) return;
            var runs = t.Spec.Stsc;
            if (runs is null)
            {
                runs = [];
                for (var c = 0; c < t.Chunks.Count; c++)
                {
                    var chunk = t.Chunks[c];
                    if (runs.Count == 0 || runs[^1].SamplesPerChunk != chunk.Count || runs[^1].DescriptionIndex != chunk.Entry)
                    {
                        runs.Add(new Mp4StscEntry((uint)(c + 1), (uint)chunk.Count, (uint)chunk.Entry));
                    }
                }
            }

            w.FullBegin("stsc", 0, 0);
            w.U32(runs.Count);
            foreach (var r in runs)
            {
                w.U32(r.FirstChunk);
                w.U32(r.SamplesPerChunk);
                w.U32(r.DescriptionIndex);
            }

            w.End();
        }

        private static void WriteStsz(BoxWriter w, TrackPlan t)
        {
            var s = t.Spec;
            if (Raw(s, "stsz", w) || Raw(s, "stz2", w)) return;
            if (s.StszSampleSize is not null || s.StszEntries is not null || s.StszSampleCount is not null)
            {
                var size = s.StszSampleSize ?? 0;
                var entries = s.StszEntries ?? (size == 0 ? t.Samples.Select(x => (uint)x.Size).ToList() : null);
                w.FullBegin("stsz", 0, 0);
                w.U32(size);
                w.U32(s.StszSampleCount ?? (uint)(entries?.Count ?? t.Samples.Count));
                if (size == 0 && entries is not null)
                {
                    foreach (var e in entries) w.U32(e);
                }

                w.End();
                return;
            }

            var sizes = t.Samples.Select(x => x.Size).ToList();
            switch (s.StszMode)
            {
                case Mp4StszMode.Stz2Bits4 or Mp4StszMode.Stz2Bits8 or Mp4StszMode.Stz2Bits16:
                    var bits = s.StszMode == Mp4StszMode.Stz2Bits4 ? 4 : s.StszMode == Mp4StszMode.Stz2Bits8 ? 8 : 16;
                    if (sizes.Any(x => x >= 1 << bits)) throw new ArgumentException($"a sample size does not fit {bits} bits");
                    w.FullBegin("stz2", 0, 0);
                    w.U24(0);
                    w.U8(bits);
                    w.U32(sizes.Count);
                    for (var i = 0; i < sizes.Count; i++)
                    {
                        switch (bits)
                        {
                            case 4:
                                w.U8((sizes[i] << 4) | (i + 1 < sizes.Count ? sizes[i + 1] : 0));
                                i++;
                                break;
                            case 8:
                                w.U8(sizes[i]);
                                break;
                            default:
                                w.U16(sizes[i]);
                                break;
                        }
                    }

                    w.End();
                    break;
                default:
                    var constant = s.StszMode == Mp4StszMode.Auto && sizes.All(x => x == (sizes.Count > 0 ? sizes[0] : 0));
                    w.FullBegin("stsz", 0, 0);
                    w.U32(constant && sizes.Count > 0 ? sizes[0] : 0);
                    w.U32(sizes.Count);
                    if (!constant)
                    {
                        foreach (var x in sizes) w.U32(x);
                    }

                    w.End();
                    break;
            }
        }

        private static void WriteChunkOffsets(BoxWriter w, TrackPlan t, long[] chunkOffsets)
        {
            var s = t.Spec;
            if (Raw(s, "stco", w) || Raw(s, "co64", w)) return;
            var list = s.ChunkOffsets ?? chunkOffsets.Select(o => (ulong)o).ToList();
            var needs64 = list.Any(o => o > uint.MaxValue);
            if (s.OffsetBox == Mp4ChunkOffsetMode.Stco && needs64) throw new ArgumentException("a chunk offset does not fit stco");
            var co64 = s.OffsetBox == Mp4ChunkOffsetMode.Co64 || needs64;
            w.FullBegin(co64 ? "co64" : "stco", 0, 0);
            w.U32(list.Count);
            foreach (var o in list)
            {
                if (co64) w.U64(o);
                else w.U32((long)o);
            }

            w.End();
        }

        private static bool TryRaw(Dictionary<string, byte[]?> raw, string key, string type, BoxWriter w)
        {
            if (!raw.TryGetValue(key, out var payload) && !raw.TryGetValue(type, out payload)) return false;
            if (payload is not null)
            {
                w.Begin(type);
                w.Bytes(payload);
                w.End();
            }

            return true;
        }
    }
}
