using System.Buffers.Binary;
using System.Text;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>
/// The structural property each special fixture exists for, asserted on the committed bytes with the independent box walker and table
/// reader (no Engine code involved), so a regenerated fixture that silently lost its point fails here.
/// </summary>
public sealed class FixtureOracleSpecialTests
{
    [Fact]
    public void NegativeCtsUsesCttsVersion1WithNegativeOffsetsUnderAnIso4Brand()
    {
        var (file, layout) = Open("avc_negative_cts.mp4");
        Assert.Equal("iso4", Fourcc(file, layout.Box("ftyp").PayloadOffset));

        var video = Tracks(layout).Single(t => HandlerOf(file, layout, t) == "vide");
        var ctts = layout.Box(video.Path + "/mdia/minf/stbl/ctts");
        Assert.Equal(1, file[ctts.PayloadOffset]);
        var offsets = Enumerable.Range(0, (int)U32(file, ctts.PayloadOffset + 4)).Select(i => (int)U32(file, ctts.PayloadOffset + 8 + 8 * i + 4)).ToArray();
        Assert.Contains(offsets, offset => offset < 0);
        Assert.Contains(Mp4TableReader.Read(file).Where(s => s.Track == 0), s => s.Cts < s.Dts);
    }

    [Fact]
    public void NoEditListFixtureHasNoEdtsWhereTheStandardFixtureHasOne()
    {
        Assert.DoesNotContain(Open("avc_aac_noeditlist.mp4").Layout.Boxes, b => b.Type is "edts" or "elst");
        Assert.Contains(Open("avc_aac_bframes.mp4").Layout.Boxes, b => b.Type == "elst");
    }

    [Fact]
    public void CutCopyHidesItsPrerollWithAVideoEditListWhoseMediaTimeIsPositive()
    {
        var (file, layout) = Open("avc_aac_cut_copy.mp4");
        var video = Tracks(layout).Single(t => HandlerOf(file, layout, t) == "vide");
        var elst = layout.Box(video.Path + "/edts/elst");
        var version = file[elst.PayloadOffset];
        var entrySize = version == 1 ? 20 : 12;
        var mediaTimes = Enumerable.Range(0, (int)U32(file, elst.PayloadOffset + 4))
            .Select(i => version == 1
                ? BinaryPrimitives.ReadInt64BigEndian(file.AsSpan((int)elst.PayloadOffset + 8 + entrySize * i + 8))
                : BinaryPrimitives.ReadInt32BigEndian(file.AsSpan((int)elst.PayloadOffset + 8 + entrySize * i + 4)))
            .ToArray();
        Assert.Contains(mediaTimes, t => t > 0);
    }

    [Fact]
    public void MultiMdatSplitsTheMediaDataOverTwoBoxesWithoutTouchingASample()
    {
        var (file, layout) = Open("avc_aac_multi_mdat.mp4");
        Assert.Equal(["ftyp", "free", "mdat", "free", "mdat", "moov"], layout.TopLevel.Select(b => b.Type));
        var mdats = layout.TopLevel.Where(b => b.Type == "mdat").ToArray();

        var samples = Mp4TableReader.Read(file);
        foreach (var sample in samples)
        {
            Assert.True(mdats.Count(m => sample.Offset >= m.PayloadOffset && sample.Offset + sample.Size <= m.End) == 1, $"track {sample.Track} sample {sample.Index} does not lie inside exactly one mdat");
        }

        Assert.All(mdats, m => Assert.Contains(samples, s => s.Offset >= m.PayloadOffset && s.Offset < m.End));

        var original = TestFixtures.ReadBytes("avc_aac_bframes.mp4");
        var originalSamples = Mp4TableReader.Read(original);
        Assert.Equal(originalSamples.Count, samples.Count);
        for (var i = 0; i < samples.Count; i++)
        {
            var (a, b) = (originalSamples[i], samples[i]);
            Assert.Equal((a.Track, a.Index, a.Size, a.Dts, a.Cts, a.Duration, a.IsSync), (b.Track, b.Index, b.Size, b.Dts, b.Cts, b.Duration, b.IsSync));
            Assert.True(original.AsSpan((int)a.Offset, (int)a.Size).SequenceEqual(file.AsSpan((int)b.Offset, (int)b.Size)), $"track {b.Track} sample {b.Index} differs from avc_aac_bframes.mp4");
        }
    }

