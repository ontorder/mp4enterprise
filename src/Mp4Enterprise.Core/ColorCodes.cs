namespace Mp4Enterprise.Core;

/// <summary>
/// ITU-T H.273 (ISO/IEC 23091-2) code points used by AVC/HEVC VUI, MP4 <c>colr</c>/<c>nclx</c> and HDR signalling.
/// Names are for display only; classification helpers carry the validation semantics.
/// </summary>
public static class ColorCodes
{
    public const int Unspecified = 2;

    public static string PrimariesName(int value) => value switch
    {
        1 => "ITU-R BT.709",
        2 => "Unspecified",
        4 => "ITU-R BT.470 System M",
        5 => "ITU-R BT.470 System B,G / BT.601 625-line",
        6 => "SMPTE 170M / BT.601 525-line",
        7 => "SMPTE 240M",
        8 => "Generic film (Illuminant C)",
        9 => "ITU-R BT.2020 / BT.2100",
        10 => "SMPTE ST 428-1 (CIE 1931 XYZ)",
        11 => "SMPTE RP 431-2 (DCI-P3)",
        12 => "SMPTE EG 432-1 (Display P3)",
        22 => "EBU Tech 3213-E",
        _ => $"Reserved ({value})"
    };

    public static string TransferName(int value) => value switch
    {
        1 => "ITU-R BT.709",
        2 => "Unspecified",
        4 => "Gamma 2.2 (BT.470 System M)",
        5 => "Gamma 2.8 (BT.470 System B,G)",
        6 => "SMPTE 170M / BT.601",
        7 => "SMPTE 240M",
        8 => "Linear",
        9 => "Logarithmic 100:1",
        10 => "Logarithmic 316.2:1",
        11 => "IEC 61966-2-4 (xvYCC)",
        12 => "ITU-R BT.1361 extended gamut",
        13 => "IEC 61966-2-1 (sRGB / sYCC)",
        14 => "ITU-R BT.2020 10-bit",
        15 => "ITU-R BT.2020 12-bit",
        16 => "SMPTE ST 2084 (PQ)",
        17 => "SMPTE ST 428-1",
        18 => "ARIB STD-B67 (HLG)",
        _ => $"Reserved ({value})"
    };

    public static string MatrixName(int value) => value switch
    {
        0 => "Identity (GBR / RGB)",
        1 => "ITU-R BT.709",
        2 => "Unspecified",
        4 => "US FCC 73.682",
        5 => "ITU-R BT.470 System B,G / BT.601 625-line",
        6 => "SMPTE 170M / BT.601 525-line",
        7 => "SMPTE 240M",
        8 => "YCgCo",
        9 => "ITU-R BT.2020 non-constant luminance",
        10 => "ITU-R BT.2020 constant luminance",
        11 => "SMPTE ST 2085 (Y'D'zD'x)",
        12 => "Chromaticity-derived non-constant luminance",
        13 => "Chromaticity-derived constant luminance",
        14 => "ITU-R BT.2100 ICtCp",
        _ => $"Reserved ({value})"
    };

    public static bool IsReservedPrimaries(int value) => PrimariesName(value).StartsWith("Reserved", StringComparison.Ordinal);
    public static bool IsReservedTransfer(int value) => TransferName(value).StartsWith("Reserved", StringComparison.Ordinal);
    public static bool IsReservedMatrix(int value) => MatrixName(value).StartsWith("Reserved", StringComparison.Ordinal);

    public static bool IsPq(int transfer) => transfer == 16;
    public static bool IsHlg(int transfer) => transfer == 18;
    public static bool IsHdrTransfer(int transfer) => transfer is 16 or 18;
    public static bool IsBt2020Primaries(int primaries) => primaries == 9;

    public static string RangeName(bool fullRange) => fullRange ? "Full range (0-255 for 8-bit)" : "Limited range (16-235 luma for 8-bit)";
}
