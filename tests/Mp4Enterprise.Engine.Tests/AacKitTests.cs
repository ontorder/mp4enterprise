using System.Buffers.Binary;
using System.Text;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Codecs.Aac;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>A track read from a test file the way the integrator's index stage would present it.</summary>
internal sealed record KitTrack(TrackInfo Info, long? FirstEditMediaTime);

/// <summary>The result of running the AAC analyzer over one track.</summary>
internal sealed class AacRunResult(TrackAnalysisOutcome outcome, FrozenFindings findings)
{
    public TrackAnalysisOutcome Outcome { get; } = outcome;
    public FrozenFindings Findings { get; } = findings;
    public ITrackAnalysis? Analysis => Outcome.Analysis;
    public AacTrackAnalysis Aac => (AacTrackAnalysis)Outcome.Analysis!;
    public IReadOnlyList<CoverageEntry> Coverage => Outcome.Coverage;
    public bool Reported(RuleInfo rule) => Findings.Hits.Any(h => h.Rule.Id == rule.Id);
    public long Count(RuleInfo rule) => Findings.Hits.Where(h => h.Rule.Id == rule.Id).Sum(h => h.Total);
    public Finding Finding(RuleInfo rule) => Findings.Items.First(f => f.RuleId == rule.Id);
    public long Worst => Findings.CountAtLeast(Severity.Warning);
    public string Fact(string name) => Analysis!.Facts.First(f => f.Name == name).Value;
    public AnalysisFact FactEntry(string name) => Analysis!.Facts.First(f => f.Name == name);
    public AnalysisFact? FactOrNull(string name) => Analysis!.Facts.FirstOrDefault(f => f.Name == name);
    public CoverageEntry CoverageOf(string reason) => Outcome.Coverage.Single(c => c.Reason == reason);
    public bool HasCoverage(string reason) => Coverage.Any(c => c.Reason == reason);
}

/// <summary>Reads tracks (sample entries and sample tables) from box bytes, and builds AAC streams from scratch, for the AAC tests.</summary>
internal static class AacKit
{
    // ----- reading real files -----

    public static List<KitTrack> LoadTracks(byte[] file)
    {
        using var source = new MemoryMediaSource(file);
        var tree = BoxScanner.Scan(source, AnalysisBudget.Unlimited(), new FindingSink()).Tree;
        var tracks = new List<KitTrack>();
        var moov = tree.FindChild(-1, "moov");
        if (moov < 0) return tracks;
        var trex = ReadTrexDefaults(file, tree, moov);

        var ordinal = 0;
        foreach (var trak in tree.FindChildren(moov, "trak"))
        {
            ordinal++;
            var mdia = Child(tree, trak, "mdia");
            var hdlr = Child(tree, mdia, "hdlr");
            var mdhd = Child(tree, mdia, "mdhd");
            var tkhd = Child(tree, trak, "tkhd");
            var stbl = Child(tree, Child(tree, mdia, "minf"), "stbl");
            if (mdhd < 0 || hdlr < 0 || tkhd < 0 || stbl < 0) continue;

            var handler = Encoding.Latin1.GetString(Payload(file, tree[hdlr]).Slice(8, 4));
            var mdhdPayload = Payload(file, tree[mdhd]);
            var timeScale = BinaryPrimitives.ReadUInt32BigEndian(mdhdPayload[(mdhdPayload[0] == 1 ? 20 : 12)..]);
            var tkhdPayload = Payload(file, tree[tkhd]);
            var trackId = BinaryPrimitives.ReadUInt32BigEndian(tkhdPayload[(tkhdPayload[0] == 1 ? 20 : 12)..]);

            var stsd = Child(tree, stbl, "stsd");
            var entries = stsd < 0 ? [] : ReadEntries(file, tree[stsd], handler == "soun");
            var index = tree.FindChild(moov, "mvex") >= 0 || Child(tree, stbl, "stsz") < 0 || SampleCount(file, tree, stbl) == 0
                ? BuildFragmentIndex(file, tree, trackId, timeScale, trex)
                : BuildClassicIndex(file, tree, stbl, timeScale);
            tracks.Add(new KitTrack(new TrackInfo(ordinal, trackId, handler, timeScale, index, entries), FirstEditMediaTime(file, tree, trak)));
        }
        return tracks;
    }

