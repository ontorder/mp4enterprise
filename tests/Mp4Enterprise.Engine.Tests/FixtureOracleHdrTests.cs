using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>
/// The HDR10 fixture, which used to carry none of its HDR metadata (the generator passed x265's master-display option to x264, which only
/// warned). Checked from independent angles: the container boxes seen by the Engine scanner, the SEI messages of the first access unit and
/// the SPS VUI parsed here from the raw bitstream, and the committed ffprobe oracles.
/// </summary>
public sealed class FixtureOracleHdrTests
{
    private const string Name = "avc_10bit_hdr10.mp4";

    // Mastering display colour volume: chromaticities in 1/50000 in the order green, blue, red, white point (x then y); luminance in 1/10000 cd/m2.
    private static readonly int[] Primaries = [13250, 34500, 7500, 3000, 34000, 16000, 15635, 16450];
    private const uint MaxLuminance = 10_000_000;
    private const uint MinLuminance = 1;
    private const int MaxCll = 1000;
    private const int MaxFall = 400;

    [Fact]
    public void SampleEntryCarriesColrMdcvAndClliWithTheHdr10Values()
    {
        var file = TestFixtures.ReadBytes(Name);
        var (tree, avc1) = ScanSampleEntry(file);
        var kinds = tree.Children(avc1).Select(i => tree[i].Type).ToArray();
        Assert.Equal(1, kinds.Count(k => k == "avcC"));
        Assert.Equal(1, kinds.Count(k => k == "colr"));
        Assert.Equal(1, kinds.Count(k => k == "mdcv"));
        Assert.Equal(1, kinds.Count(k => k == "clli"));

        var colr = Payload(file, tree, avc1, "colr");
        Assert.Equal(11, colr.Length);
        Assert.Equal("nclx", Encoding.Latin1.GetString(colr, 0, 4));
        Assert.Equal((9, 16, 9), (U16(colr, 4), U16(colr, 6), U16(colr, 8)));
        Assert.Equal(0, colr[10] >> 7);

        var mdcv = Payload(file, tree, avc1, "mdcv");
        Assert.Equal(24, mdcv.Length);
        Assert.Equal(Primaries, Enumerable.Range(0, 8).Select(i => U16(mdcv, 2 * i)));
        Assert.Equal((MaxLuminance, MinLuminance), (U32(mdcv, 16), U32(mdcv, 20)));

        var clli = Payload(file, tree, avc1, "clli");
        Assert.Equal(4, clli.Length);
        Assert.Equal((MaxCll, MaxFall), (U16(clli, 0), U16(clli, 2)));
    }

    [Fact]
    public void FirstAccessUnitCarriesTheSameValuesInSei137And144()
    {
        var file = TestFixtures.ReadBytes(Name);
        var first = TestFixtures.ReadPackets(TestFixtures.Get(Name).FileOfKind("rawPackets")).First(p => p.Stream == 0);
        var accessUnit = file.AsSpan((int)first.Pos!.Value, (int)first.Size).ToArray();

        var (tree, avc1) = ScanSampleEntry(file);
        var lengthSize = (Payload(file, tree, avc1, "avcC")[4] & 3) + 1;
        var messages = SeiMessages(accessUnit, lengthSize).ToArray();

        var mastering = Assert.Single(messages, m => m.Type == 137).Payload;
        Assert.Equal(24, mastering.Length);
        Assert.Equal(Primaries, Enumerable.Range(0, 8).Select(i => U16(mastering, 2 * i)));
        Assert.Equal((MaxLuminance, MinLuminance), (U32(mastering, 16), U32(mastering, 20)));

        var lightLevel = Assert.Single(messages, m => m.Type == 144).Payload;
        Assert.Equal(4, lightLevel.Length);
        Assert.Equal((MaxCll, MaxFall), (U16(lightLevel, 0), U16(lightLevel, 2)));
    }

    [Fact]
    public void SpsDescribes10BitBt2020PqLimitedRangeInItsVui()
    {
        var file = TestFixtures.ReadBytes(Name);
        var (tree, avc1) = ScanSampleEntry(file);
        var avcC = Payload(file, tree, avc1, "avcC");
        Assert.Equal(1, avcC[5] & 0x1F);
        var spsLength = U16(avcC, 6);
        var sps = ParseSps(avcC.AsSpan(8, spsLength).ToArray());

        Assert.Equal(110, sps.ProfileIdc);
        Assert.Equal(1, sps.ChromaFormatIdc);
        Assert.Equal((10, 10), (sps.BitDepthLuma, sps.BitDepthChroma));
        Assert.Equal((96, 64), (sps.Width, sps.Height));
        Assert.True(sps.HasColourDescription);
        Assert.False(sps.FullRange);
        Assert.Equal((9, 16, 9), (sps.ColourPrimaries, sps.Transfer, sps.Matrix));
    }

