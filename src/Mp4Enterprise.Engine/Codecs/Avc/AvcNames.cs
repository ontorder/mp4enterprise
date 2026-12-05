using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>Plain-language names for coded values. The functions taking a <see cref="long"/> are used as row meanings and only run while recording.</summary>
internal static class AvcNames
{
    /// <summary>Profiles whose SPS starts with chroma_format_idc (7.3.2.1.1). 144 is the removed High 4:4:4 profile; FFmpeg (h264_ps.c) parses it this way too.</summary>
    public static bool HasChromaSyntax(int profileIdc) =>
        profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135 or 144;

    public static bool IsKnownProfile(int profileIdc) => HasChromaSyntax(profileIdc) || profileIdc is 66 or 77 or 88;

    public static string? Profile(long value) => value switch
    {
        66 => "Baseline",
        77 => "Main",
        88 => "Extended",
        100 => "High",
        110 => "High 10",
        122 => "High 4:2:2",
        244 => "High 4:4:4 Predictive",
        44 => "CAVLC 4:4:4 Intra",
        83 => "Scalable Baseline",
        86 => "Scalable High",
        118 => "Multiview High",
        128 => "Stereo High",
        134 => "MFC High",
        135 => "MFC Depth High",
        138 => "Multiview Depth High",
        139 => "Enhanced Multiview Depth High",
        144 => "High 4:4:4 (removed from the standard)",
        _ => $"reserved ({value})"
    };

    /// <summary>Profile name refined by the constraint flags (Constrained Baseline, intra-only variants).</summary>
    public static string ProfileName(int profileIdc, int constraintFlags)
    {
        var set1 = (constraintFlags & 0x40) != 0;
        var set3 = (constraintFlags & 0x10) != 0;
        var set4 = (constraintFlags & 0x08) != 0;
        var set5 = (constraintFlags & 0x04) != 0;
        return profileIdc switch
        {
            66 when set1 => "Constrained Baseline",
            100 when set4 && set5 => "Constrained High",
            100 when set4 => "Progressive High",
            100 when set3 => "High (intra-only flag)",
            110 when set3 => "High 10 Intra",
            110 when set4 => "Progressive High 10",
            122 when set3 => "High 4:2:2 Intra",
            244 when set3 => "High 4:4:4 Intra",
            _ => Profile(profileIdc) ?? "unknown"
        };
    }

    public static string Level(int levelIdc, int profileIdc, int constraintFlags)
    {
        var set3 = (constraintFlags & 0x10) != 0;
        if (levelIdc == 9) return "1b";
        if (levelIdc == 11 && set3 && profileIdc is 66 or 77 or 88) return "1b";
        return levelIdc <= 0 ? "0 (invalid)" : $"{levelIdc / 10}.{levelIdc % 10}";
    }

    public static string? LevelIdc(long value) => value switch
    {
        0 => "invalid (level 0 does not exist)",
        9 => "level 1b",
        11 => "level 1.1 (level 1b instead when constraint_set3_flag is set in Baseline, Main or Extended)",
        < 0 or > 255 => null,
        _ => $"level {value / 10}.{value % 10}"
    };

    public static string? ChromaFormat(long value) => value switch
    {
        0 => "monochrome (4:0:0)",
        1 => "4:2:0",
        2 => "4:2:2",
        3 => "4:4:4",
        _ => $"reserved ({value})"
    };

    public static string? PocType(long value) => value switch
    {
        0 => "order count sent as a counter that wraps (pic_order_cnt_lsb)",
        1 => "order count derived from a cycle of offsets in the SPS",
        2 => "output order equals decoding order (no B-frame reordering)",
        _ => $"reserved ({value})"
    };

    public static string? AspectRatioIdc(long value) => value switch
    {
        0 => "unspecified",
        1 => "1:1 (square pixels)",
        2 => "12:11",
        3 => "10:11",
        4 => "16:11",
        5 => "40:33",
        6 => "24:11",
        7 => "20:11",
        8 => "32:11",
        9 => "80:33",
        10 => "18:11",
        11 => "15:11",
        12 => "64:33",
        13 => "160:99",
        14 => "4:3",
        15 => "3:2",
        16 => "2:1",
        255 => "Extended_SAR (sar_width:sar_height follow)",
        _ => $"reserved ({value})"
    };

    public static (int Width, int Height)? SampleAspectRatio(int aspectRatioIdc) => aspectRatioIdc switch
    {
        1 => (1, 1),
        2 => (12, 11),
        3 => (10, 11),
        4 => (16, 11),
        5 => (40, 33),
        6 => (24, 11),
        7 => (20, 11),
        8 => (32, 11),
        9 => (80, 33),
        10 => (18, 11),
        11 => (15, 11),
        12 => (64, 33),
        13 => (160, 99),
        14 => (4, 3),
        15 => (3, 2),
        16 => (2, 1),
        _ => null
    };

