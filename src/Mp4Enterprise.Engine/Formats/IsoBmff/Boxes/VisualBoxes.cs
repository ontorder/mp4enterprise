using System.Globalization;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>Pixel aspect ratio of a <c>pasp</c> box: horizontal and vertical spacing of a pixel.</summary>
internal sealed record PaspInfo(uint HSpacing, uint VSpacing)
{
    public bool IsValid => HSpacing != 0 && VSpacing != 0;
    public double Ratio => VSpacing == 0 ? 0 : HSpacing / (double)VSpacing;
}

/// <summary>Parser for <c>pasp</c> (pixel aspect ratio; two 32-bit integers, no version or flags).</summary>
internal static class PaspBox
{
    public const int Size = 8;

    public static PaspInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("pasp", "Pixel aspect ratio");
        var h = r.U32("hSpacing", "Horizontal spacing", r.Recording ? "relative width of a pixel" : null);
        var v = r.U32("vSpacing", "Vertical spacing", r.Recording ? "relative height of a pixel" : null);
        if (r.Recording && !r.Failed)
            r.Recorder!.Field("ratio", "Pixel aspect ratio", v == 0 ? "undefined" : h == v ? "1:1 (square pixels)" : BoxParse.Ratio(h, v) + ":1", null, -1, 0);
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "pasp", payload.Length, Size);
            return null;
        }

        var info = new PaspInfo(h, v);
        if (!info.IsValid)
            BoxParse.Report(ctx, BoxDescriberRules.PaspInvalid, $"pasp spacing is {h}:{v}; both numbers must be greater than zero",
                ctx.PayloadOffset, h == 0 ? "pasp.hSpacing" : "pasp.vSpacing");
        return info;
    }
}

/// <summary>Clean aperture of a <c>clap</c> box as eight fractions: width, height and the offset of its centre from the picture centre.</summary>
internal sealed record ClapInfo(uint WidthN, uint WidthD, uint HeightN, uint HeightD, int HorizOffN, uint HorizOffD, int VertOffN, uint VertOffD)
{
    public bool HasZeroDenominator => WidthD == 0 || HeightD == 0 || HorizOffD == 0 || VertOffD == 0;
    public double Width => WidthD == 0 ? 0 : WidthN / (double)WidthD;
    public double Height => HeightD == 0 ? 0 : HeightN / (double)HeightD;
}

/// <summary>Parser for <c>clap</c> (clean aperture; eight 32-bit fractions, no version or flags).</summary>
internal static class ClapBox
{
    public const int Size = 32;

    /// <param name="entryWidth">Coded picture width of the sample entry; 0 skips the aperture-size check.</param>
    /// <param name="entryHeight">Coded picture height of the sample entry; 0 skips the aperture-size check.</param>
    public static ClapInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx, int entryWidth = 0, int entryHeight = 0)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("clap", "Clean aperture");
        var wn = r.U32("cleanApertureWidthN", "Aperture width (numerator)");
        var wd = r.U32("cleanApertureWidthD", "Aperture width (denominator)");
        var hn = r.U32("cleanApertureHeightN", "Aperture height (numerator)");
        var hd = r.U32("cleanApertureHeightD", "Aperture height (denominator)");
        var xn = r.S32("horizOffN", "Horizontal offset (numerator)");
        var xd = r.U32("horizOffD", "Horizontal offset (denominator)");
        var yn = r.S32("vertOffN", "Vertical offset (numerator)");
        var yd = r.U32("vertOffD", "Vertical offset (denominator)");
        if (r.Recording && !r.Failed)
        {
            var info = new ClapInfo(wn, wd, hn, hd, xn, xd, yn, yd);
            r.Recorder!.Field("aperture", "Clean aperture",
                info.HasZeroDenominator ? "undefined (a denominator is 0)"
                : $"{info.Width.ToString("0.##", CultureInfo.InvariantCulture)} x {info.Height.ToString("0.##", CultureInfo.InvariantCulture)} pixels, centre offset ({BoxParse.Ratio(xn, xd)}, {BoxParse.Ratio(yn, yd)})",
                null, -1, 0);
        }
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "clap", payload.Length, Size);
            return null;
        }

        var result = new ClapInfo(wn, wd, hn, hd, xn, xd, yn, yd);
        if (ctx.Findings is null) return result;
        if (wd == 0) BoxParse.Report(ctx, BoxDescriberRules.ClapInvalid, "clap aperture width denominator is 0", ctx.PayloadOffset + 4, "clap.cleanApertureWidthD");
        if (hd == 0) BoxParse.Report(ctx, BoxDescriberRules.ClapInvalid, "clap aperture height denominator is 0", ctx.PayloadOffset + 12, "clap.cleanApertureHeightD");
        if (xd == 0) BoxParse.Report(ctx, BoxDescriberRules.ClapInvalid, "clap horizontal offset denominator is 0", ctx.PayloadOffset + 20, "clap.horizOffD");
        if (yd == 0) BoxParse.Report(ctx, BoxDescriberRules.ClapInvalid, "clap vertical offset denominator is 0", ctx.PayloadOffset + 28, "clap.vertOffD");
        if (entryWidth > 0 && wd != 0 && wn > (long)entryWidth * wd)
            BoxParse.Report(ctx, BoxDescriberRules.ClapInvalid,
                $"clap aperture width {result.Width:0.##} is larger than the coded picture width {entryWidth}", ctx.PayloadOffset, "clap.cleanApertureWidthN");
        if (entryHeight > 0 && hd != 0 && hn > (long)entryHeight * hd)
            BoxParse.Report(ctx, BoxDescriberRules.ClapInvalid,
                $"clap aperture height {result.Height:0.##} is larger than the coded picture height {entryHeight}", ctx.PayloadOffset + 8, "clap.cleanApertureHeightN");
        return result;
    }
}

/// <summary>Bit rate box: decoder buffer size and the maximum and average bit rate of the stream.</summary>
internal sealed record BtrtInfo(uint BufferSizeDb, uint MaxBitrate, uint AvgBitrate);

/// <summary>Parser for <c>btrt</c> (three 32-bit values, no version or flags). A value of 0 means "not stated".</summary>
internal static class BtrtBox
{
    public const int Size = 12;

    public static BtrtInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("btrt", "Bit rate");
        var buffer = BoxParse.U32(ref r, "bufferSizeDB", "Decoding buffer size", static v => v == 0 ? "0 (not stated)" : Fmt.Size(v));
        var max = BoxParse.U32(ref r, "maxBitrate", "Maximum bit rate", static v => Rate(v));
        var avg = BoxParse.U32(ref r, "avgBitrate", "Average bit rate", static v => Rate(v));
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "btrt", payload.Length, Size);
            return null;
        }
        return new BtrtInfo(buffer, max, avg);
    }

    internal static string Rate(uint bitsPerSecond) =>
        bitsPerSecond == 0 ? "0 (not stated)" : (bitsPerSecond / 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + " kbit/s";
}