    [Fact]
    public void OraclesReportBt2020PqWithMasteringAndLightLevelSideData()
    {
        var fixture = TestFixtures.Get(Name);
        var frames = File.ReadAllLines(TestFixtures.PathOf(fixture.FileOfKind("frames")));
        Assert.Equal(fixture.Facts.Streams[0].Packets, frames.Length);
        foreach (var row in frames)
        {
            // stream_index,key_frame,pts,pkt_dts,pkt_size,pict_type,coded_picture_number,display_picture_number,color_range,color_space,color_primaries,color_transfer[,]
            var fields = row.Split(',');
            Assert.True(fields.Length >= 12, row);
            Assert.Equal("tv,bt2020nc,bt2020,smpte2084", string.Join(',', fields[8..12]));
        }

        using var json = TestFixtures.ReadStreamsJson(fixture.FileOfKind("streams"));
        var video = json.RootElement.GetProperty("streams")[0];
        Assert.Equal("h264", video.GetProperty("codec_name").GetString());
        Assert.Equal("High 10", video.GetProperty("profile").GetString());
        Assert.Equal("yuv420p10le", video.GetProperty("pix_fmt").GetString());
        Assert.Equal(("tv", "bt2020nc", "smpte2084", "bt2020"), (Text(video, "color_range"), Text(video, "color_space"), Text(video, "color_transfer"), Text(video, "color_primaries")));

        var sideData = video.GetProperty("side_data_list").EnumerateArray().ToDictionary(e => e.GetProperty("side_data_type").GetString()!);
        var mastering = sideData["Mastering display metadata"];
        var keys = new[] { "red_x", "red_y", "green_x", "green_y", "blue_x", "blue_y", "white_point_x", "white_point_y", "min_luminance", "max_luminance" };
        var expectedValues = new[] { "34000/50000", "16000/50000", "13250/50000", "34500/50000", "7500/50000", "3000/50000", "15635/50000", "16450/50000", "1/10000", "10000000/10000" };
        Assert.Equal(expectedValues, keys.Select(k => Text(mastering, k)));
        var lightLevel = sideData["Content light level metadata"];
        Assert.Equal((MaxCll, MaxFall), (lightLevel.GetProperty("max_content").GetInt32(), lightLevel.GetProperty("max_average").GetInt32()));
    }

    [Fact]
    public void FixtureIsDocumentedAsRealX264WithChosenMasteringValues()
    {
        var fixture = TestFixtures.Get(Name);
        Assert.Equal("real-encoder", fixture.Origin);
        Assert.True(fixture.IsSynthetic);
        Assert.True(fixture.Decodes);
        Assert.Contains(fixture.Commands, c => c.Contains("mastering-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1)", StringComparison.Ordinal) && c.Contains("cll=1000,400", StringComparison.Ordinal));
    }

    private static (BoxTree Tree, int Avc1) ScanSampleEntry(byte[] file)
    {
        using var source = new MemoryMediaSource(file);
        var tree = BoxScanner.Scan(source, AnalysisBudget.Unlimited(), new FindingSink()).Tree;
        return (tree, tree.Nodes.Single(n => n.Type == "avc1").Index);
    }

    private static byte[] Payload(byte[] file, BoxTree tree, int parent, string type)
    {
        var node = tree[tree.FindChildren(parent, type).Single()];
        return file.AsSpan((int)node.PayloadOffset, (int)node.PayloadSize).ToArray();
    }

