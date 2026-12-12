using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>Why the SEI parser stopped before the end of the data it was given. The parser judges nothing; whoever knows whether the NAL unit was complete does.</summary>
internal enum AvcSeiStop
{
    /// <summary>Every message was read.</summary>
    None,
    /// <summary>More messages than the parser lists (a limit of the tool, not a defect of the file).</summary>
    MessageLimit,
    /// <summary>A message declares more bytes than the data holds, or its type or size field runs past the data.</summary>
    SizeBeyondData,
    /// <summary>A payload is shorter than the fields its type requires.</summary>
    PayloadShort
}

/// <summary>
/// Receives the colour, HDR and producer values of SEI messages one by one, in bitstream order, as they are parsed. Nothing is
/// buffered for them in <see cref="AvcSeiInfo"/>, so a sample with thousands of messages costs no more than one.
/// </summary>
internal interface IAvcSeiValues
{
    void Mastering(MasteringDisplay value);
    void ContentLight(ContentLightLevel value);
    void PreferredTransfer(int value);
    /// <param name="text">The x264 settings text, at most <see cref="AvcSeiParser.MaxText"/> characters.</param>
    /// <param name="cut">The message holds more text than that; <paramref name="text"/> is its beginning.</param>
    void EncoderText(string text, bool cut);
    /// <summary>The UUID of a user_data_unregistered message that is not x264's.</summary>
    void ForeignUserData(string uuid);
}

/// <summary>What one SEI NAL unit says, collected leniently: malformed SEI never produces a finding here, it only stops the parse and leaves the cause in <see cref="Stop"/>.</summary>
internal sealed class AvcSeiInfo
{
    public int MessageCount { get; set; }
    /// <summary>Bit n is set when a message of payload type n (0..63) was seen.</summary>
    public ulong TypeMask { get; set; }
    /// <summary>Bit 0 is set for payload type 137 (mastering display), bit 1 for 144 (content light level), bit 2 for 147 (alternative transfer).</summary>
    public byte HdrTypeMask { get; set; }
    public bool OtherTypes { get; set; }
    /// <summary>Why the parse ended early; <see cref="AvcSeiStop.None"/> when it did not.</summary>
    public AvcSeiStop Stop { get; set; }
    /// <summary>Payload type and size of the message the parse stopped at (<see cref="AvcSeiStop.SizeBeyondData"/>, <see cref="AvcSeiStop.PayloadShort"/>); -1 when its header could not be read.</summary>
    public long StopType { get; set; } = -1;
    public long StopSize { get; set; } = -1;
    public bool RecoveryPoint { get; set; }
    public uint RecoveryFrameCnt { get; set; }
    public bool ExactMatch { get; set; }
    public bool BrokenLink { get; set; }
    public MasteringDisplay? Mastering { get; set; }
    public ContentLightLevel? ContentLight { get; set; }
    public int PreferredTransfer { get; set; } = -1;
    /// <summary>The text of the first x264 user_data_unregistered message ("x264 - core 165 r3222 ... - options: ..."), when present.</summary>
    public string? X264Banner { get; set; }
    /// <summary>The message of <see cref="X264Banner"/> holds more than <see cref="AvcSeiParser.MaxText"/> characters; the text is its beginning.</summary>
    public bool X264BannerCut { get; set; }
    /// <summary>An ATSC A/53 "GA94" caption payload (ITU-T T.35) was seen.</summary>
    public bool Atsc1Captions { get; set; }
    public int PicStruct { get; set; } = -1;
    /// <summary>The UUID of the first user_data_unregistered message that is not x264's, as text.</summary>
    public string? OtherUserDataUuid { get; set; }

    public bool Has(int payloadType) => payloadType is >= 0 and < 64 && (TypeMask & (1UL << payloadType)) != 0;

    public void Reset()
    {
        MessageCount = 0;
        TypeMask = 0;
        HdrTypeMask = 0;
        OtherTypes = false;
        Stop = AvcSeiStop.None;
        StopType = -1;
        StopSize = -1;
        RecoveryPoint = false;
        RecoveryFrameCnt = 0;
        ExactMatch = false;
        BrokenLink = false;
        Mastering = null;
        ContentLight = null;
        PreferredTransfer = -1;
        X264Banner = null;
        X264BannerCut = false;
        Atsc1Captions = false;
        PicStruct = -1;
        OtherUserDataUuid = null;
    }
}

internal static class AvcSeiParser
{
    public const int PicTiming = 1;
    public const int ItuT35 = 4;
    public const int UserDataUnregistered = 5;
    public const int RecoveryPoint = 6;
    public const int MasteringDisplayColourVolume = 137;
    public const int ContentLightLevelInfo = 144;
    public const int AlternativeTransfer = 147;

    /// <summary>Messages read from one NAL unit; the rest is not looked at (<see cref="AvcSeiStop.MessageLimit"/>).</summary>
    public const int MaxMessages = 64;
    /// <summary>Characters kept of one user data text; a longer text is cut and reported as cut.</summary>
    public const int MaxText = 4096;

