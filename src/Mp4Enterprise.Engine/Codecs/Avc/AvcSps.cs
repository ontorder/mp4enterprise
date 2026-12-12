using System.Numerics;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>How far a parser got. Incomplete means the bytes ended (unknown, not wrong); Invalid means a value is provably illegal.</summary>
internal enum AvcParseStatus { Ok, Incomplete, Invalid }

internal enum AvcProblemKind { SpsValue, Vui, Pps }

/// <summary>One provably illegal value found while parsing a parameter set, with a message that carries the numbers.</summary>
internal sealed record AvcProblem(AvcProblemKind Kind, string Message, string FieldPath, Severity Severity = Severity.Error);

/// <summary>hrd_parameters() (E.1.2): only what later parsing and the facts need.</summary>
internal sealed class AvcHrd
{
    public uint CpbCount { get; init; }
    public uint BitRateScale { get; init; }
    public uint CpbSizeScale { get; init; }
    /// <summary>Bit rate of the first CPB specification in bits per second (0 when absent).</summary>
    public long BitRate { get; init; }
    public long CpbSize { get; init; }
    public bool Cbr { get; init; }
    public int InitialCpbRemovalDelayLength { get; init; } = 24;
    public int CpbRemovalDelayLength { get; init; } = 24;
    public int DpbOutputDelayLength { get; init; } = 24;
    public int TimeOffsetLength { get; init; } = 24;
}

/// <summary>
/// The parts of vui_parameters() in the order of the syntax. <see cref="AvcVui.ReadThrough"/> names the last one that was read without
/// the reader running out of bits; every field of the VUI belongs to one part.
/// </summary>
internal enum AvcVuiPart
{
    None,
    AspectRatio,
    Overscan,
    SignalType,
    ChromaLocation,
    Timing,
    Hrd,
    PicStruct,
    Restriction
}

/// <summary>vui_parameters() (E.1.1).</summary>
internal sealed class AvcVui
{
    /// <summary>
    /// How far the VUI was read. A VUI that ends early is tolerated, but the fields of the parts after this one keep initial values that
    /// say "absent" or 0 and were never read: whoever uses a field asks first whether its part was reached (<see cref="Has"/>).
    /// </summary>
    public AvcVuiPart ReadThrough { get; internal set; }

    /// <summary>The fields of <paramref name="part"/> were read from the stream.</summary>
    public bool Has(AvcVuiPart part) => ReadThrough >= part;

    public bool AspectRatioInfoPresent { get; internal set; }
    public int AspectRatioIdc { get; internal set; }
    public int SarWidth { get; internal set; }
    public int SarHeight { get; internal set; }
    public bool OverscanInfoPresent { get; internal set; }
    public bool OverscanAppropriate { get; internal set; }
    public bool VideoSignalTypePresent { get; internal set; }
    public int VideoFormat { get; internal set; } = 5;
    public bool FullRange { get; internal set; }
    public bool ColourDescriptionPresent { get; internal set; }
    public int ColourPrimaries { get; internal set; } = 2;
    public int TransferCharacteristics { get; internal set; } = 2;
    public int MatrixCoefficients { get; internal set; } = 2;
    public bool ChromaLocInfoPresent { get; internal set; }
    public uint ChromaSampleLocTop { get; internal set; }
    public uint ChromaSampleLocBottom { get; internal set; }
    public bool TimingInfoPresent { get; internal set; }
    public uint NumUnitsInTick { get; internal set; }
    public uint TimeScale { get; internal set; }
    public bool FixedFrameRate { get; internal set; }
    public AvcHrd? NalHrd { get; internal set; }
    public AvcHrd? VclHrd { get; internal set; }
    public bool LowDelayHrd { get; internal set; }
    public bool PicStructPresent { get; internal set; }
    public bool BitstreamRestriction { get; internal set; }
    public bool MotionVectorsOverPicBoundaries { get; internal set; }
    public uint MaxBytesPerPicDenom { get; internal set; }
    public uint MaxBitsPerMbDenom { get; internal set; }
    public uint Log2MaxMvLengthHorizontal { get; internal set; }
    public uint Log2MaxMvLengthVertical { get; internal set; }
    public uint MaxNumReorderFrames { get; internal set; }
    public uint MaxDecFrameBuffering { get; internal set; }

