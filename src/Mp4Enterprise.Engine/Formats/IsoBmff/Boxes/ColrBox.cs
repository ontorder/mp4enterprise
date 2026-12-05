using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>Colour information as stored in a <c>colr</c> box. <see cref="HasRangeFlag"/> is false for QuickTime <c>nclc</c>, where the range is implicit.</summary>
internal sealed record ColrInfo(uint ColourType, int Primaries, int Transfer, int Matrix, bool HasRangeFlag, bool FullRange,
    int ReservedBits, int IccLength, bool Truncated)
{
    public bool IsNclx => ColourType == ColrBox.Nclx;
    public bool IsNclc => ColourType == ColrBox.Nclc;
    public bool HasColourCodes => IsNclx || IsNclc;
    public bool IsIcc => ColourType == ColrBox.Prof || ColourType == ColrBox.RIcc;
    public bool AllUnspecified => HasColourCodes && Primaries == 2 && Transfer == 2 && Matrix == 2;
    public string TypeName => Fmt.FourCc(ColourType);
}

/// <summary>Parser for <c>colr</c> (ISO/IEC 14496-12 colour information; QuickTime <c>nclc</c>; ICC profiles are summarised by their header only).</summary>
internal static class ColrBox
{
    public static readonly uint Nclx = Fcc.Of("nclx");
    public static readonly uint Nclc = Fcc.Of("nclc");
    public static readonly uint Prof = Fcc.Of("prof");
    public static readonly uint RIcc = Fcc.Of("rICC");

    public static ColrInfo? Parse(ReadOnlySpan<byte> payload, in BoxContext ctx)
    {
        var r = new FieldReader(payload, ctx.PayloadOffset, ctx.Fields);
        r.Enter("colr", "Colour information");
        var type = BoxParse.FourCc(ref r, "colour_type", "Colour type", static t => TypeMeaning(t));
        if (r.Failed)
        {
            BoxParse.TooShort(ctx, "colr", payload.Length, 4);
            r.Leave();
            return null;
        }

        ColrInfo? info;
        if (type == Nclx || type == Nclc) info = ParseCodes(ref r, ctx, type, payload.Length);
        else if (type == Prof || type == RIcc) info = ParseIcc(ref r, type);
        else
        {
            if (ctx.Findings is not null)
                ctx.Report(BoxRules.VersionUnsupported, $"colr colour_type '{Fmt.FourCc(type)}' is not understood, so its content is not interpreted", ctx.PayloadOffset);
            info = new ColrInfo(type, 0, 0, 0, false, false, 0, payload.Length - 4, false);
        }
        r.Leave();
        return info;
    }

    private static string TypeMeaning(uint type) =>
        type == Nclx ? "on-screen colours (ISO): primaries, transfer, matrix and range"
        : type == Nclc ? "on-screen colours (QuickTime): primaries, transfer and matrix; the range is implicit"
        : type == Prof ? "unrestricted ICC profile"
        : type == RIcc ? "restricted ICC profile"
        : "colour type not known to this tool";

    private static ColrInfo ParseCodes(ref FieldReader r, in BoxContext ctx, uint type, int payloadLength)
    {
        var primaries = BoxParse.U16(ref r, "colour_primaries", "Colour primaries", static v => ColorCodes.PrimariesName(v));
        var transfer = BoxParse.U16(ref r, "transfer_characteristics", "Transfer characteristics", static v => ColorCodes.TransferName(v));
        var matrix = BoxParse.U16(ref r, "matrix_coefficients", "Matrix coefficients", static v => ColorCodes.MatrixName(v));
        var codesRead = !r.Failed;

        var hasRange = type == Nclx;
        var fullRange = false;
        var reserved = 0;
        var rangeOffset = r.Offset;
        if (hasRange && codesRead)
        {
            var packed = BoxParse.QuietByte(ref r);
            if (!r.Failed)
            {
                fullRange = (packed & 0x80) != 0;
                reserved = packed & 0x7F;
                if (r.Recording)
                {
                    BoxParse.Bits(ref r, "full_range_flag", "Full range", packed >> 7, rangeOffset, 0, 1, ColorCodes.RangeName(fullRange));
                    BoxParse.Bits(ref r, "reserved", "Reserved", reserved, rangeOffset, 1, 7, reserved == 0 ? null : "must be 0");
                }
            }
        }

        var truncated = r.Failed;
        var info = new ColrInfo(type, primaries, transfer, matrix, hasRange, fullRange, reserved, 0, truncated);
        if (truncated)
        {
            BoxParse.TooShort(ctx, "colr", payloadLength, hasRange ? 11 : 10, $"colour type '{Fmt.FourCc(type)}'");
            return info;
        }

        if (ctx.Findings is null) return info;
        if (reserved != 0)
            BoxParse.Report(ctx, BoxDescriberRules.ColrInvalid, $"colr nclx reserved bits are 0x{reserved:X2}; the syntax requires 0", rangeOffset, "colr.reserved");
        if (type == Nclx)
        {
            if (ColorCodes.IsReservedPrimaries(primaries))
                BoxParse.Report(ctx, BoxDescriberRules.ColrReservedCode, $"colour_primaries {primaries} is a reserved value", ctx.PayloadOffset + 4, "colr.colour_primaries");
            if (ColorCodes.IsReservedTransfer(transfer))
                BoxParse.Report(ctx, BoxDescriberRules.ColrReservedCode, $"transfer_characteristics {transfer} is a reserved value", ctx.PayloadOffset + 6, "colr.transfer_characteristics");
            if (ColorCodes.IsReservedMatrix(matrix))
                BoxParse.Report(ctx, BoxDescriberRules.ColrReservedCode, $"matrix_coefficients {matrix} is a reserved value", ctx.PayloadOffset + 8, "colr.matrix_coefficients");
        }
        if (info.AllUnspecified)
            BoxParse.Report(ctx, BoxDescriberRules.ColrUnspecified, "colr states primaries, transfer and matrix as 2 (unspecified), so it carries no colour information", ctx.PayloadOffset + 4, "colr.colour_primaries");
        if (type == Nclc)
            BoxParse.Report(ctx, BoxDescriberRules.NclcNoRange, "QuickTime nclc has no range flag, so limited or full range is not stated", ctx.PayloadOffset, "colr.colour_type");
        return info;
    }

    private static ColrInfo ParseIcc(ref FieldReader r, uint type)
    {
        var length = r.Remaining;
        if (length >= 40)
        {
            r.Enter("icc", "ICC profile header");
            r.U32("profile_size", "Profile size", r.Recording ? "bytes the profile declares for itself" : null);
            r.FourCc("preferred_cmm", "Preferred colour management module");
            var versionOffset = r.Offset;
            var version = BoxParse.QuietU32(ref r);
            if (r.Recording)
                r.Recorder!.Field("profile_version", "Profile version",
                    $"{version >> 24}.{(version >> 20) & 0xF}.{(version >> 16) & 0xF}", null, versionOffset, 4);
            r.FourCc("device_class", "Profile class");
            r.FourCc("colour_space", "Data colour space");
            r.FourCc("pcs", "Profile connection space");
            r.Skip(12);
            BoxParse.FourCc(ref r, "signature", "Profile signature", static s => s == Fcc.Of("acsp") ? "valid ICC signature" : "not the ICC signature 'acsp'");
            r.Leave();
        }
        if (r.Remaining > 0) r.Skip(r.Remaining, "icc_profile", "ICC profile data", "the rest of the profile is not interpreted");
        return new ColrInfo(type, 0, 0, 0, false, false, 0, length, false);
    }
}
