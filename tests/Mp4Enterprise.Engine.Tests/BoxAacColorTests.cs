using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;
using static Mp4Enterprise.Engine.Tests.BoxAacKit;

namespace Mp4Enterprise.Engine.Tests;

public sealed class BoxAacColorTests
{
    private static byte[] Nclx(int primaries, int transfer, int matrix, int range = 0) =>
        Cat(Ascii("nclx"), Be16(primaries, transfer, matrix), Bytes(range));

    [Fact]
    public void NclxIsDecodedWithRangeFlagAndExactOffsets()
    {
        ColrInfo? info = null;
        var payload = Nclx(1, 1, 1, 0x00);
        var result = Run(ctx => info = ColrBox.Parse(payload, ctx));

        Assert.NotNull(info);
        Assert.True(info.IsNclx);
        Assert.Equal((1, 1, 1), (info.Primaries, info.Transfer, info.Matrix));
        Assert.True(info.HasRangeFlag);
        Assert.False(info.FullRange);
        Assert.Empty(result.Findings.Items);

        Assert.Equal("nclx", result.Raw("colr.colour_type"));
        var primaries = result.Row("colr.colour_primaries");
        Assert.Equal((Offset + 4, 2, "1"), (primaries.Offset, primaries.Length, primaries.Raw));
        Assert.Contains("709", primaries.Meaning);
        var range = result.Row("colr.full_range_flag");
        Assert.Equal((Offset + 10, 0, 1), (range.Offset, range.BitStart, range.BitLength));
        Assert.Contains("limited", range.Meaning, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FullRangeBitIsTheTopBitOfTheLastByte()
    {
        ColrInfo? info = null;
        var result = Run(ctx => info = ColrBox.Parse(Nclx(9, 16, 9, 0x80), ctx));
        Assert.True(info!.FullRange);
        Assert.Equal(0, info.ReservedBits);
        Assert.Contains("full", result.Row("colr.full_range_flag").Meaning, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(result.Findings.Items);
    }

    [Fact]
    public void ReservedBitsAreAnInvalidSyntaxWarning()
    {
        var result = Run(ctx => ColrBox.Parse(Nclx(1, 1, 1, 0x85), ctx));
        var finding = result.Finding(BoxDescriberRules.ColrInvalid);
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Equal(Offset + 10, finding.Offset);
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(1, 0, 1)]
    [InlineData(1, 1, 3)]
    [InlineData(23, 1, 1)]
    [InlineData(1, 19, 1)]
    public void ReservedColourCodesAreReported(int primaries, int transfer, int matrix)
    {
        var result = Run(ctx => ColrBox.Parse(Nclx(primaries, transfer, matrix), ctx));
        Assert.True(result.Reported(BoxDescriberRules.ColrReservedCode));
        Assert.Equal(Severity.Warning, result.Finding(BoxDescriberRules.ColrReservedCode).Severity);
    }

    [Fact]
    public void WellKnownCodesRaiseNothing()
    {
        foreach (var (p, t, m) in new[] { (1, 1, 1), (5, 6, 6), (9, 16, 9), (9, 18, 9), (11, 1, 1), (12, 13, 1), (2, 2, 2) })
        {
            var result = Run(ctx => ColrBox.Parse(Nclx(p, t, m), ctx));
            Assert.Equal(0, result.Worst);
            Assert.False(result.Reported(BoxDescriberRules.ColrReservedCode), $"{p}/{t}/{m}");
        }
    }

    [Fact]
    public void AllUnspecifiedIsOnlyAnInformativeHeuristic()
    {
        var result = Run(ctx => ColrBox.Parse(Nclx(2, 2, 2), ctx));
        var finding = result.Finding(BoxDescriberRules.ColrUnspecified);
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.Equal(FindingBasis.Heuristic, BoxDescriberRules.ColrUnspecified.Basis);
    }

    [Fact]
    public void QuickTimeNclcHasNoRangeByteAndIsNoted()
    {
        ColrInfo? info = null;
        var payload = Cat(Ascii("nclc"), Be16(1, 1, 1));
        var result = Run(ctx => info = ColrBox.Parse(payload, ctx));
        Assert.True(info!.IsNclc);
        Assert.False(info.HasRangeFlag);
        Assert.False(result.Has("colr.full_range_flag"));
        Assert.Equal(Severity.Info, result.Finding(BoxDescriberRules.NclcNoRange).Severity);
        Assert.Equal(0, result.Worst);
    }

    [Fact]
    public void TruncatedCodesAreReportedAsTooShortButStillYieldTheModel()
    {
        ColrInfo? info = null;
        var result = Run(ctx => info = ColrBox.Parse(Nclx(1, 1, 1)[..10], ctx));
        Assert.True(info!.Truncated);
        Assert.True(result.Reported(BoxRules.PayloadTooShort));
    }

    [Fact]
    public void UnknownColourTypeIsALimitationNotAnError()
    {
        ColrInfo? info = null;
        var result = Run(ctx => info = ColrBox.Parse(Cat(Ascii("abcd"), Bytes(1, 2, 3)), ctx));
        Assert.NotNull(info);
        Assert.True(result.Reported(BoxRules.VersionUnsupported));
        Assert.Equal(0, result.Worst);
    }

    [Fact]
    public void IccProfilesAreSummarisedByTheirHeader()
    {
        var profile = new byte[128];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(profile, 128);
        Ascii("lcms").CopyTo(profile, 4);
        profile[8] = 4;
        profile[9] = 0x30;
        Ascii("mntr").CopyTo(profile, 12);
        Ascii("RGB ").CopyTo(profile, 16);
        Ascii("XYZ ").CopyTo(profile, 20);
        Ascii("acsp").CopyTo(profile, 36);
        ColrInfo? info = null;
        var result = Run(ctx => info = ColrBox.Parse(Cat(Ascii("prof"), profile), ctx));
        Assert.True(info!.IsIcc);
        Assert.Equal(128, info.IccLength);
        Assert.Equal("acsp", result.Raw("colr.icc.signature"));
        Assert.Equal("128", result.Raw("colr.icc.profile_size"));
        Assert.Equal("4.3.0", result.Raw("colr.icc.profile_version"));
        Assert.Empty(result.Findings.Items);
    }

    [Fact]
    public void ColrNeverThrowsOnHostileBytes()
    {
        Robust(Nclx(9, 16, 9, 0x80), (p, ctx) => ColrBox.Parse(p, ctx) is not null);
        Robust(Cat(Ascii("nclc"), Be16(1, 1, 1)), (p, ctx) => ColrBox.Parse(p, ctx) is not null);
        Robust(Cat(Ascii("prof"), new byte[60]), (p, ctx) => ColrBox.Parse(p, ctx) is not null);
    }

    private static byte[] Mdcv(int[] px, int[] py, int wx, int wy, long max, long min) =>
        Cat(Be16(px[0], py[0], px[1], py[1], px[2], py[2], wx, wy), Be32(max, min));

    private static readonly byte[] Hdr10 = Mdcv([13250, 7500, 34000], [34500, 3000, 16000], 15635, 16450, 10_000_000, 1);

    [Fact]
    public void MdcvHdr10ValuesAreReadInBoxOrderWithoutFindings()
    {
        MdcvInfo? info = null;
        var result = Run(ctx => info = MdcvBox.Parse(Hdr10, ctx));
        var display = info!.Display;
        Assert.Equal([13250, 7500, 34000], display.PrimariesX);
        Assert.Equal([34500, 3000, 16000], display.PrimariesY);
        Assert.Equal((15635, 16450), (display.WhiteX, display.WhiteY));
        Assert.Equal((10_000_000u, 1u), (display.MaxLuminance, display.MinLuminance));
        Assert.Empty(result.Findings.Items);

        Assert.Equal(["13250", "7500", "34000"], result.Rows.Where(r => r.Path == "mdcv.primary.x").Select(r => r.Raw));
        Assert.Equal("15635", result.Raw("mdcv.white_point.x"));
        var max = result.Row("mdcv.max_display_mastering_luminance");
        Assert.Equal((Offset + 16, 4, "10000000"), (max.Offset, max.Length, max.Raw));
        Assert.Contains("1000", max.Meaning);
        Assert.Contains("0.0001", result.Row("mdcv.min_display_mastering_luminance").Meaning);
    }

    [Fact]
    public void MdcvAllZeroIsOnlyInformative()
    {
        var result = Run(ctx => MdcvBox.Parse(new byte[24], ctx));
        Assert.Equal(Severity.Info, result.Finding(BoxDescriberRules.MdcvInvalid).Severity);
        Assert.Equal(0, result.Worst);
    }

    [Fact]
    public void MdcvOutOfRangeChromaticityAndInvertedLuminanceAreWarnings()
    {
        var result = Run(ctx => MdcvBox.Parse(Mdcv([13250, 7500, 50001], [34500, 3000, 16000], 15635, 16450, 10_000_000, 1), ctx));
        Assert.Equal(Severity.Warning, result.Finding(BoxDescriberRules.MdcvInvalid).Severity);

        result = Run(ctx => MdcvBox.Parse(Mdcv([13250, 7500, 34000], [34500, 3000, 16000], 15635, 16450, 100, 5000), ctx));
        Assert.Contains("below", result.Finding(BoxDescriberRules.MdcvInvalid).Message);

        result = Run(ctx => MdcvBox.Parse(Mdcv([13250, 7500, 34000], [34500, 3000, 16000], 15635, 16450, 0, 0), ctx));
        Assert.Contains("maximum luminance is 0", result.Finding(BoxDescriberRules.MdcvInvalid).Message);
    }

    [Fact]
    public void MdcvNeverThrowsOnHostileBytes() => Robust(Hdr10, (p, ctx) => MdcvBox.Parse(p, ctx) is not null);

    [Fact]
    public void ClliIsDecodedAndAverageAboveMaximumIsInformative()
    {
        ClliInfo? info = null;
        var result = Run(ctx => info = ClliBox.Parse(Be16(1000, 400), ctx));
        Assert.Equal((1000, 400), (info!.Level.MaxContentLightLevel, info.Level.MaxFrameAverageLightLevel));
        Assert.Empty(result.Findings.Items);
        Assert.Equal((Offset + 2, 2, "400"), (result.Row("clli.max_pic_average_light_level").Offset, result.Row("clli.max_pic_average_light_level").Length, result.Raw("clli.max_pic_average_light_level")));

        result = Run(ctx => ClliBox.Parse(Be16(400, 1000), ctx));
        Assert.Equal(Severity.Info, result.Finding(BoxDescriberRules.ClliInvalid).Severity);
        Assert.Equal(0, result.Worst);

        result = Run(ctx => ClliBox.Parse(Be16(0, 0), ctx));
        Assert.Empty(result.Findings.Items);
        Assert.Contains("unknown", result.Row("clli.max_content_light_level").Meaning);
    }

    [Fact]
    public void ClliNeverThrowsOnHostileBytes() => Robust(Be16(1000, 400), (p, ctx) => ClliBox.Parse(p, ctx) is not null);
}