    public bool HrdPresent => NalHrd is not null || VclHrd is not null;

    /// <summary>Frames per second when the VUI carries timing_info (time_scale / (2 * num_units_in_tick) for frame-coded video), else 0.</summary>
    public double FramesPerSecond => TimingInfoPresent && NumUnitsInTick != 0 && TimeScale != 0 ? TimeScale / (2.0 * NumUnitsInTick) : 0;
}

/// <summary>A sequence parameter set (7.3.2.1.1) with the derived values the rest of the library needs.</summary>
internal sealed class AvcSps
{
    private static readonly string[] ConstraintIds =
        ["constraint_set0_flag", "constraint_set1_flag", "constraint_set2_flag", "constraint_set3_flag", "constraint_set4_flag", "constraint_set5_flag"];

    private readonly List<AvcProblem> problems = [];

    public AvcParseStatus Status { get; private set; } = AvcParseStatus.Ok;
    public IReadOnlyList<AvcProblem> Problems => problems;
    /// <summary>
    /// The VUI ended before its last field (tolerated by real decoders). What was read stays available; <see cref="AvcVui.ReadThrough"/>
    /// says how far that is, and nothing after it may be shown or tested.
    /// </summary>
    public bool VuiTruncated { get; private set; }
    /// <summary>The complete NAL unit (header byte and escaped payload) this SPS was parsed from, set by whoever stores it.</summary>
    public byte[]? Raw { get; set; }
    /// <summary>File offset of <see cref="Raw"/>[0], or -1.</summary>
    public long Offset { get; set; } = -1;

    public int ProfileIdc { get; private set; }
    /// <summary>The compatibility byte: constraint_set0..5 in the six high bits, reserved_zero_2bits below.</summary>
    public byte ConstraintFlags { get; private set; }
    public int LevelIdc { get; private set; }
    public uint Id { get; private set; }
    public uint ChromaFormatIdc { get; private set; } = 1;
    public bool SeparateColourPlane { get; private set; }
    public int BitDepthLuma { get; private set; } = 8;
    public int BitDepthChroma { get; private set; } = 8;
    public bool TransformBypass { get; private set; }
    public bool ScalingMatrixPresent { get; private set; }
    public int ScalingListsParsed { get; private set; }
    public int Log2MaxFrameNum { get; private set; } = 4;
    public uint PocType { get; private set; }
    public int Log2MaxPocLsb { get; private set; } = 4;
    public bool DeltaPicOrderAlwaysZero { get; private set; }
    public int OffsetForNonRefPic { get; private set; }
    public int OffsetForTopToBottomField { get; private set; }
    public int[] OffsetForRefFrame { get; private set; } = [];
    public long ExpectedDeltaPerPocCycle { get; private set; }
    public uint MaxNumRefFrames { get; private set; }
    public bool GapsInFrameNumAllowed { get; private set; }
    public uint PicWidthInMbsMinus1 { get; private set; }
    public uint PicHeightInMapUnitsMinus1 { get; private set; }
    public bool FrameMbsOnly { get; private set; } = true;
    public bool MbAdaptiveFrameField { get; private set; }
    public bool Direct8x8Inference { get; private set; }
    public bool FrameCropping { get; private set; }
    public uint CropLeft { get; private set; }
    public uint CropRight { get; private set; }
    public uint CropTop { get; private set; }
    public uint CropBottom { get; private set; }
    public bool VuiPresent { get; private set; }
    public AvcVui? Vui { get; private set; }