    public static KitTrack LoadAudio(string fixture) =>
        LoadTracks(TestFiles.FixtureBytes(fixture)).First(t => t.Info.HandlerType == "soun");

    private static int Child(BoxTree tree, int parent, string type) => parent < 0 ? -1 : tree.FindChild(parent, type);
    private static ReadOnlySpan<byte> Payload(byte[] file, BoxNode node) => file.AsSpan((int)node.PayloadOffset, (int)node.PayloadSize);

    private static long SampleCount(byte[] file, BoxTree tree, int stbl)
    {
        var stsz = Child(tree, stbl, "stsz");
        return stsz < 0 ? 0 : BinaryPrimitives.ReadUInt32BigEndian(Payload(file, tree[stsz])[8..]);
    }

    private static List<SampleEntryInfo> ReadEntries(byte[] file, BoxNode stsd, bool audio)
    {
        var payload = Payload(file, stsd);
        var entries = new List<SampleEntryInfo>();
        var count = (int)BinaryPrimitives.ReadUInt32BigEndian(payload[4..]);
        var position = 8;
        for (var n = 1; n <= count && position + 8 <= payload.Length; n++)
        {
            var size = (int)BinaryPrimitives.ReadUInt32BigEndian(payload[position..]);
            if (size < 8 || position + size > payload.Length) break;
            var type = Encoding.Latin1.GetString(payload.Slice(position + 4, 4));
            var offset = stsd.PayloadOffset + position;
            entries.Add(audio && size >= 36 ? ReadAudioEntry(payload.Slice(position, size), n, type, offset) : new SampleEntryInfo(n, type, offset, size, 0, 0, 0, 0, 0, []));
            position += size;
        }
        return entries;
    }

    private static SampleEntryInfo ReadAudioEntry(ReadOnlySpan<byte> entry, int description, string type, long offset)
    {
        var version = BinaryPrimitives.ReadUInt16BigEndian(entry[16..]);
        var channels = BinaryPrimitives.ReadUInt16BigEndian(entry[24..]);
        var sampleSize = BinaryPrimitives.ReadUInt16BigEndian(entry[26..]);
        var rate = BinaryPrimitives.ReadUInt32BigEndian(entry[32..]) >> 16;
        var start = 36 + (version == 1 ? 16 : version == 2 ? 36 : 0);
        var children = new List<ChildBoxInfo>();
        if (start <= entry.Length)
        {
            foreach (var box in new BoxEnumerator(entry[start..]))
            {
                var absolute = offset + start + box.Offset;
                children.Add(new ChildBoxInfo(box.Type, absolute, absolute + box.HeaderSize, box.DeclaredSize - box.HeaderSize, box.Payload.ToArray()));
            }
        }
        return new SampleEntryInfo(description, type, offset, entry.Length, 0, 0, channels, sampleSize, rate, children);
    }

    private static TrackIndex BuildClassicIndex(byte[] file, BoxTree tree, int stbl, uint timeScale)
    {
        var sizesNode = Payload(file, tree[Child(tree, stbl, "stsz")]);
        var fixedSize = BinaryPrimitives.ReadUInt32BigEndian(sizesNode[4..]);
        var sampleCount = (int)BinaryPrimitives.ReadUInt32BigEndian(sizesNode[8..]);
        var sizes = new uint[sampleCount];
        for (var i = 0; i < sampleCount; i++) sizes[i] = fixedSize != 0 ? fixedSize : BinaryPrimitives.ReadUInt32BigEndian(sizesNode[(12 + 4 * i)..]);

        var durations = new List<uint>(sampleCount);
        var stts = Payload(file, tree[Child(tree, stbl, "stts")]);
        for (var i = 0; i < BinaryPrimitives.ReadUInt32BigEndian(stts[4..]); i++)
        {
            var repeat = BinaryPrimitives.ReadUInt32BigEndian(stts[(8 + 8 * i)..]);
            var delta = BinaryPrimitives.ReadUInt32BigEndian(stts[(12 + 8 * i)..]);
            for (var k = 0; k < repeat; k++) durations.Add(delta);
        }

        var chunkOffsets = new List<long>();
        var co64 = Child(tree, stbl, "co64");
        var stco = Payload(file, tree[co64 >= 0 ? co64 : Child(tree, stbl, "stco")]);
        for (var i = 0; i < BinaryPrimitives.ReadUInt32BigEndian(stco[4..]); i++)
            chunkOffsets.Add(co64 >= 0 ? (long)BinaryPrimitives.ReadUInt64BigEndian(stco[(8 + 8 * i)..]) : BinaryPrimitives.ReadUInt32BigEndian(stco[(8 + 4 * i)..]));

        var runs = new List<(uint First, uint PerChunk, uint Description)>();
        var stsc = Payload(file, tree[Child(tree, stbl, "stsc")]);
        for (var i = 0; i < BinaryPrimitives.ReadUInt32BigEndian(stsc[4..]); i++)
            runs.Add((BinaryPrimitives.ReadUInt32BigEndian(stsc[(8 + 12 * i)..]), BinaryPrimitives.ReadUInt32BigEndian(stsc[(12 + 12 * i)..]), BinaryPrimitives.ReadUInt32BigEndian(stsc[(16 + 12 * i)..])));

        var index = new TrackIndex(timeScale, sampleCount);
        long dts = 0;
        var sample = 0;
        for (var chunk = 0; chunk < chunkOffsets.Count && sample < sampleCount; chunk++)
        {
            var run = runs.Last(r => r.First <= chunk + 1);
            var offset = chunkOffsets[chunk];
            for (var k = 0; k < run.PerChunk && sample < sampleCount; k++, sample++)
            {
                var duration = sample < durations.Count ? durations[sample] : 0u;
                index.TryAppend(offset, sizes[sample], dts, 0, duration, true, chunk, (ushort)run.Description);
                offset += sizes[sample];
                dts += duration;
            }
        }
        return index;
    }