    public static string? VideoFormat(long value) => value switch
    {
        0 => "component",
        1 => "PAL",
        2 => "NTSC",
        3 => "SECAM",
        4 => "MAC",
        5 => "unspecified",
        _ => $"reserved ({value})"
    };

    public static string? ColourPrimaries(long value) => ColorCodes.PrimariesName((int)value);
    public static string? TransferCharacteristics(long value) => ColorCodes.TransferName((int)value);
    public static string? MatrixCoefficients(long value) => ColorCodes.MatrixName((int)value);

    public static string? SliceType(long value) => value switch
    {
        0 => "P (predicted from earlier pictures)",
        1 => "B (predicted from earlier and later pictures)",
        2 => "I (intra only)",
        3 => "SP (switching P)",
        4 => "SI (switching I)",
        5 => "P, and every slice of this picture is P",
        6 => "B, and every slice of this picture is B",
        7 => "I, and every slice of this picture is I",
        8 => "SP, and every slice of this picture is SP",
        9 => "SI, and every slice of this picture is SI",
        _ => $"invalid ({value})"
    };

    public static string? PrimaryPicType(long value) => value switch
    {
        0 => "I slices only",
        1 => "I and P slices",
        2 => "I, P and B slices",
        3 => "SI slices only",
        4 => "SI and SP slices",
        5 => "I and SI slices",
        6 => "I, SI, P and SP slices",
        7 => "I, SI, P, SP and B slices",
        _ => $"reserved ({value})"
    };

    public static string? Mmco(long value) => value switch
    {
        0 => "end of the list",
        1 => "mark a short-term picture as unused",
        2 => "mark a long-term picture as unused",
        3 => "turn a short-term picture into a long-term one",
        4 => "set the maximum long-term index",
        5 => "mark all pictures as unused and restart numbering (MMCO 5)",
        6 => "make the current picture long-term",
        _ => $"invalid ({value})"
    };

    public static string? ModificationIdc(long value) => value switch
    {
        0 => "move a short-term picture to the front (subtract)",
        1 => "move a short-term picture to the front (add)",
        2 => "move a long-term picture to the front",
        3 => "end of the list",
        _ => $"invalid ({value})"
    };

    public static string? PicStruct(long value) => value switch
    {
        0 => "frame",
        1 => "top field",
        2 => "bottom field",
        3 => "top field, then bottom field",
        4 => "bottom field, then top field",
        5 => "top, bottom, top field repeated",
        6 => "bottom, top, bottom field repeated",
        7 => "frame shown twice",
        8 => "frame shown three times",
        _ => $"reserved ({value})"
    };

    public static string? WeightedBipredIdc(long value) => value switch
    {
        0 => "default weighting",
        1 => "explicit weights",
        2 => "implicit weights",
        _ => $"reserved ({value})"
    };

    public static string? DisableDeblocking(long value) => value switch
    {
        0 => "deblocking filter on",
        1 => "deblocking filter off",
        2 => "deblocking filter on, except across slice edges",
        _ => $"invalid ({value})"
    };

    public static string? SliceGroupMapType(long value) => value switch
    {
        0 => "interleaved runs",
        1 => "dispersed",
        2 => "foreground rectangles with a leftover group",
        3 => "box-out",
        4 => "raster scan",
        5 => "wipe",
        6 => "explicit map",
        _ => $"invalid ({value})"
    };

    public static string? NalRefIdc(long value) => value == 0 ? "not used as a reference" : "used as a reference (or carries parameter data)";

    public static string? NalUnitType(long value) => AvcNal.Name((int)value);

    public static string? LengthSizeMinusOne(long value) => value switch
    {
        0 => "NAL length prefix is 1 byte",
        1 => "NAL length prefix is 2 bytes",
        2 => "reserved: NAL length prefix would be 3 bytes",
        3 => "NAL length prefix is 4 bytes",
        _ => null
    };

    public static string? SeiPayloadType(long value) => value switch
    {
        0 => "buffering period",
        1 => "picture timing",
        2 => "pan-scan rectangle",
        3 => "filler payload",
        4 => "user data (ITU-T T.35)",
        5 => "user data (unregistered)",
        6 => "recovery point",
        7 => "decoded reference picture marking repetition",
        8 => "spare picture",
        9 => "scene information",
        10 => "sub-sequence information",
        11 => "sub-sequence layer characteristics",
        12 => "sub-sequence characteristics",
        13 => "full-frame freeze",
        14 => "full-frame freeze release",
        15 => "full-frame snapshot",
        16 => "progressive refinement segment start",
        17 => "progressive refinement segment end",
        18 => "motion-constrained slice group set",
        19 => "film grain characteristics",
        20 => "deblocking filter display preference",
        21 => "stereo video information",
        22 => "post-filter hint",
        23 => "tone mapping information",
        45 => "frame packing arrangement",
        47 => "display orientation",
        137 => "mastering display colour volume",
        144 => "content light level",
        147 => "alternative transfer characteristics",
        _ => null
    };

    public static string YesNo(bool value) => value ? "yes" : "no";
}