    public bool IsUsable => Status == AvcParseStatus.Ok;
    public bool ConstraintSet(int index) => index is >= 0 and <= 5 && (ConstraintFlags & (0x80 >> index)) != 0;
    public long PicWidthInMbs => (long)PicWidthInMbsMinus1 + 1;
    public long PicHeightInMapUnits => (long)PicHeightInMapUnitsMinus1 + 1;
    public long FrameHeightInMbs => (FrameMbsOnly ? 1 : 2) * PicHeightInMapUnits;
    public long FrameSizeInMbs => PicWidthInMbs * FrameHeightInMbs;
    public long PicSizeInMapUnits => PicWidthInMbs * PicHeightInMapUnits;
    public long Width => PicWidthInMbs * 16;
    public long Height => FrameHeightInMbs * 16;
    public int ChromaArrayType => SeparateColourPlane ? 0 : (int)ChromaFormatIdc;
    public long MaxFrameNum => 1L << Log2MaxFrameNum;
    public long MaxPocLsb => 1L << Log2MaxPocLsb;
    public int CropUnitX => ChromaArrayType == 0 ? 1 : ChromaFormatIdc == 3 ? 1 : 2;
    public int CropUnitY => (FrameMbsOnly ? 1 : 2) * (ChromaArrayType == 0 ? 1 : ChromaFormatIdc == 1 ? 2 : 1);
    public long CroppedWidth => Width - (long)CropUnitX * (CropLeft + (long)CropRight);
    public long CroppedHeight => Height - (long)CropUnitY * (CropTop + (long)CropBottom);

    /// <summary>The pictures are coded as MBAFF frames when frame pictures are used (field_pic_flag is decided per slice).</summary>
    public bool MbaffPossible => !FrameMbsOnly && MbAdaptiveFrameField;

    /// <summary>
    /// Parses the RBSP of an SPS NAL unit (the bytes after the one-byte NAL header, emulation prevention removed).
    /// Never throws; <see cref="Status"/> tells whether the data was complete and legal.
    /// </summary>
    public static AvcSps Parse(ReadOnlySpan<byte> rbsp, FieldRecorder? recorder = null, long baseOffset = -1, ReadOnlySpan<int> removals = default)
    {
        var sps = new AvcSps { dataEnd = DataEnd(rbsp) };
        var bits = new AvcBits(rbsp, recorder, baseOffset, removals);
        sps.ParseCore(ref bits);
        return sps;
    }

    private bool Fail(string message, string path)
    {
        problems.Add(new AvcProblem(AvcProblemKind.SpsValue, message, path));
        Status = AvcParseStatus.Invalid;
        return false;
    }

    private void Warn(string message, string path, AvcProblemKind kind = AvcProblemKind.SpsValue, Severity severity = Severity.Warning) =>
        problems.Add(new AvcProblem(kind, message, path, severity));

    private void ParseCore(ref AvcBits bits)
    {
        ProfileIdc = (int)bits.U(8, "profile_idc", "profile_idc", AvcNames.Profile);
        byte flags = 0;
        for (var i = 0; i < 6; i++)
            if (bits.Flag(ConstraintIds[i], ConstraintIds[i])) flags |= (byte)(0x80 >> i);
        flags |= (byte)bits.U(2, "reserved_zero_2bits", "reserved_zero_2bits");
        ConstraintFlags = flags;
        LevelIdc = (int)bits.U(8, "level_idc", "level_idc", AvcNames.LevelIdc);
        Id = bits.Ue("seq_parameter_set_id", "seq_parameter_set_id");
        if (bits.Failed) { Status = AvcParseStatus.Incomplete; return; }
        if (Id > 31)
        {
            Fail($"seq_parameter_set_id is {Id}; the allowed range is 0 to 31", "seq_parameter_set_id");
            return;
        }
        if (!AvcNames.IsKnownProfile(ProfileIdc))
            Warn($"profile_idc {ProfileIdc} is not a profile defined by the standard", "profile_idc");
        if (LevelIdc == 0)
            Warn("level_idc is 0, which is not a defined level", "level_idc");

        if (AvcNames.HasChromaSyntax(ProfileIdc) && !ParseChromaSyntax(ref bits)) return;
        if (!ParseFrameSyntax(ref bits)) return;

        VuiPresent = bits.Flag("vui_parameters_present_flag", "vui_parameters_present_flag");
        if (bits.Failed) { Status = AvcParseStatus.Incomplete; return; }
        if (VuiPresent)
        {
            bits.Enter("vui", "VUI parameters");
            Vui = ParseVui(ref bits);
            bits.Leave();
        }
        if (Status == AvcParseStatus.Ok && !Validate()) return;
    }