    private readonly record struct TrexDefaults(uint TrackId, uint Description, uint Duration, uint Size);

    private static Dictionary<uint, TrexDefaults> ReadTrexDefaults(byte[] file, BoxTree tree, int moov)
    {
        var map = new Dictionary<uint, TrexDefaults>();
        var mvex = tree.FindChild(moov, "mvex");
        if (mvex < 0) return map;
        foreach (var trex in tree.FindChildren(mvex, "trex"))
        {
            var p = Payload(file, tree[trex]);
            var id = BinaryPrimitives.ReadUInt32BigEndian(p[4..]);
            map[id] = new TrexDefaults(id, BinaryPrimitives.ReadUInt32BigEndian(p[8..]), BinaryPrimitives.ReadUInt32BigEndian(p[12..]), BinaryPrimitives.ReadUInt32BigEndian(p[16..]));
        }
        return map;
    }

    private static TrackIndex BuildFragmentIndex(byte[] file, BoxTree tree, uint trackId, uint timeScale, Dictionary<uint, TrexDefaults> trex)
    {
        var samples = new List<(long Offset, uint Size, long Dts, uint Duration, ushort Description)>();
        var defaults = trex.GetValueOrDefault(trackId, new TrexDefaults(trackId, 1, 0, 0));
        long nextDts = 0;
        foreach (var moofIndex in tree.TopLevel().Where(i => tree[i].Type == "moof"))
        {
            var moof = tree[moofIndex];
            foreach (var traf in tree.FindChildren(moofIndex, "traf"))
            {
                var tfhd = Payload(file, tree[tree.FindChild(traf, "tfhd")]);
                var tfhdFlags = BinaryPrimitives.ReadUInt32BigEndian(tfhd) & 0xFFFFFF;
                if (BinaryPrimitives.ReadUInt32BigEndian(tfhd[4..]) != trackId) continue;
                var position = 8;
                var baseOffset = moof.Offset;
                if ((tfhdFlags & 1) != 0) { baseOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(tfhd[position..]); position += 8; }
                var description = defaults.Description;
                if ((tfhdFlags & 2) != 0) { description = BinaryPrimitives.ReadUInt32BigEndian(tfhd[position..]); position += 4; }
                var defaultDuration = defaults.Duration;
                if ((tfhdFlags & 8) != 0) { defaultDuration = BinaryPrimitives.ReadUInt32BigEndian(tfhd[position..]); position += 4; }
                var defaultSize = defaults.Size;
                if ((tfhdFlags & 0x10) != 0) defaultSize = BinaryPrimitives.ReadUInt32BigEndian(tfhd[position..]);

                var tfdt = tree.FindChild(traf, "tfdt");
                if (tfdt >= 0)
                {
                    var p = Payload(file, tree[tfdt]);
                    nextDts = p[0] == 1 ? (long)BinaryPrimitives.ReadUInt64BigEndian(p[4..]) : BinaryPrimitives.ReadUInt32BigEndian(p[4..]);
                }

                var cursor = baseOffset;
                foreach (var trunIndex in tree.FindChildren(traf, "trun"))
                {
                    var trun = Payload(file, tree[trunIndex]);
                    var flags = BinaryPrimitives.ReadUInt32BigEndian(trun) & 0xFFFFFF;
                    var count = BinaryPrimitives.ReadUInt32BigEndian(trun[4..]);
                    var at = 8;
                    if ((flags & 1) != 0) { cursor = baseOffset + BinaryPrimitives.ReadInt32BigEndian(trun[at..]); at += 4; }
                    if ((flags & 4) != 0) at += 4;
                    for (var i = 0; i < count; i++)
                    {
                        var duration = defaultDuration;
                        var size = defaultSize;
                        if ((flags & 0x100) != 0) { duration = BinaryPrimitives.ReadUInt32BigEndian(trun[at..]); at += 4; }
                        if ((flags & 0x200) != 0) { size = BinaryPrimitives.ReadUInt32BigEndian(trun[at..]); at += 4; }
                        if ((flags & 0x400) != 0) at += 4;
                        if ((flags & 0x800) != 0) at += 4;
                        samples.Add((cursor, size, nextDts, duration, (ushort)description));
                        cursor += size;
                        nextDts += duration;
                    }
                }
            }
        }
        var index = new TrackIndex(timeScale, samples.Count);
        for (var i = 0; i < samples.Count; i++)
            index.TryAppend(samples[i].Offset, samples[i].Size, samples[i].Dts, 0, samples[i].Duration, true, 0, samples[i].Description);
        return index;
    }

