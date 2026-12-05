using System.Globalization;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>Sound media header: the stereo balance of a mono track (8.8 fixed point; 0 is the centre).</summary>
internal sealed record SmhdInfo(short BalanceRaw)
{
    public double Balance => BalanceRaw / 256.0;
}

/// <summary>Parser for <c>smhd</c> (sound media header; full box, version 0).</summary>
internal static class SmhdBox
{
    public const int Size = 8;

    public static SmhdInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("smhd", "Sound media header");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "smhd", payload.Length, 0, out _, out _))
        {
            r.Leave();
            return null;
        }
        var balance = BoxParse.S16(ref r, "balance", "Balance", static v => Meaning(v));
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "smhd", payload.Length, 6);
            return null;
        }
        return new SmhdInfo(balance);
    }

    private static string Meaning(short raw) =>
        raw == 0 ? "0 (centre)" : (raw / 256.0).ToString("0.###", CultureInfo.InvariantCulture) + (raw < 0 ? " (towards the left)" : " (towards the right)");
}

/// <summary>Video media header: composition mode and the colour used by some modes.</summary>
internal sealed record VmhdInfo(ushort GraphicsMode, ushort OpColorRed, ushort OpColorGreen, ushort OpColorBlue);

/// <summary>Parser for <c>vmhd</c> (video media header; full box, version 0, flags are 1 by definition).</summary>
internal static class VmhdBox
{
    public const int Size = 12;

    public static VmhdInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("vmhd", "Video media header");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "vmhd", payload.Length, 0, out _, out _))
        {
            r.Leave();
            return null;
        }
        var mode = BoxParse.U16(ref r, "graphicsmode", "Graphics mode", static v => v == 0 ? "copy (draw the picture as it is)" : "composition mode other than plain copy");
        r.Enter("opcolor", "Operation colour");
        var red = r.U16("red", "Red");
        var green = r.U16("green", "Green");
        var blue = r.U16("blue", "Blue");
        r.Leave();
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "vmhd", payload.Length, Size);
            return null;
        }
        return new VmhdInfo(mode, red, green, blue);
    }
}

/// <summary>Null media header: a track whose media needs no type-specific header.</summary>
internal sealed record NmhdInfo(byte Version, uint Flags);

/// <summary>Parser for <c>nmhd</c> (null media header; a full box with no further fields).</summary>
internal static class NmhdBox
{
    public static NmhdInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("nmhd", "Null media header");
        var ok = BoxParse.FullBoxHeader(ref r, ctx, "nmhd", payload.Length, 0, out var version, out var flags);
        r.Leave();
        return ok ? new NmhdInfo(version, flags) : null;
    }
}

/// <summary>Hint media header: packet size and bit rate statistics of a hint track.</summary>
internal sealed record HmhdInfo(ushort MaxPduSize, ushort AvgPduSize, uint MaxBitrate, uint AvgBitrate);

/// <summary>Parser for <c>hmhd</c> (hint media header; full box, version 0).</summary>
internal static class HmhdBox
{
    public const int Size = 20;
    private const int Essential = 16;

    public static HmhdInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("hmhd", "Hint media header");
        if (!BoxParse.FullBoxHeader(ref r, ctx, "hmhd", payload.Length, 0, out _, out _))
        {
            r.Leave();
            return null;
        }
        var maxPdu = r.U16("maxPDUsize", "Largest packet");
        var avgPdu = r.U16("avgPDUsize", "Average packet");
        var maxBitrate = BoxParse.U32(ref r, "maxbitrate", "Maximum bit rate", static v => BtrtBox.Rate(v));
        var avgBitrate = BoxParse.U32(ref r, "avgbitrate", "Average bit rate", static v => BtrtBox.Rate(v));
        r.Leave();
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "hmhd", payload.Length, Essential);
            return null;
        }
        return new HmhdInfo(maxPdu, avgPdu, maxBitrate, avgBitrate);
    }
}