    private bool ParseChromaSyntax(ref AvcBits bits)
    {
        ChromaFormatIdc = bits.Ue("chroma_format_idc", "chroma_format_idc", AvcNames.ChromaFormat);
        if (bits.Failed) { Status = AvcParseStatus.Incomplete; return false; }
        if (ChromaFormatIdc > 3) return Fail($"chroma_format_idc is {ChromaFormatIdc}; the allowed range is 0 to 3", "chroma_format_idc");
        if (ChromaFormatIdc == 3) SeparateColourPlane = bits.Flag("separate_colour_plane_flag", "separate_colour_plane_flag");
        var luma = bits.Ue("bit_depth_luma_minus8", "bit_depth_luma_minus8");
        var chroma = bits.Ue("bit_depth_chroma_minus8", "bit_depth_chroma_minus8");
        if (bits.Failed) { Status = AvcParseStatus.Incomplete; return false; }
        if (luma > 6) return Fail($"bit_depth_luma_minus8 is {luma}; the allowed range is 0 to 6 (8 to 14 bits)", "bit_depth_luma_minus8");
        if (chroma > 6) return Fail($"bit_depth_chroma_minus8 is {chroma}; the allowed range is 0 to 6 (8 to 14 bits)", "bit_depth_chroma_minus8");
        BitDepthLuma = (int)luma + 8;
        BitDepthChroma = (int)chroma + 8;
        TransformBypass = bits.Flag("qpprime_y_zero_transform_bypass_flag", "qpprime_y_zero_transform_bypass_flag");
        ScalingMatrixPresent = bits.Flag("seq_scaling_matrix_present_flag", "seq_scaling_matrix_present_flag");
        if (bits.Failed) { Status = AvcParseStatus.Incomplete; return false; }
        if (!ScalingMatrixPresent) return true;
        var count = ChromaFormatIdc != 3 ? 8 : 12;
        for (var i = 0; i < count; i++)
        {
            var present = bits.Flag("seq_scaling_list_present_flag", bits.Recording ? $"seq_scaling_list_present_flag[{i}]" : "");
            if (bits.Failed) { Status = AvcParseStatus.Incomplete; return false; }
            if (!present) continue;
            var ok = AvcScalingList.Parse(ref bits, i < 6 ? 16 : 64, bits.Recording ? $"scaling_list[{i}]" : "");
            ScalingListsParsed++;
            if (!ok) return Fail($"scaling list {i} has a delta_scale outside -128 to 127", "scaling_list");
            if (bits.Failed) { Status = AvcParseStatus.Incomplete; return false; }
        }
        return true;
    }