    /// <summary>
    /// Parses the RBSP of an SEI NAL unit (the bytes after the NAL header). <paramref name="sps"/> is only needed to read the picture
    /// timing message. <paramref name="values"/> gets every colour, HDR and producer value in bitstream order.
    /// </summary>
    public static void Parse(AvcSeiInfo info, ReadOnlySpan<byte> rbsp, AvcSps? sps = null, FieldRecorder? recorder = null,
        long baseOffset = -1, ReadOnlySpan<int> removals = default, IAvcSeiValues? values = null)
    {
        info.Reset();
        var bits = new AvcBits(rbsp, recorder, baseOffset, removals);
        while (bits.BitsRemaining >= 16 && bits.MoreRbspData())
        {
            if (info.MessageCount == MaxMessages)
            {
                info.Stop = AvcSeiStop.MessageLimit;
                bits.Note($"further SEI messages are not shown (the first {MaxMessages} are listed)");
                return;
            }
            info.MessageCount++;

            var typeStart = bits.BitPosition;
            var type = ReadVariable(ref bits);
            if (bits.Recording) bits.RecordSince(typeStart, "payload_type", "payload_type", Fmt.Dec(type), AvcNames.SeiPayloadType(type));
            var sizeStart = bits.BitPosition;
            var size = ReadVariable(ref bits);
            if (bits.Recording) bits.RecordSince(sizeStart, "payload_size", "payload_size", Fmt.Dec(size));
            if (bits.Failed || size > bits.BitsRemaining / 8)
            {
                info.Stop = AvcSeiStop.SizeBeyondData;
                if (!bits.Failed)
                {
                    info.StopType = type;
                    info.StopSize = size;
                }
                return;
            }

            if (type < 64) info.TypeMask |= 1UL << (int)type;
            else if (HdrBit(type) is var hdr and not 0) info.HdrTypeMask |= hdr;
            else info.OtherTypes = true;

            var payloadStart = bits.BitPosition;
            var payloadEnd = payloadStart + size * 8;
            if (!ParsePayload(info, ref bits, (int)Math.Min(type, int.MaxValue), (int)size, sps, values) || bits.Failed || bits.BitPosition > payloadEnd)
            {
                info.Stop = AvcSeiStop.PayloadShort;
                info.StopType = type;
                info.StopSize = size;
                return;
            }
            bits.Skip(payloadEnd - bits.BitPosition);
        }
    }

    private static byte HdrBit(long type) => type switch
    {
        MasteringDisplayColourVolume => 1,
        ContentLightLevelInfo => 2,
        AlternativeTransfer => 4,
        _ => 0,
    };

    private static long ReadVariable(ref AvcBits bits)
    {
        long value = 0;
        while (!bits.Failed)
        {
            var b = bits.Bits(8);
            value += b;
            if (b != 0xFF || value > int.MaxValue) break;
        }
        return value;
    }

    /// <returns>False when the payload is shorter than its own syntax needs.</returns>
    private static bool ParsePayload(AvcSeiInfo info, ref AvcBits bits, int type, int size, AvcSps? sps, IAvcSeiValues? values)
    {
        switch (type)
        {
            case PicTiming:
                return ParsePicTiming(info, ref bits, size, sps);
            case ItuT35:
                return ParseT35(info, ref bits, size);
            case UserDataUnregistered:
                return ParseUnregistered(info, ref bits, size, values);
            case RecoveryPoint:
                info.RecoveryFrameCnt = bits.Ue("recovery_frame_cnt", "recovery_frame_cnt");
                info.ExactMatch = bits.Flag("exact_match_flag", "exact_match_flag");
                info.BrokenLink = bits.Flag("broken_link_flag", "broken_link_flag");
                bits.U(2, "changing_slice_group_idc", "changing_slice_group_idc");
                info.RecoveryPoint = !bits.Failed;
                return !bits.Failed;
            case MasteringDisplayColourVolume:
                // Ten values in 24 bytes. A shorter payload does not hold them: nothing is read from it and the caller hears why.
                if (size < 24) return false;
                return ParseMastering(info, ref bits, values);
            case ContentLightLevelInfo:
                if (size < 4) return false;
                var maxCll = (ushort)bits.U(16, "max_content_light_level", "max_content_light_level");
                var maxFall = (ushort)bits.U(16, "max_pic_average_light_level", "max_pic_average_light_level");
                if (bits.Failed) return false;
                info.ContentLight = new ContentLightLevel(maxCll, maxFall);
                values?.ContentLight(info.ContentLight.Value);
                return true;
            case AlternativeTransfer:
                if (size < 1) return false;
                var preferred = (int)bits.U(8, "preferred_transfer_characteristics", "preferred_transfer_characteristics", AvcNames.TransferCharacteristics);
                if (bits.Failed) return false;
                info.PreferredTransfer = preferred;
                values?.PreferredTransfer(preferred);
                return true;
            default:
                return true;
        }
    }

