using Mp4Enterprise.Engine.Codecs.Avc;
using Mp4Enterprise.Engine.Common;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>
/// The SEI parser on hand-built messages: why it stopped, the values it hands on in bitstream order, a text it had to cut, and the
/// picture timing message, whose syntax depends on a VUI that may not have been read (docs/s10/tasks/02-avc-history.md, R1, R3, R6, R7).
/// </summary>
public sealed class AvcSeiTests
{
    /// <summary>Everything the parser hands on, in the order it arrives.</summary>
    private sealed class Seen : IAvcSeiValues
    {
        public List<string> Order { get; } = [];
        public List<MasteringDisplay> Masterings { get; } = [];
        public List<ContentLightLevel> Lights { get; } = [];
        public List<int> Transfers { get; } = [];
        public List<(string Text, bool Cut)> Texts { get; } = [];
        public List<string> Uuids { get; } = [];

        public void Mastering(MasteringDisplay value)
        {
            Order.Add("137");
            Masterings.Add(value);
        }

        public void ContentLight(ContentLightLevel value)
        {
            Order.Add("144");
            Lights.Add(value);
        }

        public void PreferredTransfer(int value)
        {
            Order.Add("147");
            Transfers.Add(value);
        }

        public void EncoderText(string text, bool cut)
        {
            Order.Add("x264");
            Texts.Add((text, cut));
        }

        public void ForeignUserData(string uuid)
        {
            Order.Add("uuid");
            Uuids.Add(uuid);
        }
    }

    private static readonly Guid Foreign = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static (int, byte[]) MasteringX => AvcTest.MasteringDisplay([34000, 13250, 7500], [16000, 34500, 3000], 15635, 16450, 10_000_000, 1);
    private static (int, byte[]) MasteringY => AvcTest.MasteringDisplay([34000, 13250, 7500], [16000, 34500, 3000], 15635, 16450, 40_000_000, 50);

    private static AvcSeiInfo Parse(byte[] nal, AvcSps? sps = null, IAvcSeiValues? values = null)
    {
        var rbsp = new byte[nal.Length];
        var length = AvcNal.Unescape(nal.AsSpan(1), rbsp, default, out _);
        var info = new AvcSeiInfo();
        AvcSeiParser.Parse(info, rbsp.AsSpan(0, length), sps, values: values);
        return info;
    }

    [Fact]
    public void WellFormedMessages_AreReadToTheEnd()
    {
        var info = Parse(AvcTest.Sei(AvcTest.RecoveryPoint(), MasteringX, AvcTest.ContentLight(1000, 400)));

        Assert.Equal(AvcSeiStop.None, info.Stop);
        Assert.Equal((-1L, -1L), (info.StopType, info.StopSize));
        Assert.Equal(3, info.MessageCount);
    }

    [Fact]
    public void AMessageThatDeclaresMoreBytesThanAreLeft_StopsWithItsTypeAndSize()
    {
        // Type 137, size 64, but only five bytes follow.
        var info = Parse(AvcTest.RawNal(0, 6, 0x89, 0x40, 1, 2, 3, 4, 0x80));

        Assert.Equal(AvcSeiStop.SizeBeyondData, info.Stop);
        Assert.Equal((137L, 64L), (info.StopType, info.StopSize));
        Assert.Null(info.Mastering);
    }

    [Fact]
    public void ASizeFieldThatRunsPastTheData_StopsWithoutATypeOrSize()
    {
        var info = Parse(AvcTest.RawNal(0, 6, 0x05, 0xFF, 0xFF, 0xFF));

        Assert.Equal(AvcSeiStop.SizeBeyondData, info.Stop);
        Assert.Equal((-1L, -1L), (info.StopType, info.StopSize));
    }