    private bool ParseFrameSyntax(ref AvcBits bits)
    {
        var log2FrameNum = bits.Ue("log2_max_frame_num_minus4", "log2_max_frame_num_minus4");
        PocType = bits.Ue("pic_order_cnt_type", "pic_order_cnt_type", AvcNames.PocType);
        if (bits.Failed) { Status = AvcParseStatus.Incomplete; return false; }
        if (log2FrameNum > 12) return Fail($"log2_max_frame_num_minus4 is {log2FrameNum}; the allowed range is 0 to 12", "log2_max_frame_num_minus4");
        Log2MaxFrameNum = (int)log2FrameNum + 4;
        if (PocType > 2) return Fail($"pic_order_cnt_type is {PocType}; the allowed range is 0 to 2", "pic_order_cnt_type");
        if (PocType == 0)
        {
            var log2Poc = bits.Ue("log2_max_pic_order_cnt_lsb_minus4", "log2_max_pic_order_cnt_lsb_minus4");
            if (bits.Failed) { Status = AvcParseStatus.Incomplete; return false; }
            if (log2Poc > 12) return Fail($"log2_max_pic_order_cnt_lsb_minus4 is {log2Poc}; the allowed range is 0 to 12", "log2_max_pic_order_cnt_lsb_minus4");
            Log2MaxPocLsb = (int)log2Poc + 4;
        }
        else if (PocType == 1)
        {
            DeltaPicOrderAlwaysZero = bits.Flag("delta_pic_order_always_zero_flag", "delta_pic_order_always_zero_flag");
            OffsetForNonRefPic = bits.Se("offset_for_non_ref_pic", "offset_for_non_ref_pic");
            OffsetForTopToBottomField = bits.Se("offset_for_top_to_bottom_field", "offset_for_top_to_bottom_field");
            var cycle = bits.Ue("num_ref_frames_in_pic_order_cnt_cycle", "num_ref_frames_in_pic_order_cnt_cycle");
            if (bits.Failed) { Status = AvcParseStatus.Incomplete; return false; }
            if (cycle > 255) return Fail($"num_ref_frames_in_pic_order_cnt_cycle is {cycle}; the allowed range is 0 to 255", "num_ref_frames_in_pic_order_cnt_cycle");
            if (cycle > bits.BitsRemaining) { Status = AvcParseStatus.Incomplete; return false; }
            var offsets = new int[cycle];
            long sum = 0;
            for (var i = 0; i < offsets.Length; i++)
            {
                offsets[i] = bits.Se("offset_for_ref_frame", bits.Recording ? $"offset_for_ref_frame[{i}]" : "");
                sum += offsets[i];
            }
            if (bits.Failed) { Status = AvcParseStatus.Incomplete; return false; }
            OffsetForRefFrame = offsets;
            ExpectedDeltaPerPocCycle = sum;
        }

        MaxNumRefFrames = bits.Ue("max_num_ref_frames", "max_num_ref_frames");
        GapsInFrameNumAllowed = bits.Flag("gaps_in_frame_num_value_allowed_flag", "gaps_in_frame_num_value_allowed_flag");
        PicWidthInMbsMinus1 = bits.Ue("pic_width_in_mbs_minus1", "pic_width_in_mbs_minus1");
        PicHeightInMapUnitsMinus1 = bits.Ue("pic_height_in_map_units_minus1", "pic_height_in_map_units_minus1");
        FrameMbsOnly = bits.Flag("frame_mbs_only_flag", "frame_mbs_only_flag");
        if (bits.Failed) { Status = AvcParseStatus.Incomplete; return false; }
        if (!FrameMbsOnly) MbAdaptiveFrameField = bits.Flag("mb_adaptive_frame_field_flag", "mb_adaptive_frame_field_flag");
        Direct8x8Inference = bits.Flag("direct_8x8_inference_flag", "direct_8x8_inference_flag");
        FrameCropping = bits.Flag("frame_cropping_flag", "frame_cropping_flag");
        if (FrameCropping)
        {
            CropLeft = bits.Ue("frame_crop_left_offset", "frame_crop_left_offset");
            CropRight = bits.Ue("frame_crop_right_offset", "frame_crop_right_offset");
            CropTop = bits.Ue("frame_crop_top_offset", "frame_crop_top_offset");
            CropBottom = bits.Ue("frame_crop_bottom_offset", "frame_crop_bottom_offset");
        }
        if (bits.Failed) { Status = AvcParseStatus.Incomplete; return false; }
        return true;
    }

    /// <summary>Checks that need the whole mandatory part: the values a decoder cannot work with.</summary>
    private bool Validate()
    {
        if (MaxNumRefFrames > 16)
            return Fail($"max_num_ref_frames is {MaxNumRefFrames}; the allowed range is 0 to 16", "max_num_ref_frames");
        if (PicWidthInMbs > 4096 || FrameHeightInMbs > 4096)
            return Fail($"the picture is {PicWidthInMbs} by {FrameHeightInMbs} macroblocks, far beyond any defined level", "pic_width_in_mbs_minus1");
        if (FrameCropping && (CroppedWidth <= 0 || CroppedHeight <= 0))
            return Fail($"the frame cropping offsets (left {CropLeft}, right {CropRight}, top {CropTop}, bottom {CropBottom}) leave no picture inside {Width}x{Height}", "frame_cropping_flag");
        return true;
    }

    /// <summary>
    /// Bit position of the rbsp_stop_one_bit, the last one bit of the RBSP: the bits before it are the data of the SPS (H.264 7.2).
    /// The stop bit and the alignment zeros after it are not fields, although a reader that only fails at the end of the bytes can read them.
    /// </summary>
    private long dataEnd = long.MaxValue;