    [Fact]
    public void TimecodeFixtureHasATmcdTrackReferencedByTheVideoAndStartingAt01000000()
    {
        var (file, layout) = Open("avc_timecode.mov");
        Assert.Equal("qt  ", Fourcc(file, layout.Box("ftyp").PayloadOffset));
        var tracks = Tracks(layout);
        Assert.Equal(["vide", "soun", "tmcd"], tracks.Select(t => HandlerOf(file, layout, t)));

        var entry = layout.Box(tracks[2].Path + "/mdia/minf/stbl/stsd/tmcd");
        Assert.Equal(36, entry.Size);
        var p = entry.PayloadOffset;
        Assert.Equal((0u, 12800u, 512u, (byte)25), (U32(file, p + 12), U32(file, p + 16), U32(file, p + 20), file[p + 24])); // flags (no drop frame), timescale, frame duration, frames per second

        var tref = layout.Box(tracks[0].Path + "/tref/tmcd");
        Assert.Equal([TrackId(file, layout, tracks[2])], Enumerable.Range(0, (int)tref.PayloadSize / 4).Select(i => U32(file, tref.PayloadOffset + 4 * i)));

        var sample = Assert.Single(Mp4TableReader.Read(file), s => s.Track == 2);
        Assert.Equal(4, sample.Size);
        Assert.Equal(1 * 3600u * 25u, U32(file, sample.Offset)); // the frame counter of 01:00:00:00 at 25 fps
    }

    [Fact]
    public void MovTextFixtureHasATx3gTrackWithTwoCuesSeparatedByEmptyGapSamples()
    {
        var (file, layout) = Open("avc_mov_text.mp4");
        var tracks = Tracks(layout);
        Assert.Equal(["vide", "soun", "sbtl"], tracks.Select(t => HandlerOf(file, layout, t)));
        Assert.Equal(84, layout.Box(tracks[2].Path + "/mdia/minf/stbl/stsd/tx3g").Size);

        var mdhd = layout.Box(tracks[2].Path + "/mdia/mdhd");
        Assert.Equal(0, file[mdhd.PayloadOffset]);
        var timescale = U32(file, mdhd.PayloadOffset + 12);
        Assert.Equal(1_000_000u, timescale);

        var samples = Mp4TableReader.Read(file).Where(s => s.Track == 2).ToArray();
        var texts = samples.Select(s =>
        {
            var length = U16(file, s.Offset);
            Assert.Equal(2 + length, s.Size);
            return Encoding.UTF8.GetString(file, (int)s.Offset + 2, length);
        });
        Assert.Equal(["", "First line", "", "Second line\nwith two rows", ""], texts);
        Assert.Equal([0L, 200, 1000, 1200, 2200], samples.Select(s => s.Dts * 1000 / timescale));

        // The last sample has an stts delta of 0. The track's edit list ends exactly where that sample starts, so the default ffprobe view never
        // delivers it (4 packets); with the edit list ignored ffprobe derives a duration for it from the stream duration (mov.c mov_finalize_packet).
        Assert.Equal(0, samples[^1].Duration);
        var movieTimescale = U32(file, layout.Box("moov/mvhd").PayloadOffset + 12);
        var elst = layout.Box(tracks[2].Path + "/edts/elst");
        Assert.Equal(0, file[elst.PayloadOffset]);
        Assert.Equal(1u, U32(file, elst.PayloadOffset + 4));
        Assert.Equal(0, BinaryPrimitives.ReadInt32BigEndian(file.AsSpan((int)elst.PayloadOffset + 12))); // media_time
        Assert.Equal(samples[^1].Dts * movieTimescale, (long)U32(file, elst.PayloadOffset + 8) * timescale); // segment_duration
        var fixture = TestFixtures.Get("avc_mov_text.mp4");
        var raw = TestFixtures.ReadPackets(fixture.FileOfKind("rawPackets")).Where(p => p.Stream == 2).ToArray();
        Assert.Equal(280000, raw[^1].Duration);
        Assert.Equal((4, 5), (fixture.Facts.Streams[2].Packets, fixture.Facts.Streams[2].RawPackets));
    }