    [Theory]
    [InlineData(137, 10)]
    [InlineData(137, 23)]
    [InlineData(144, 3)]
    [InlineData(147, 0)]
    [InlineData(5, 15)]
    public void APayloadShorterThanItsSyntax_StopsAndHandsNothingOn(int type, int size)
    {
        // Before: such a message was skipped as if its type were unknown, and nothing said that its values were not read.
        var seen = new Seen();
        var info = Parse(AvcTest.Sei((type, Enumerable.Repeat((byte)0x11, size).ToArray()), AvcTest.ContentLight(1000, 400)), values: seen);

        Assert.Equal(AvcSeiStop.PayloadShort, info.Stop);
        Assert.Equal(((long)type, (long)size), (info.StopType, info.StopSize));
        // The parse stops at the message: what follows it in the NAL unit is not read, and the cause says so.
        Assert.Empty(seen.Order);
    }

    [Theory]
    [InlineData(137, 24)]
    [InlineData(144, 4)]
    [InlineData(147, 1)]
    [InlineData(5, 16)]
    public void APayloadOfExactlyItsSyntax_IsRead(int type, int size)
    {
        var info = Parse(AvcTest.Sei((type, Enumerable.Repeat((byte)0x11, size).ToArray())));

        Assert.Equal(AvcSeiStop.None, info.Stop);
    }

    [Fact]
    public void TheSixtyFifthMessage_IsALimitOfTheToolNotADefect()
    {
        var messages = Enumerable.Range(0, 65).Select(_ => (3, new byte[] { 0x11 })).ToArray();
        var info = Parse(AvcTest.Sei(messages));

        Assert.Equal(AvcSeiStop.MessageLimit, info.Stop);
        Assert.Equal(AvcSeiParser.MaxMessages, info.MessageCount);
        Assert.Equal(AvcSeiStop.None, Parse(AvcTest.Sei(messages[..64])).Stop);
    }

    [Fact]
    public void EveryValue_IsHandedOnInBitstreamOrder()
    {
        // Before: one NAL unit kept the last mastering display, the first encoder text and the first foreign UUID; the others were lost.
        var seen = new Seen();
        var other = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        Parse(AvcTest.Sei(MasteringX, AvcTest.UserData(Foreign, "one"), AvcTest.ContentLight(1000, 400), MasteringY, AvcTest.AlternativeTransfer(18),
            AvcTest.X264Banner(165), AvcTest.UserData(other, "two"), AvcTest.X264Banner(164), AvcTest.AlternativeTransfer(16)), values: seen);

        Assert.Equal(["137", "uuid", "144", "137", "147", "x264", "uuid", "x264", "147"], seen.Order);
        Assert.Equal([10_000_000u, 40_000_000u], seen.Masterings.Select(m => m.MaxLuminance));
        Assert.Equal(new ContentLightLevel(1000, 400), Assert.Single(seen.Lights));
        Assert.Equal([18, 16], seen.Transfers);
        Assert.Equal([Foreign.ToString("D"), other.ToString("D")], seen.Uuids);
        Assert.Equal(2, seen.Texts.Count);
        Assert.Contains("core 165", seen.Texts[0].Text);
        Assert.Contains("core 164", seen.Texts[1].Text);
        Assert.All(seen.Texts, text => Assert.False(text.Cut));
    }

    [Fact]
    public void AnEncoderTextLongerThanTheLimit_IsCutAndSaysSo()
    {
        // Before: the text was cut at 4,096 characters without a trace.
        var seen = new Seen();
        var info = Parse(AvcTest.Sei(AvcTest.UserData(AvcTest.X264Uuid, "x264 - core 165 - options: " + new string('a', 5000))), values: seen);

        var (text, cut) = Assert.Single(seen.Texts);
        Assert.True(cut);
        Assert.Equal(AvcSeiParser.MaxText, text.Length);
        Assert.True(info.X264BannerCut);
        Assert.Equal(AvcSeiStop.None, info.Stop);
    }

    [Fact]
    public void AnEncoderTextOfExactlyTheLimit_IsNotCut()
    {
        var seen = new Seen();
        // The builder ends the text with a zero byte: 4,095 characters and the terminator are 4,096 bytes.
        var info = Parse(AvcTest.Sei(AvcTest.UserData(AvcTest.X264Uuid, new string('a', AvcSeiParser.MaxText - 1))), values: seen);

        Assert.False(Assert.Single(seen.Texts).Cut);
        Assert.False(info.X264BannerCut);
    }