    private static long DataEnd(ReadOnlySpan<byte> rbsp)
    {
        var last = rbsp.Length - 1;
        while (last >= 0 && rbsp[last] == 0) last--;
        return last < 0 ? 0 : (long)last * 8 + 7 - BitOperations.TrailingZeroCount((uint)rbsp[last]);
    }

    private AvcVui ParseVui(ref AvcBits bits)
    {
        var vui = new AvcVui();
        if (!ParseVuiCore(ref bits, vui))
        {
            VuiTruncated = true;
            bits.Note("the VUI was not read beyond this point: the SPS ends here, or holds a value that cannot be decoded");
        }
        return vui;
    }

    /// <summary>A part of the VUI can begin: data bits are left before the stop bit. When none is, the VUI ends here and nothing is read as a field.</summary>
    private static bool Begins(ref AvcBits bits) => !bits.Failed && bits.MoreRbspData();

    /// <summary>
    /// Marks a part as read when every bit of it was a data bit: the reader did not fail and did not run into the stop bit or the
    /// alignment zeros behind it. A truncated SPS ends with those, and read as fields they would say "present" or 0 for what the stream
    /// never sent.
    /// </summary>
    private bool Read(ref AvcBits bits, AvcVui vui, AvcVuiPart part)
    {
        if (bits.Failed || bits.BitPosition > dataEnd) return false;
        vui.ReadThrough = part;
        return true;
    }