    private static long? FirstEditMediaTime(byte[] file, BoxTree tree, int trak)
    {
        var elst = Child(tree, Child(tree, trak, "edts"), "elst");
        if (elst < 0) return null;
        var p = Payload(file, tree[elst]);
        var version = p[0];
        var count = BinaryPrimitives.ReadUInt32BigEndian(p[4..]);
        var size = version == 1 ? 20 : 12;
        for (var i = 0; i < count && 8 + size * (i + 1) <= p.Length; i++)
        {
            var at = 8 + size * i;
            var mediaTime = version == 1 ? BinaryPrimitives.ReadInt64BigEndian(p[(at + 8)..]) : BinaryPrimitives.ReadInt32BigEndian(p[(at + 4)..]);
            if (mediaTime != -1) return mediaTime;
        }
        return null;
    }

    // ----- running the analyzer -----

    public static AacRunResult Analyze(KitTrack track, byte[] file, BitstreamMode mode = BitstreamMode.Light, AnalysisBudget? budget = null, long byteBudget = 1L << 40, bool withEdit = true)
    {
        using var source = new MemoryMediaSource(file);
        return Analyze(track.Info, source, mode, withEdit ? track.FirstEditMediaTime : null, budget, byteBudget);
    }

    public static AacRunResult Analyze(TrackInfo track, IMediaSource source, BitstreamMode mode = BitstreamMode.Light, long? firstEdit = null, AnalysisBudget? budget = null, long byteBudget = 1L << 40)
    {
        var sink = new FindingSink();
        var context = new TrackAnalysisContext(track, source, sink, budget ?? AnalysisBudget.Unlimited(), mode, byteBudget);
        var outcome = new AacAnalyzer().Analyze(context, firstEdit);
        return new AacRunResult(outcome, sink.Freeze());
    }

    // ----- building AAC streams -----

    /// <summary>Packs (value, bit count) fields MSB first and pads with zero bits to whole bytes.</summary>
    public static byte[] PackBits(params (long Value, int Count)[] fields)
    {
        var bits = new List<bool>();
        foreach (var (value, count) in fields)
            for (var i = count - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0);
        var data = new byte[(bits.Count + 7) / 8];
        for (var i = 0; i < bits.Count; i++)
            if (bits[i]) data[i / 8] |= (byte)(0x80 >> (i % 8));
        return data;
    }

    /// <summary>AudioSpecificConfig of AAC-LC at the given rate index and channel configuration (no extension).</summary>
    public static byte[] LcAsc(int rateIndex = 4, int channelConfig = 1, int audioObjectType = 2) =>
        PackBits((audioObjectType, 5), (rateIndex, 4), (channelConfig, 4), (0, 1), (0, 1), (0, 1));