    /// <summary>
    /// The syntax of this message depends on the SPS: the HRD lengths and pic_struct_present_flag of its VUI. It is read only when that
    /// part of the VUI was read, and only when the fields fit the payload: the SPS at hand is the one of the picture before or the first
    /// one known, which need not be the one in force for this access unit, so a payload that does not fit says nothing about the file.
    /// A message that is not read is skipped; nothing is derived from it.
    /// </summary>
    private static bool ParsePicTiming(AvcSeiInfo info, ref AvcBits bits, int size, AvcSps? sps)
    {
        var vui = sps?.Vui;
        if (vui is null || !vui.Has(AvcVuiPart.PicStruct)) return true;
        var hrd = vui.NalHrd ?? vui.VclHrd;
        long needed = (hrd is null ? 0 : hrd.CpbRemovalDelayLength + hrd.DpbOutputDelayLength) + (vui.PicStructPresent ? 4 : 0);
        if (needed > size * 8L) return true;
        if (hrd is not null)
        {
            bits.U(hrd.CpbRemovalDelayLength, "cpb_removal_delay", "cpb_removal_delay");
            bits.U(hrd.DpbOutputDelayLength, "dpb_output_delay", "dpb_output_delay");
        }
        if (vui.PicStructPresent)
        {
            var value = (int)bits.U(4, "pic_struct", "pic_struct", AvcNames.PicStruct);
            if (!bits.Failed) info.PicStruct = value;
        }
        return !bits.Failed;
    }

    private static bool ParseT35(AvcSeiInfo info, ref AvcBits bits, int size)
    {
        var country = bits.U(8, "itu_t_t35_country_code", "itu_t_t35_country_code");
        if (country == 0xFF) bits.U(8, "itu_t_t35_country_code_extension_byte", "itu_t_t35_country_code_extension_byte");
        if (bits.Failed) return false;
        if (country == 0xB5 && size >= 7)
        {
            var provider = bits.U(16, "itu_t_t35_provider_code", "itu_t_t35_provider_code");
            if (provider == 0x31 && size >= 8)
            {
                var identifier = bits.U(32, "user_identifier", "user_identifier");
                if (identifier == 0x47413934) info.Atsc1Captions = true;
            }
        }
        return !bits.Failed;
    }

    private static bool ParseUnregistered(AvcSeiInfo info, ref AvcBits bits, int size, IAvcSeiValues? values)
    {
        // The UUID alone is 16 bytes.
        if (size < 16) return false;
        var start = bits.BitPosition;
        var a = bits.Bits(32);
        var b = bits.Bits(32);
        var c = bits.Bits(32);
        var d = bits.Bits(32);
        if (bits.Failed) return false;
        var isX264 = a == 0xDC45E9BD && b == 0xE6D948B7 && c == 0x962CD820 && d == 0xD923EEEF;
        if (!isX264 && (values is not null || info.OtherUserDataUuid is null || bits.Recording))
        {
            var uuid = $"{a:x8}-{b >> 16:x4}-{b & 0xFFFF:x4}-{c >> 16:x4}-{c & 0xFFFF:x4}{d:x8}";
            info.OtherUserDataUuid ??= uuid;
            values?.ForeignUserData(uuid);
            if (bits.Recording) bits.RecordSince(start, "uuid_iso_iec_11578", "uuid_iso_iec_11578", uuid);
        }
        else if (bits.Recording)
        {
            bits.RecordSince(start, "uuid_iso_iec_11578", "uuid_iso_iec_11578", $"{a:x8}-{b >> 16:x4}-{b & 0xFFFF:x4}-{c >> 16:x4}-{c & 0xFFFF:x4}{d:x8}", isX264 ? "x264 encoder settings" : null);
        }
        var rest = Math.Min(size - 16, MaxText);
        if (rest <= 0) return true;
        var text = bits.Text(rest, "user_data_payload_byte", "user_data_payload_byte");
        if (bits.Failed) return false;
        if (!isX264 || text.Length == 0) return true;
        // The text is cut at MaxText characters; a longer one is kept cut and says so wherever it is shown.
        var cut = size - 16 > MaxText;
        var banner = text.TrimEnd('\0');
        if (info.X264Banner is null)
        {
            info.X264Banner = banner;
            info.X264BannerCut = cut;
        }
        values?.EncoderText(banner, cut);
        return true;
    }

    private static bool ParseMastering(AvcSeiInfo info, ref AvcBits bits, IAvcSeiValues? values)
    {
        var x = new int[3];
        var y = new int[3];
        for (var i = 0; i < 3; i++)
        {
            x[i] = (int)bits.U(16, "display_primaries_x", bits.Recording ? $"display_primaries_x[{i}]" : "");
            y[i] = (int)bits.U(16, "display_primaries_y", bits.Recording ? $"display_primaries_y[{i}]" : "");
        }
        var whiteX = (int)bits.U(16, "white_point_x", "white_point_x");
        var whiteY = (int)bits.U(16, "white_point_y", "white_point_y");
        var max = bits.U(32, "max_display_mastering_luminance", "max_display_mastering_luminance");
        var min = bits.U(32, "min_display_mastering_luminance", "min_display_mastering_luminance");
        if (bits.Failed) return false;
        info.Mastering = new MasteringDisplay(x, y, whiteX, whiteY, max, min);
        values?.Mastering(info.Mastering);
        return true;
    }
}