    private bool ParseVuiCore(ref AvcBits bits, AvcVui vui)
    {
        if (!Begins(ref bits)) return false;
        vui.AspectRatioInfoPresent = bits.Flag("aspect_ratio_info_present_flag", "aspect_ratio_info_present_flag");
        if (vui.AspectRatioInfoPresent)
        {
            vui.AspectRatioIdc = (int)bits.U(8, "aspect_ratio_idc", "aspect_ratio_idc", AvcNames.AspectRatioIdc);
            if (vui.AspectRatioIdc == 255)
            {
                vui.SarWidth = (int)bits.U(16, "sar_width", "sar_width");
                vui.SarHeight = (int)bits.U(16, "sar_height", "sar_height");
            }
        }
        if (!Read(ref bits, vui, AvcVuiPart.AspectRatio)) return false;
        if (vui.AspectRatioInfoPresent)
        {
            if (vui.AspectRatioIdc is > 16 and < 255)
                Warn($"aspect_ratio_idc is {vui.AspectRatioIdc}, a reserved value", "vui.aspect_ratio_idc", AvcProblemKind.Vui);
            else if (vui.AspectRatioIdc == 255 && (vui.SarWidth == 0 || vui.SarHeight == 0))
                Warn($"the sample aspect ratio {vui.SarWidth}:{vui.SarHeight} has a zero part", "vui.sar_width", AvcProblemKind.Vui);
        }

        if (!Begins(ref bits)) return false;
        vui.OverscanInfoPresent = bits.Flag("overscan_info_present_flag", "overscan_info_present_flag");
        if (vui.OverscanInfoPresent) vui.OverscanAppropriate = bits.Flag("overscan_appropriate_flag", "overscan_appropriate_flag");
        if (!Read(ref bits, vui, AvcVuiPart.Overscan)) return false;

        if (!Begins(ref bits)) return false;
        vui.VideoSignalTypePresent = bits.Flag("video_signal_type_present_flag", "video_signal_type_present_flag");
        if (vui.VideoSignalTypePresent)
        {
            vui.VideoFormat = (int)bits.U(3, "video_format", "video_format", AvcNames.VideoFormat);
            vui.FullRange = bits.Flag("video_full_range_flag", "video_full_range_flag");
            vui.ColourDescriptionPresent = bits.Flag("colour_description_present_flag", "colour_description_present_flag");
            if (vui.ColourDescriptionPresent)
            {
                vui.ColourPrimaries = (int)bits.U(8, "colour_primaries", "colour_primaries", AvcNames.ColourPrimaries);
                vui.TransferCharacteristics = (int)bits.U(8, "transfer_characteristics", "transfer_characteristics", AvcNames.TransferCharacteristics);
                vui.MatrixCoefficients = (int)bits.U(8, "matrix_coefficients", "matrix_coefficients", AvcNames.MatrixCoefficients);
            }
        }
        if (!Read(ref bits, vui, AvcVuiPart.SignalType)) return false;

        if (!Begins(ref bits)) return false;
        vui.ChromaLocInfoPresent = bits.Flag("chroma_loc_info_present_flag", "chroma_loc_info_present_flag");
        if (vui.ChromaLocInfoPresent)
        {
            vui.ChromaSampleLocTop = bits.Ue("chroma_sample_loc_type_top_field", "chroma_sample_loc_type_top_field");
            vui.ChromaSampleLocBottom = bits.Ue("chroma_sample_loc_type_bottom_field", "chroma_sample_loc_type_bottom_field");
        }
        if (!Read(ref bits, vui, AvcVuiPart.ChromaLocation)) return false;

        if (!Begins(ref bits)) return false;
        vui.TimingInfoPresent = bits.Flag("timing_info_present_flag", "timing_info_present_flag");
        if (vui.TimingInfoPresent)
        {
            vui.NumUnitsInTick = bits.U(32, "num_units_in_tick", "num_units_in_tick");
            vui.TimeScale = bits.U(32, "time_scale", "time_scale");
            vui.FixedFrameRate = bits.Flag("fixed_frame_rate_flag", "fixed_frame_rate_flag");
        }
        if (!Read(ref bits, vui, AvcVuiPart.Timing)) return false;
        if (vui.TimingInfoPresent && (vui.NumUnitsInTick == 0 || vui.TimeScale == 0))
            Warn($"timing_info has num_units_in_tick {vui.NumUnitsInTick} and time_scale {vui.TimeScale}; both must be greater than zero",
                "vui.num_units_in_tick", AvcProblemKind.Vui);

        if (!Begins(ref bits)) return false;
        var nal = bits.Flag("nal_hrd_parameters_present_flag", "nal_hrd_parameters_present_flag");
        if (nal)
        {
            bits.Enter("nal_hrd", "NAL HRD parameters");
            vui.NalHrd = ParseHrd(ref bits);
            bits.Leave();
            if (vui.NalHrd is null) return false;
        }
        if (!Begins(ref bits)) return false;
        var vcl = bits.Flag("vcl_hrd_parameters_present_flag", "vcl_hrd_parameters_present_flag");
        if (vcl)
        {
            bits.Enter("vcl_hrd", "VCL HRD parameters");
            vui.VclHrd = ParseHrd(ref bits);
            bits.Leave();
            if (vui.VclHrd is null) return false;
        }
        if (nal || vcl) vui.LowDelayHrd = bits.Flag("low_delay_hrd_flag", "low_delay_hrd_flag");
        if (!Read(ref bits, vui, AvcVuiPart.Hrd)) return false;

        if (!Begins(ref bits)) return false;
        vui.PicStructPresent = bits.Flag("pic_struct_present_flag", "pic_struct_present_flag");
        if (!Read(ref bits, vui, AvcVuiPart.PicStruct)) return false;

        if (!Begins(ref bits)) return false;
        vui.BitstreamRestriction = bits.Flag("bitstream_restriction_flag", "bitstream_restriction_flag");
        if (vui.BitstreamRestriction)
        {
            vui.MotionVectorsOverPicBoundaries = bits.Flag("motion_vectors_over_pic_boundaries_flag", "motion_vectors_over_pic_boundaries_flag");
            vui.MaxBytesPerPicDenom = bits.Ue("max_bytes_per_pic_denom", "max_bytes_per_pic_denom");
            vui.MaxBitsPerMbDenom = bits.Ue("max_bits_per_mb_denom", "max_bits_per_mb_denom");
            vui.Log2MaxMvLengthHorizontal = bits.Ue("log2_max_mv_length_horizontal", "log2_max_mv_length_horizontal");
            vui.Log2MaxMvLengthVertical = bits.Ue("log2_max_mv_length_vertical", "log2_max_mv_length_vertical");
            vui.MaxNumReorderFrames = bits.Ue("max_num_reorder_frames", "max_num_reorder_frames");
            vui.MaxDecFrameBuffering = bits.Ue("max_dec_frame_buffering", "max_dec_frame_buffering");
        }
        if (!Read(ref bits, vui, AvcVuiPart.Restriction)) return false;
        if (vui.BitstreamRestriction && vui.MaxNumReorderFrames > 16)
            Warn($"max_num_reorder_frames is {vui.MaxNumReorderFrames}; a decoder can hold at most 16 frames", "vui.max_num_reorder_frames", AvcProblemKind.Vui);
        return true;
    }