    private static int U16(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset));
    private static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset));
    private static string? Text(JsonElement element, string property) => element.TryGetProperty(property, out var value) ? value.GetString() : null;

    /// <summary>Every SEI message of every SEI NAL unit (type 6) of a length-prefixed access unit.</summary>
    private static IEnumerable<(int Type, byte[] Payload)> SeiMessages(byte[] accessUnit, int lengthSize)
    {
        var position = 0;
        while (position < accessUnit.Length)
        {
            var length = 0;
            for (var i = 0; i < lengthSize; i++) length = length << 8 | accessUnit[position + i];
            position += lengthSize;
            Assert.InRange(length, 1, accessUnit.Length - position);
            if ((accessUnit[position] & 0x1F) == 6)
            {
                var rbsp = RemoveEmulationPrevention(accessUnit.AsSpan(position + 1, length - 1));
                Assert.Equal(0x80, rbsp[^1]); // rbsp_trailing_bits
                var q = 0;
                while (q < rbsp.Length - 1)
                {
                    var type = 0;
                    while (rbsp[q] == 0xFF) { type += 255; q++; }
                    type += rbsp[q++];
                    var size = 0;
                    while (rbsp[q] == 0xFF) { size += 255; q++; }
                    size += rbsp[q++];
                    yield return (type, rbsp[q..(q + size)]);
                    q += size;
                }
            }

            position += length;
        }
    }

    private static byte[] RemoveEmulationPrevention(ReadOnlySpan<byte> nal)
    {
        var result = new List<byte>(nal.Length);
        var zeros = 0;
        foreach (var b in nal)
        {
            if (zeros >= 2 && b == 3) { zeros = 0; continue; }
            result.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }

        return result.ToArray();
    }

    private sealed record SpsInfo(int ProfileIdc, int ChromaFormatIdc, int BitDepthLuma, int BitDepthChroma, int Width, int Height, bool HasColourDescription, bool FullRange, int ColourPrimaries, int Transfer, int Matrix);

    /// <summary>Parses a High-profile SPS NAL unit (header byte included) as far as the VUI colour description. Scaling lists, cropping and POC type 1 are not needed here and are rejected loudly.</summary>
    private static SpsInfo ParseSps(byte[] nal)
    {
        Assert.Equal(7, nal[0] & 0x1F);
        var r = new FixtureBitReader(RemoveEmulationPrevention(nal.AsSpan(1)));
        var profile = (int)r.Bits(8);
        r.Bits(16); // constraint flags, level_idc
        r.Ue(); // seq_parameter_set_id
        int chroma = 1, lumaDepth = 8, chromaDepth = 8;
        if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            chroma = (int)r.Ue();
            if (chroma == 3) r.Bits(1);
            lumaDepth = 8 + (int)r.Ue();
            chromaDepth = 8 + (int)r.Ue();
            r.Bits(1); // qpprime_y_zero_transform_bypass_flag
            Assert.Equal(0u, r.Bits(1)); // seq_scaling_matrix_present_flag
        }

        r.Ue(); // log2_max_frame_num_minus4
        var pocType = r.Ue();
        Assert.True(pocType is 0 or 2, "POC type 1 is not supported by this parser");
        if (pocType == 0) r.Ue();
        r.Ue(); // max_num_ref_frames
        r.Bits(1); // gaps_in_frame_num_value_allowed_flag
        var widthMbs = (int)r.Ue() + 1;
        var heightMapUnits = (int)r.Ue() + 1;
        var frameMbsOnly = r.Bits(1) == 1;
        if (!frameMbsOnly) r.Bits(1);
        r.Bits(1); // direct_8x8_inference_flag
        Assert.Equal(0u, r.Bits(1)); // frame_cropping_flag
        var width = widthMbs * 16;
        var height = heightMapUnits * (frameMbsOnly ? 16 : 32);

        if (r.Bits(1) == 0) return new SpsInfo(profile, chroma, lumaDepth, chromaDepth, width, height, false, false, 0, 0, 0);
        if (r.Bits(1) == 1 && r.Bits(8) == 255) r.Bits(32); // aspect_ratio_info: aspect_ratio_idc, Extended_SAR
        if (r.Bits(1) == 1) r.Bits(1); // overscan_appropriate_flag
        if (r.Bits(1) == 0) return new SpsInfo(profile, chroma, lumaDepth, chromaDepth, width, height, false, false, 0, 0, 0);
        r.Bits(3); // video_format
        var fullRange = r.Bits(1) == 1;
        if (r.Bits(1) == 0) return new SpsInfo(profile, chroma, lumaDepth, chromaDepth, width, height, false, fullRange, 0, 0, 0);
        return new SpsInfo(profile, chroma, lumaDepth, chromaDepth, width, height, true, fullRange, (int)r.Bits(8), (int)r.Bits(8), (int)r.Bits(8));
    }
}
