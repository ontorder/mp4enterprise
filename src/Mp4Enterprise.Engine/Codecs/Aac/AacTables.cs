using System.Globalization;

namespace Mp4Enterprise.Engine.Codecs.Aac;

/// <summary>Constants and names from ISO/IEC 14496-3 (audio) and 14496-1 (descriptors) that the AAC code needs.</summary>
internal static class AacTables
{
    public const int EscapeObjectType = 31;
    public const int ExplicitRateIndex = 15;

    public const byte ObjectTypeMpeg4Audio = 0x40;
    public const byte ObjectTypeMpeg2AacMain = 0x66;
    public const byte ObjectTypeMpeg2AacLc = 0x67;
    public const byte ObjectTypeMpeg2AacSsr = 0x68;
    public const byte ObjectTypeMpeg2Audio = 0x69;
    public const byte ObjectTypeMpeg1Audio = 0x6B;

    /// <summary>Sampling frequencies for samplingFrequencyIndex 0..12; 13 and 14 are reserved and 15 announces an explicit 24-bit rate.</summary>
    public static ReadOnlySpan<int> SamplingRates => [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    /// <summary>Channels for channelConfiguration 0..14. 0 means the channels are listed in a program_config_element; 8..10 are reserved.</summary>
    public static ReadOnlySpan<byte> ChannelsByConfig => [0, 1, 2, 3, 4, 5, 6, 8, 0, 0, 0, 7, 8, 24, 8];

    public static int SamplingRateOfIndex(int index) => (uint)index < (uint)SamplingRates.Length ? SamplingRates[index] : 0;

    public static int ChannelsOfConfig(int config) => (uint)config < (uint)ChannelsByConfig.Length ? ChannelsByConfig[config] : 0;

    public static bool IsReservedChannelConfig(int config) => config is 8 or 9 or 10 || config >= 15;

    /// <summary>Audio object types whose AudioSpecificConfig this code reads in full (the GASpecificConfig family).</summary>
    public static bool HasGaSpecificConfig(int objectType) =>
        objectType is 1 or 2 or 3 or 4 or 6 or 7 or 17 or 19 or 20 or 21 or 22 or 23;

    /// <summary>Audio object types for which the container-level checks (frame duration, packet size) are meaningful.</summary>
    public static bool IsAnalysed(int objectType) => objectType is 1 or 2 or 3 or 4 or 17 or 23 or 39;

    /// <summary>The object types of the classic AAC family whose raw_data_block starts with an id_syn_ele.</summary>
    public static bool HasRawDataBlock(int objectType) => objectType is 1 or 2 or 3 or 4;

    public static string ObjectTypeName(int objectType) => objectType switch
    {
        0 => "Null (not allowed)",
        1 => "AAC Main",
        2 => "AAC-LC",
        3 => "AAC SSR",
        4 => "AAC LTP",
        5 => "SBR",
        6 => "AAC scalable",
        7 => "TwinVQ",
        8 => "CELP",
        9 => "HVXC",
        12 => "TTSI",
        13 => "Main synthetic",
        14 => "Wavetable synthesis",
        15 => "General MIDI",
        16 => "Algorithmic synthesis and audio effects",
        17 => "ER AAC-LC",
        19 => "ER AAC LTP",
        20 => "ER AAC scalable",
        21 => "ER TwinVQ",
        22 => "ER BSAC",
        23 => "ER AAC-LD",
        24 => "ER CELP",
        25 => "ER HVXC",
        26 => "ER HILN",
        27 => "ER parametric",
        28 => "SSC",
        29 => "PS",
        30 => "MPEG Surround",
        32 => "MPEG-1 Layer 1",
        33 => "MPEG-1 Layer 2",
        34 => "MPEG-1 Layer 3",
        35 => "DST",
        36 => "ALS",
        37 => "SLS",
        38 => "SLS (non-core)",
        39 => "ER AAC-ELD",
        40 => "SMR simple",
        41 => "SMR main",
        42 => "USAC",
        43 => "SAOC",
        44 => "LD MPEG Surround",
        _ => "reserved"
    };

    /// <summary>The channel layout in plain words, from the standard notation front/back.LFE; empty when the configuration has none.</summary>
    public static string ChannelLayoutName(int config) => config switch
    {
        1 => "mono (1/0)",
        2 => "stereo (2/0)",
        3 => "3.0 (3/0)",
        4 => "4.0 (3/1)",
        5 => "5.0 (3/2)",
        6 => "5.1 (3/2.1)",
        7 => "7.1 (5/2.1)",
        11 => "6.1 (3/3.1)",
        12 => "7.1 (3/2/2.1)",
        13 => "22.2 (24 channels)",
        14 => "7.1 (3/2.1 with 2/0 height)",
        _ => ""
    };

    public static string ChannelsText(int channels) => channels switch
    {
        <= 0 => "unknown",
        1 => "mono",
        2 => "stereo",
        _ => channels.ToString(CultureInfo.InvariantCulture) + " channels"
    };

    public static string RateText(int hertz)
    {
        if (hertz <= 0) return "unknown";
        return hertz % 1000 == 0
            ? (hertz / 1000).ToString(CultureInfo.InvariantCulture) + " kHz"
            : (hertz / 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + " kHz";
    }

    public static string ObjectTypeIndicationName(byte indication) => indication switch
    {
        0x20 => "MPEG-4 Visual",
        0x21 => "H.264 video",
        0x23 => "H.265 video",
        0x40 => "MPEG-4 Audio (ISO/IEC 14496-3)",
        0x66 => "MPEG-2 AAC Main",
        0x67 => "MPEG-2 AAC Low Complexity",
        0x68 => "MPEG-2 AAC Scalable Sampling Rate",
        0x69 => "MPEG-2 Audio (ISO/IEC 13818-3, MP3 family)",
        0x6B => "MPEG-1 Audio (ISO/IEC 11172-3, MP3)",
        0xAD => "Opus audio",
        0x00 => "forbidden",
        _ => "other object type"
    };

    public static string StreamTypeName(int streamType) => streamType switch
    {
        0x01 => "object descriptor stream",
        0x02 => "clock reference stream",
        0x03 => "scene description stream",
        0x04 => "visual stream",
        0x05 => "audio stream",
        0x06 => "MPEG-7 stream",
        0x07 => "IPMP stream",
        0x08 => "object content info stream",
        0x09 => "MPEG-J stream",
        0x0A => "interaction stream",
        0x0B => "IPMP tool stream",
        0x0C => "font data stream",
        0x0D => "streaming text",
        >= 0x20 and <= 0x3F => "user private",
        _ => "unknown"
    };

    public static string ElementName(int idSynEle) => idSynEle switch
    {
        0 => "single channel element (SCE)",
        1 => "channel pair element (CPE)",
        2 => "coupling channel element (CCE)",
        3 => "LFE channel element (LFE)",
        4 => "data stream element (DSE)",
        5 => "program config element (PCE)",
        6 => "fill element (FIL)",
        7 => "end of block (END)",
        _ => "unknown"
    };

    /// <summary>"3.5 kbit/s", "23.793 kbit/s", "1.2 Mbit/s".</summary>
    public static string BitRateText(double bitsPerSecond)
    {
        if (bitsPerSecond >= 1_000_000) return (bitsPerSecond / 1_000_000).ToString("0.###", CultureInfo.InvariantCulture) + " Mbit/s";
        return (bitsPerSecond / 1000).ToString("0.###", CultureInfo.InvariantCulture) + " kbit/s";
    }
}