    private AvcHrd? ParseHrd(ref AvcBits bits)
    {
        var cpbCountMinus1 = bits.Ue("cpb_cnt_minus1", "cpb_cnt_minus1");
        var bitRateScale = bits.U(4, "bit_rate_scale", "bit_rate_scale");
        var cpbSizeScale = bits.U(4, "cpb_size_scale", "cpb_size_scale");
        if (bits.Failed) return null;
        if (cpbCountMinus1 > 31)
        {
            Warn($"cpb_cnt_minus1 is {cpbCountMinus1}; the allowed range is 0 to 31", "vui.hrd.cpb_cnt_minus1", AvcProblemKind.Vui);
            return null;
        }
        long bitRate = 0, cpbSize = 0;
        var cbr = false;
        for (var i = 0; i <= cpbCountMinus1; i++)
        {
            var rate = bits.Ue("bit_rate_value_minus1", bits.Recording ? $"bit_rate_value_minus1[{i}]" : "");
            var size = bits.Ue("cpb_size_value_minus1", bits.Recording ? $"cpb_size_value_minus1[{i}]" : "");
            var isCbr = bits.Flag("cbr_flag", bits.Recording ? $"cbr_flag[{i}]" : "");
            if (bits.Failed) return null;
            if (i == 0)
            {
                bitRate = ((long)rate + 1) << (6 + (int)bitRateScale);
                cpbSize = ((long)size + 1) << (4 + (int)cpbSizeScale);
                cbr = isCbr;
            }
        }
        var initial = bits.U(5, "initial_cpb_removal_delay_length_minus1", "initial_cpb_removal_delay_length_minus1");
        var removal = bits.U(5, "cpb_removal_delay_length_minus1", "cpb_removal_delay_length_minus1");
        var output = bits.U(5, "dpb_output_delay_length_minus1", "dpb_output_delay_length_minus1");
        var offset = bits.U(5, "time_offset_length", "time_offset_length");
        if (bits.Failed) return null;
        return new AvcHrd
        {
            CpbCount = cpbCountMinus1 + 1,
            BitRateScale = bitRateScale,
            CpbSizeScale = cpbSizeScale,
            BitRate = bitRate,
            CpbSize = cpbSize,
            Cbr = cbr,
            InitialCpbRemovalDelayLength = (int)initial + 1,
            CpbRemovalDelayLength = (int)removal + 1,
            DpbOutputDelayLength = (int)output + 1,
            TimeOffsetLength = (int)offset
        };
    }
}

/// <summary>scaling_list() (7.3.2.1.1.1), shared by the SPS and the PPS. The values themselves are not kept: nothing downstream needs them.</summary>
internal static class AvcScalingList
{
    /// <returns>False when a delta_scale is outside -128..127; a failed reader is reported through <see cref="AvcBits.Failed"/>.</returns>
    public static bool Parse(ref AvcBits bits, int size, string name)
    {
        var start = bits.BitPosition;
        var last = 8;
        var next = 8;
        var useDefault = false;
        var legal = true;
        for (var j = 0; j < size; j++)
        {
            if (next != 0)
            {
                var delta = bits.SeQuiet();
                if (bits.Failed) return legal;
                if (delta is < -128 or > 127) legal = false;
                next = (int)((((long)last + delta) % 256 + 256) % 256);
                if (j == 0 && next == 0) useDefault = true;
            }
            if (next != 0) last = next;
        }
        bits.RecordSince(start, "scaling_list", name, useDefault ? "default" : $"{size} values",
            useDefault ? "use the default scaling matrix" : null);
        return legal;
    }
}