    [Fact]
    public void HeAacFixtureSignalsExplicitSbrInItsAudioSpecificConfig()
    {
        var (file, layout) = Open("aac_he_esds.mp4");
        var track = Assert.Single(Tracks(layout));
        var esds = layout.Box(track.Path + "/mdia/minf/stbl/stsd/mp4a/esds");
        var descriptors = file.AsSpan((int)esds.PayloadOffset + 4, (int)esds.PayloadSize - 4);

        var p = 0;
        Assert.Equal(0x03, ReadDescriptor(descriptors, ref p)); // ES_Descriptor: ES_ID, flags, then the nested descriptors
        p += 3;
        Assert.Equal(0x04, ReadDescriptor(descriptors, ref p)); // DecoderConfigDescriptor
        Assert.Equal(0x40, descriptors[p]); // objectTypeIndication: MPEG-4 audio
        Assert.Equal(0x05, descriptors[p + 1] >> 2); // streamType: audio
        p += 13;
        var length = ReadDescriptorLength(descriptors, ref p, 0x05); // DecoderSpecificInfo: the AudioSpecificConfig

        var bits = new FixtureBitReader(descriptors.Slice(p, length).ToArray());
        var objectType = bits.Bits(5);
        var samplingIndex = bits.Bits(4);
        var channels = bits.Bits(4);
        var extensionIndex = bits.Bits(4);
        var innerObjectType = bits.Bits(5);
        Assert.Equal((5u, 6u, 2u, 3u, 2u), (objectType, samplingIndex, channels, extensionIndex, innerObjectType)); // SBR on a 24 kHz AAC-LC core, 48 kHz output, stereo

        Assert.Contains("STRUCTURAL", TestFixtures.Get("aac_he_esds.mp4").Synthetic, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolutionChangeSwitchesBetweenTwoSampleEntriesMidTrack()
    {
        var (file, layout) = Open("avc_resolution_change.mp4");
        var stsd = layout.Box(Assert.Single(Tracks(layout)).Path + "/mdia/minf/stbl/stsd");
        var entries = layout.Children(stsd.Path).ToArray();
        Assert.Equal(["avc1", "avc1"], entries.Select(e => e.Type));
        Assert.Equal([(96, 64), (128, 96)], entries.Select(e => (U16(file, e.PayloadOffset + 24), U16(file, e.PayloadOffset + 26))));
        Assert.All(entries, e => Assert.Contains(layout.Children(e.Path), c => c.Type == "avcC"));

        var samples = Mp4TableReader.Read(file);
        Assert.Equal(Enumerable.Repeat(1, 30).Concat(Enumerable.Repeat(2, 30)), samples.Select(s => s.EntryIndex));
        Assert.True(samples[0].IsSync && samples[30].IsSync);
    }

    [Fact]
    public void CmafInitSegmentHoldsNoSamplesAndDeclaresBothTracksInMvex()
    {
        var (file, layout) = Open("avc_aac_cmaf_init.mp4");
        Assert.Equal(["ftyp", "moov"], layout.TopLevel.Select(b => b.Type));
        Assert.Equal("iso5", Fourcc(file, layout.Box("ftyp").PayloadOffset));
        Assert.Equal(2, layout.Children("moov/mvex").Count(b => b.Type == "trex"));
        foreach (var track in Tracks(layout))
        {
            var stsz = layout.Box(track.Path + "/mdia/minf/stbl/stsz");
            Assert.Equal(0u, U32(file, stsz.PayloadOffset + 8)); // sample_count
        }

        Assert.Empty(Mp4TableReader.Read(file));
    }

    [Fact]
    public void CmafMediaSegmentsAreConsecutiveFragmentsThatNeedTheInit()
    {
        var init = TestFixtures.ReadBytes("avc_aac_cmaf_init.mp4");
        var segments = new[] { "avc_aac_cmaf_segment.m4s", "avc_aac_cmaf_segment2.m4s" }.Select(name => (File: TestFixtures.ReadBytes(name), Layout: TestFixtures.LayoutOf(TestFixtures.ReadBytes(name)))).ToArray();
        foreach (var (file, layout) in segments)
        {
            Assert.Equal(["styp", "sidx", "sidx", "moof", "mdat"], layout.TopLevel.Select(b => b.Type));
            Assert.Equal(2, layout.Children("moof").Count(b => b.Type == "traf"));
        }

        var decodeTimes = segments.Select(s => new[] { 0, 1 }.Select(i =>
        {
            var tfdt = s.Layout.Box($"moof/traf[{i}]/tfdt");
            return s.File[tfdt.PayloadOffset] == 1 ? BinaryPrimitives.ReadUInt64BigEndian(s.File.AsSpan((int)tfdt.PayloadOffset + 4)) : U32(s.File, tfdt.PayloadOffset + 4);
        }).ToArray()).ToArray();
        Assert.Equal([0UL, 0UL], decodeTimes[0]);
        Assert.All(decodeTimes[1], t => Assert.True(t > 0));

        // The second segment starts exactly where the first ends, per track.
        var first = Mp4TableReader.Read(init.Concat(segments[0].File).ToArray());
        var second = Mp4TableReader.Read(init.Concat(segments[1].File).ToArray());
        foreach (var track in new[] { 0, 1 })
        {
            var last = first.Last(s => s.Track == track);
            Assert.Equal(last.Dts + last.Duration, second.First(s => s.Track == track).Dts);
            Assert.Equal((ulong)(last.Dts + last.Duration), decodeTimes[1][track]);
        }
    }

    private static (byte[] File, Mp4Layout Layout) Open(string name)
    {
        var file = TestFixtures.ReadBytes(name);
        return (file, TestFixtures.LayoutOf(file));
    }

    private static BoxLayout[] Tracks(Mp4Layout layout) => layout.Children("moov").Where(b => b.Type == "trak").ToArray();

    private static string HandlerOf(byte[] file, Mp4Layout layout, BoxLayout track) => Fourcc(file, layout.Box(track.Path + "/mdia/hdlr").PayloadOffset + 8);

    private static uint TrackId(byte[] file, Mp4Layout layout, BoxLayout track)
    {
        var tkhd = layout.Box(track.Path + "/tkhd");
        return U32(file, tkhd.PayloadOffset + (file[tkhd.PayloadOffset] == 1 ? 20 : 12));
    }

    private static string Fourcc(byte[] bytes, long offset) => Encoding.Latin1.GetString(bytes, (int)offset, 4);
    private static int U16(byte[] bytes, long offset) => BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan((int)offset));
    private static uint U32(byte[] bytes, long offset) => BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan((int)offset));

    /// <summary>Reads an MPEG-4 descriptor tag and its expandable length at <paramref name="position"/>; leaves the position at the descriptor body.</summary>
    private static int ReadDescriptor(ReadOnlySpan<byte> data, ref int position)
    {
        var tag = data[position++];
        ReadLength(data, ref position);
        return tag;
    }

    private static int ReadDescriptorLength(ReadOnlySpan<byte> data, ref int position, int expectedTag)
    {
        Assert.Equal(expectedTag, data[position++]);
        return ReadLength(data, ref position);
    }

    private static int ReadLength(ReadOnlySpan<byte> data, ref int position)
    {
        var length = 0;
        byte b;
        do
        {
            b = data[position++];
            length = length << 7 | (b & 0x7F);
        }
        while ((b & 0x80) != 0);
        return length;
    }
}