    public static byte[] Descriptor(int tag, byte[] body, bool padded = true)
    {
        var length = padded
            ? new byte[] { (byte)(0x80 | ((body.Length >> 21) & 0x7F)), (byte)(0x80 | ((body.Length >> 14) & 0x7F)), (byte)(0x80 | ((body.Length >> 7) & 0x7F)), (byte)(body.Length & 0x7F) }
            : body.Length < 128 ? [(byte)body.Length] : [(byte)(0x80 | (body.Length >> 7)), (byte)(body.Length & 0x7F)];
        return BoxAacKit.Cat([(byte)tag], length, body);
    }

    /// <summary>The payload of an esds box (version, flags and the descriptor chain).</summary>
    public static byte[] EsdsPayload(int objectType = 0x40, byte[]? asc = null, uint bufferSize = 0, uint maxBitrate = 0, uint averageBitrate = 0, bool padded = true, int streamTypeByte = 0x15, bool slConfig = true)
    {
        var decoderSpecific = asc is null ? [] : Descriptor(5, asc, padded);
        var decoderConfig = Descriptor(4, BoxAacKit.Cat(
            [(byte)objectType, (byte)streamTypeByte],
            [(byte)(bufferSize >> 16), (byte)(bufferSize >> 8), (byte)bufferSize],
            BoxAacKit.Be32(maxBitrate, averageBitrate), decoderSpecific), padded);
        var sl = slConfig ? Descriptor(6, [2], padded) : [];
        var es = Descriptor(3, BoxAacKit.Cat(BoxAacKit.Be16(1), [0], decoderConfig, sl), padded);
        return BoxAacKit.Cat(BoxAacKit.FullBox(), es);
    }

    public static ChildBoxInfo Child(string type, byte[] payload, long offset) =>
        new(type, offset, offset + 8, payload.Length, payload);

    /// <summary>An mp4a sample entry whose esds is a direct child, or sits inside a QuickTime wave atom.</summary>
    public static SampleEntryInfo Entry(byte[]? esdsPayload, int channels = 1, uint rate = 44100, int description = 1, bool inWave = false, long offset = 5000, string type = "mp4a")
    {
        var children = new List<ChildBoxInfo>();
        var at = offset + 36;
        if (esdsPayload is not null)
        {
            if (inWave)
            {
                var wave = BoxAacKit.Cat(BoxAacKit.Box("frma", BoxAacKit.Ascii("mp4a")), BoxAacKit.Box("mp4a", BoxAacKit.Be32(0)), BoxAacKit.Box("esds", esdsPayload), new byte[8]);
                children.Add(Child("wave", wave, at));
            }
            else children.Add(Child("esds", esdsPayload, at));
        }
        return new SampleEntryInfo(description, type, offset, 36 + (esdsPayload?.Length ?? 0) + 16, 0, 0, channels, 16, rate, children);
    }

    /// <summary>A track of <paramref name="count"/> samples with the given sizes and durations, all stored back to back from offset 4096.</summary>
    public static TrackInfo Track(IReadOnlyList<SampleEntryInfo> entries, int count, Func<int, uint> size, Func<int, uint> duration, uint timeScale = 44100,
        Func<int, ushort>? description = null, int ordinal = 1)
    {
        var index = new TrackIndex(timeScale, count);
        long offset = 4096;
        long dts = 0;
        for (var i = 0; i < count; i++)
        {
            var s = size(i);
            var d = duration(i);
            index.TryAppend(offset, s, dts, 0, d, true, 0, description?.Invoke(i) ?? 1);
            offset += s;
            dts += d;
        }
        return new TrackInfo(ordinal, 1, "soun", timeScale, index, entries);
    }

    public static TrackInfo Track(SampleEntryInfo entry, int count, uint size = 100, uint duration = 1024, uint timeScale = 44100) =>
        Track([entry], count, _ => size, _ => duration, timeScale);

    /// <summary>A source of the given length that reads as zero bytes, for tracks whose sample contents do not matter.</summary>
    public sealed class ZeroSource(long length) : IMediaSource
    {
        public string Path => "zeros";
        public long Length => length;

        public int Read(long offset, Span<byte> destination)
        {
            if (offset < 0 || offset >= length) return 0;
            var count = (int)Math.Min(destination.Length, length - offset);
            destination[..count].Clear();
            return count;
        }

        public void Dispose() { }
    }
}