    // Picture timing: its syntax needs the HRD lengths and pic_struct_present_flag of the VUI (R3).

    private static readonly AvcVuiSpec PicStructVui = new() { PicStruct = true };

    /// <summary>Case 41: a VUI that ends right before pic_struct_present_flag.</summary>
    private static byte[] CutBeforePicStruct() => AvcTest.CutSps(new AvcSpsSpec(), w =>
        w.Flag(false).Flag(false).Flag(false).Flag(false).Flag(false).Flag(false).Flag(false));

    [Fact]
    public void Case41_PictureTiming_IsNotReadWhenTheVuiEndsBeforeThePictureStructureFlag()
    {
        var cut = AvcParameterSetParser.ParseSps(CutBeforePicStruct(), 0);
        Assert.True(cut.IsUsable);
        Assert.True(cut.VuiTruncated);
        Assert.Equal(AvcVuiPart.Hrd, cut.Vui!.ReadThrough);

        var message = AvcTest.Sei(AvcTest.PicTiming(3), AvcTest.ContentLight(1000, 400));
        var withCut = Parse(message, cut);
        // Nothing is derived from the message, and it is not a defect of the file either: the messages after it are read.
        Assert.Equal(-1, withCut.PicStruct);
        Assert.Equal(AvcSeiStop.None, withCut.Stop);
        Assert.NotNull(withCut.ContentLight);

        // The pair: with the complete SPS the value is there.
        var complete = AvcParameterSetParser.ParseSps(new AvcSpsSpec { Vui = PicStructVui }.Nal(), 0);
        Assert.Equal(AvcVuiPart.Restriction, complete.Vui!.ReadThrough);
        Assert.Equal(3, Parse(message, complete).PicStruct);
    }

    [Fact]
    public void Case41_TheWalker_DerivesNoPictureStructureFromSuchAnSps()
    {
        var pps = new AvcPpsSpec();
        var slice = new AvcSliceSpec { Idr = true, SliceType = 7, RefIdc = 3 }.Nal(new AvcSpsSpec(), pps);
        var sample = AvcTest.Sample(4, AvcTest.Sei(AvcTest.PicTiming(3)), slice);

        int PicStructWith(byte[] spsNal)
        {
            var sets = new AvcParameterSets();
            Assert.True(sets.Set(AvcParameterSetParser.ParseSps(spsNal, 0)));
            Assert.True(sets.Set(AvcParameterSetParser.ParsePps(pps.Nal(), 0, sets)));
            var walker = new AvcAccessUnitWalker();
            walker.StartWindow(sets, 4, strictSets: true, setsCertain: true, reportMissingSets: true, deepChecks: true);
            walker.ScanSample(sample, 0);
            Assert.DoesNotContain(walker.Issues, issue => issue.Rule.Id == AvcRules.SeiMalformed.Id);
            Assert.False(walker.SeiMalformed || walker.SeiCut || walker.SeiOverLimit);
            return walker.SampleSei.PicStruct;
        }

        Assert.Equal(-1, PicStructWith(CutBeforePicStruct()));
        Assert.Equal(3, PicStructWith(new AvcSpsSpec { Vui = PicStructVui }.Nal()));
    }

    [Fact]
    public void PictureTimingThatDoesNotFitTheSpsAtHand_IsSkippedAndTheNextMessageIsRead()
    {
        // The SPS at hand has HRD lengths of 24 bits each; the message holds one byte. The SPS need not be the one in force for the
        // access unit, so this says nothing about the file. Before: the parse stopped here and the content light level was lost.
        var sps = AvcParameterSetParser.ParseSps(new AvcSpsSpec { Vui = new AvcVuiSpec { NalHrd = new AvcHrdSpec(), PicStruct = true } }.Nal(), 0);
        var info = Parse(AvcTest.Sei(AvcTest.PicTiming(3), AvcTest.ContentLight(1000, 400)), sps);

        Assert.Equal(AvcSeiStop.None, info.Stop);
        Assert.Equal(-1, info.PicStruct);
        Assert.Equal(new ContentLightLevel(1000, 400), info.ContentLight);
    }
}
