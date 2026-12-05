using System.Globalization;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>Mastering display colour volume of an <c>mdcv</c> box. The primaries are kept in the order the box lists them (green, blue, red by the usual ST 2086 convention).</summary>
internal sealed record MdcvInfo(MasteringDisplay Display)
{
    public bool IsAllZero => Display.PrimariesX.All(v => v == 0) && Display.PrimariesY.All(v => v == 0)
        && Display.WhiteX == 0 && Display.WhiteY == 0 && Display.MaxLuminance == 0 && Display.MinLuminance == 0;
}

/// <summary>Parser for <c>mdcv</c> (SMPTE ST 2086 mastering display colour volume in an MP4 sample entry; 24 bytes, no version or flags).</summary>
internal static class MdcvBox
{
    public const int Size = 24;
    private static readonly string[] PrimaryNames = ["green", "blue", "red"];

    public static MdcvInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("mdcv", "Mastering display colour volume");
        var px = new int[3];
        var py = new int[3];
        for (var c = 0; c < 3; c++)
        {
            if (r.Recording) r.Enter("primary", $"Display primary {c + 1} ({PrimaryNames[c]} by convention)");
            px[c] = BoxParse.U16(ref r, "x", "Chromaticity x", static v => Chroma(v));
            py[c] = BoxParse.U16(ref r, "y", "Chromaticity y", static v => Chroma(v));
            if (r.Recording) r.Leave();
        }
        if (r.Recording) r.Enter("white_point", "White point");
        int wx = BoxParse.U16(ref r, "x", "Chromaticity x", static v => Chroma(v));
        int wy = BoxParse.U16(ref r, "y", "Chromaticity y", static v => Chroma(v));
        if (r.Recording) r.Leave();
        var max = BoxParse.U32(ref r, "max_display_mastering_luminance", "Maximum luminance", static v => Luminance(v));
        var min = BoxParse.U32(ref r, "min_display_mastering_luminance", "Minimum luminance", static v => Luminance(v));
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "mdcv", payload.Length, Size);
            return null;
        }

        var info = new MdcvInfo(new MasteringDisplay(px, py, wx, wy, max, min));
        if (ctx.Findings is null) return info;
        if (info.IsAllZero)
        {
            BoxParse.Report(ctx, BoxDescriberRules.MdcvInvalid, "mdcv has every field zero, so no mastering display is actually described",
                ctx.PayloadOffset, "mdcv", Severity.Info);
            return info;
        }
        for (var c = 0; c < 3; c++)
            if (px[c] > 50000 || py[c] > 50000)
                BoxParse.Report(ctx, BoxDescriberRules.MdcvInvalid,
                    $"mdcv primary {c + 1} is ({px[c]}, {py[c]}); chromaticity is limited to 0..50000 (0.00002 units)", ctx.PayloadOffset + c * 4, "mdcv.primary.x");
        if (wx > 50000 || wy > 50000)
            BoxParse.Report(ctx, BoxDescriberRules.MdcvInvalid, $"mdcv white point is ({wx}, {wy}); chromaticity is limited to 0..50000", ctx.PayloadOffset + 12, "mdcv.white_point.x");
        if (max == 0)
            BoxParse.Report(ctx, BoxDescriberRules.MdcvInvalid, "mdcv maximum luminance is 0", ctx.PayloadOffset + 16, "mdcv.max_display_mastering_luminance");
        else if (max < min)
            BoxParse.Report(ctx, BoxDescriberRules.MdcvInvalid, $"mdcv maximum luminance {max} is below the minimum luminance {min}", ctx.PayloadOffset + 16, "mdcv.max_display_mastering_luminance");
        return info;
    }

    private static string Chroma(ushort v) => (v / 50000.0).ToString("0.#####", CultureInfo.InvariantCulture);
    private static string Luminance(uint v) => (v / 10000.0).ToString("0.####", CultureInfo.InvariantCulture) + " cd/m\u00B2";
}

/// <summary>Content light level of a <c>clli</c> box (CTA-861.3). A zero value means "unknown".</summary>
internal sealed record ClliInfo(ContentLightLevel Level);

/// <summary>Parser for <c>clli</c> (content light level; two 16-bit values, no version or flags).</summary>
internal static class ClliBox
{
    public const int Size = 4;

    public static ClliInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("clli", "Content light level");
        var maxCll = BoxParse.U16(ref r, "max_content_light_level", "MaxCLL", static v => Level(v));
        var maxFall = BoxParse.U16(ref r, "max_pic_average_light_level", "MaxFALL", static v => Level(v));
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "clli", payload.Length, Size);
            return null;
        }

        var info = new ClliInfo(new ContentLightLevel(maxCll, maxFall));
        if (maxCll > 0 && maxFall > maxCll)
            BoxParse.Report(ctx, BoxDescriberRules.ClliInvalid,
                $"clli MaxFALL {maxFall} is greater than MaxCLL {maxCll}; an average cannot exceed the maximum", ctx.PayloadOffset + 2, "clli.max_pic_average_light_level");
        return info;
    }

    private static string Level(ushort v) => v == 0 ? "0 (unknown)" : v.ToString(CultureInfo.InvariantCulture) + " cd/m\u00B2";
}
