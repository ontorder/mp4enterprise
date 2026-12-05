using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Codecs.Avc;

internal enum AvcSliceStatus
{
    /// <summary>Everything the scan needs (up to dec_ref_pic_marking) was read.</summary>
    Ok,
    /// <summary>The bytes handed over ended before the header did. Whether that is an error depends on whether the NAL was complete.</summary>
    Incomplete,
    /// <summary>A value is provably illegal; <see cref="AvcSliceHeader.Problem"/> says which.</summary>
    Invalid,
    /// <summary>The picture parameter set the slice refers to is not available (only the first three fields are valid).</summary>
    MissingPps,
    /// <summary>The PPS is known but the sequence parameter set it refers to is not.</summary>
    MissingSps
}

/// <summary>The fields of a slice header (7.3.3). One instance is reused for every slice of a scan, so nothing is allocated per slice.</summary>
internal sealed class AvcSliceHeader
{
    public int NalType { get; set; }
    public int NalRefIdc { get; set; }
    public AvcSliceStatus Status { get; set; }
    public string? Problem { get; set; }
    /// <summary>first_mb_in_slice, slice_type and pic_parameter_set_id were read and are in range.</summary>
    public bool PrefixValid { get; set; }
    public AvcSps? Sps { get; set; }
    public AvcPps? Pps { get; set; }

    public uint FirstMbInSlice { get; set; }
    public uint SliceTypeRaw { get; set; }
    public uint PpsId { get; set; }
    public uint ColourPlaneId { get; set; }
    public uint FrameNum { get; set; }
    public bool FieldPic { get; set; }
    public bool BottomField { get; set; }
    public uint IdrPicId { get; set; }
    public uint PocLsb { get; set; }
    public int DeltaPocBottom { get; set; }
    public int DeltaPoc0 { get; set; }
    public int DeltaPoc1 { get; set; }
    public uint RedundantPicCnt { get; set; }
    public bool DirectSpatialMvPred { get; set; }
    public bool NumRefIdxOverride { get; set; }
    /// <summary>Active entries of reference list 0 / 1 (0 when the slice type does not use the list).</summary>
    public int NumRefIdxL0Active { get; set; }
    public int NumRefIdxL1Active { get; set; }
    public bool HasPredWeightTable { get; set; }
    public bool NoOutputOfPriorPics { get; set; }
    public bool LongTermReference { get; set; }
    public bool AdaptiveRefPicMarking { get; set; }
    public bool HasMmco5 { get; set; }
    public int MmcoCount { get; set; }
    /// <summary>The part after dec_ref_pic_marking (cabac_init_idc, QP, deblocking, slice group cycle) was read.</summary>
    public bool TailParsed { get; set; }
    public uint CabacInitIdc { get; set; }
    public int SliceQpDelta { get; set; }
    public uint DisableDeblockingFilterIdc { get; set; }

    /// <summary>0 = P, 1 = B, 2 = I, 3 = SP, 4 = SI.</summary>
    public int SliceType => (int)(SliceTypeRaw % 5);
    public bool IsIdr => NalType == AvcNal.IdrSlice;
    public bool IsIntra => SliceType is 2 or 4;
    public bool IsB => SliceType == 1;
    public bool IsMbaff => Sps is not null && Sps.MbaffPossible && !FieldPic;
    public bool IsBottomField => FieldPic && BottomField;

    public void Reset()
    {
        NalType = 0;
        NalRefIdc = 0;
        Status = AvcSliceStatus.Incomplete;
        Problem = null;
        PrefixValid = false;
        Sps = null;
        Pps = null;
        FirstMbInSlice = 0;
        SliceTypeRaw = 0;
        PpsId = 0;
        ColourPlaneId = 0;
        FrameNum = 0;
        FieldPic = false;
        BottomField = false;
        IdrPicId = 0;
        PocLsb = 0;
        DeltaPocBottom = 0;
        DeltaPoc0 = 0;
        DeltaPoc1 = 0;
        RedundantPicCnt = 0;
        DirectSpatialMvPred = false;
        NumRefIdxOverride = false;
        NumRefIdxL0Active = 0;
        NumRefIdxL1Active = 0;
        HasPredWeightTable = false;
        NoOutputOfPriorPics = false;
        LongTermReference = false;
        AdaptiveRefPicMarking = false;
        HasMmco5 = false;
        MmcoCount = 0;
        TailParsed = false;
        CabacInitIdc = 0;
        SliceQpDelta = 0;
        DisableDeblockingFilterIdc = 0;
    }
}

/// <summary>Parser for slice headers of NAL unit types 1 and 5.</summary>
internal static class AvcSliceParser
{
    /// <summary>
    /// Parses a slice header from the RBSP after the NAL header byte. Without <paramref name="parseTail"/> and a recorder the parse stops after
    /// dec_ref_pic_marking, which is all that picture boundaries, POC and the reference counts need. Never throws.
    /// </summary>
    public static AvcSliceStatus Parse(AvcSliceHeader header, ReadOnlySpan<byte> rbsp, int nalType, int nalRefIdc, AvcParameterSets sets,
        bool parseTail = false, FieldRecorder? recorder = null, long baseOffset = -1, ReadOnlySpan<int> removals = default)
    {
        header.Reset();
        header.NalType = nalType;
        header.NalRefIdc = nalRefIdc;
        var bits = new AvcBits(rbsp, recorder, baseOffset, removals);
        header.Status = ParseCore(header, ref bits, sets, parseTail || recorder is not null);
        return header.Status;
    }

    private static AvcSliceStatus Invalid(AvcSliceHeader header, string problem)
    {
        header.Problem = problem;
        return AvcSliceStatus.Invalid;
    }

    private static AvcSliceStatus ParseCore(AvcSliceHeader h, ref AvcBits bits, AvcParameterSets sets, bool parseTail)
    {
        h.FirstMbInSlice = bits.Ue("first_mb_in_slice", "first_mb_in_slice");
        h.SliceTypeRaw = bits.Ue("slice_type", "slice_type", AvcNames.SliceType);
        h.PpsId = bits.Ue("pic_parameter_set_id", "pic_parameter_set_id");
        if (bits.Failed) return AvcSliceStatus.Incomplete;
        if (h.SliceTypeRaw > 9) return Invalid(h, $"slice_type is {h.SliceTypeRaw}; the allowed range is 0 to 9");
        if (h.PpsId > 255) return Invalid(h, $"pic_parameter_set_id is {h.PpsId}; the allowed range is 0 to 255");
        h.PrefixValid = true;
        var type = h.SliceType;
        if (h.IsIdr && type is not (2 or 4))
            return Invalid(h, $"slice_type is {h.SliceTypeRaw} ({SliceName(type)}) but an IDR picture may only contain I or SI slices");

        var pps = sets.Pps(h.PpsId);
        if (pps is null) return AvcSliceStatus.MissingPps;
        var sps = sets.SpsOf(pps);
        if (sps is null) return AvcSliceStatus.MissingSps;
        h.Pps = pps;
        h.Sps = sps;

        if (sps.SeparateColourPlane) h.ColourPlaneId = bits.U(2, "colour_plane_id", "colour_plane_id");
        h.FrameNum = bits.U(sps.Log2MaxFrameNum, "frame_num", "frame_num");
        if (!sps.FrameMbsOnly)
        {
            h.FieldPic = bits.Flag("field_pic_flag", "field_pic_flag", FieldMeaning);
            if (h.FieldPic) h.BottomField = bits.Flag("bottom_field_flag", "bottom_field_flag", BottomMeaning);
        }
        if (bits.Failed) return AvcSliceStatus.Incomplete;

        var picSizeInMbs = h.FieldPic ? sps.FrameSizeInMbs / 2 : sps.FrameSizeInMbs;
        var firstMb = (long)h.FirstMbInSlice * (h.FieldPic || sps.MbaffPossible ? 2 : 1);
        if (firstMb >= sps.FrameSizeInMbs)
            return Invalid(h, $"first_mb_in_slice is {h.FirstMbInSlice} but the picture has only {picSizeInMbs} macroblock(s){(sps.MbaffPossible && !h.FieldPic ? " (counted in pairs, MBAFF)" : "")}");

        if (h.IsIdr) h.IdrPicId = bits.Ue("idr_pic_id", "idr_pic_id");
        if (sps.PocType == 0)
        {
            h.PocLsb = bits.U(sps.Log2MaxPocLsb, "pic_order_cnt_lsb", "pic_order_cnt_lsb");
            if (pps.BottomFieldPicOrderInFramePresent && !h.FieldPic)
                h.DeltaPocBottom = bits.Se("delta_pic_order_cnt_bottom", "delta_pic_order_cnt_bottom");
        }
        else if (sps.PocType == 1 && !sps.DeltaPicOrderAlwaysZero)
        {
            h.DeltaPoc0 = bits.Se("delta_pic_order_cnt[0]", "delta_pic_order_cnt[0]");
            if (pps.BottomFieldPicOrderInFramePresent && !h.FieldPic)
                h.DeltaPoc1 = bits.Se("delta_pic_order_cnt[1]", "delta_pic_order_cnt[1]");
        }
        if (pps.RedundantPicCntPresent) h.RedundantPicCnt = bits.Ue("redundant_pic_cnt", "redundant_pic_cnt");
        if (type == 1) h.DirectSpatialMvPred = bits.Flag("direct_spatial_mv_pred_flag", "direct_spatial_mv_pred_flag");

        var l0 = (long)pps.NumRefIdxL0DefaultActiveMinus1 + 1;
        var l1 = (long)pps.NumRefIdxL1DefaultActiveMinus1 + 1;
        var inter = type is 0 or 1 or 3;
        if (inter)
        {
            h.NumRefIdxOverride = bits.Flag("num_ref_idx_active_override_flag", "num_ref_idx_active_override_flag");
            if (h.NumRefIdxOverride)
            {
                l0 = (long)bits.Ue("num_ref_idx_l0_active_minus1", "num_ref_idx_l0_active_minus1") + 1;
                if (type == 1) l1 = (long)bits.Ue("num_ref_idx_l1_active_minus1", "num_ref_idx_l1_active_minus1") + 1;
            }
        }
        if (bits.Failed) return AvcSliceStatus.Incomplete;
        var limit = h.FieldPic ? 32 : 16;
        if (inter && l0 > limit)
            return Invalid(h, $"num_ref_idx_l0_active_minus1 is {l0 - 1}; the allowed maximum is {limit - 1} for a {(h.FieldPic ? "field" : "frame")} picture");
        if (type == 1 && l1 > limit)
            return Invalid(h, $"num_ref_idx_l1_active_minus1 is {l1 - 1}; the allowed maximum is {limit - 1} for a {(h.FieldPic ? "field" : "frame")} picture");
        h.NumRefIdxL0Active = inter ? (int)l0 : 0;
        h.NumRefIdxL1Active = type == 1 ? (int)l1 : 0;

        if (type is not (2 or 4))
        {
            bits.Enter("ref_pic_list_modification", "Reference list modification");
            var status = ParseModification(h, ref bits, 0, h.NumRefIdxL0Active);
            if (status == AvcSliceStatus.Ok && type == 1) status = ParseModification(h, ref bits, 1, h.NumRefIdxL1Active);
            bits.Leave();
            if (status != AvcSliceStatus.Ok) return status;
        }

        if ((pps.WeightedPred && type is 0 or 3) || (pps.WeightedBipredIdc == 1 && type == 1))
        {
            h.HasPredWeightTable = true;
            bits.Enter("pred_weight_table", "Prediction weights");
            var status = ParseWeights(h, ref bits, sps);
            bits.Leave();
            if (status != AvcSliceStatus.Ok) return status;
        }

        if (h.NalRefIdc != 0)
        {
            bits.Enter("dec_ref_pic_marking", "Reference picture marking");
            var status = ParseMarking(h, ref bits);
            bits.Leave();
            if (status != AvcSliceStatus.Ok) return status;
        }

        if (!parseTail) return AvcSliceStatus.Ok;
        return ParseTail(h, ref bits, sps, pps);
    }

    private static string? FieldMeaning(long value) => value != 0 ? "field picture" : "frame picture";
    private static string? BottomMeaning(long value) => value != 0 ? "bottom field" : "top field";

    private static string SliceName(int type) => type switch { 0 => "P", 1 => "B", 2 => "I", 3 => "SP", _ => "SI" };

    private static AvcSliceStatus ParseModification(AvcSliceHeader h, ref AvcBits bits, int list, int refCount)
    {
        var flag = bits.Flag(list == 0 ? "ref_pic_list_modification_flag_l0" : "ref_pic_list_modification_flag_l1",
            list == 0 ? "ref_pic_list_modification_flag_l0" : "ref_pic_list_modification_flag_l1");
        if (bits.Failed) return AvcSliceStatus.Incomplete;
        if (!flag) return AvcSliceStatus.Ok;
        for (var count = 0; ; count++)
        {
            var idc = bits.Ue("modification_of_pic_nums_idc", "modification_of_pic_nums_idc", AvcNames.ModificationIdc);
            if (bits.Failed) return AvcSliceStatus.Incomplete;
            if (idc == 3) return AvcSliceStatus.Ok;
            if (idc > 3) return Invalid(h, $"modification_of_pic_nums_idc is {idc}; the allowed range is 0 to 3");
            if (count >= refCount)
                return Invalid(h, $"reference list {list} is modified more than its {refCount} active entries allow");
            if (idc == 2) bits.Ue("long_term_pic_num", "long_term_pic_num");
            else bits.Ue("abs_diff_pic_num_minus1", "abs_diff_pic_num_minus1");
            if (bits.Failed) return AvcSliceStatus.Incomplete;
        }
    }

    private static AvcSliceStatus ParseWeights(AvcSliceHeader h, ref AvcBits bits, AvcSps sps)
    {
        var chroma = sps.ChromaArrayType != 0;
        var lumaDenom = bits.Ue("luma_log2_weight_denom", "luma_log2_weight_denom");
        var chromaDenom = chroma ? bits.Ue("chroma_log2_weight_denom", "chroma_log2_weight_denom") : 0;
        if (bits.Failed) return AvcSliceStatus.Incomplete;
        if (lumaDenom > 7) return Invalid(h, $"luma_log2_weight_denom is {lumaDenom}; the allowed range is 0 to 7");
        if (chromaDenom > 7) return Invalid(h, $"chroma_log2_weight_denom is {chromaDenom}; the allowed range is 0 to 7");
        var lists = h.IsB ? 2 : 1;
        for (var list = 0; list < lists; list++)
        {
            var count = list == 0 ? h.NumRefIdxL0Active : h.NumRefIdxL1Active;
            var start = bits.BitPosition;
            var explicitLuma = 0;
            var explicitChroma = 0;
            for (var i = 0; i < count; i++)
            {
                if (bits.Bit())
                {
                    explicitLuma++;
                    bits.SeQuiet();
                    bits.SeQuiet();
                }
                if (!chroma) continue;
                if (bits.Bit())
                {
                    explicitChroma++;
                    for (var k = 0; k < 4; k++) bits.SeQuiet();
                }
            }
            if (bits.Failed) return AvcSliceStatus.Incomplete;
            if (bits.Recording)
                bits.RecordSince(start, list == 0 ? "weights_l0" : "weights_l1", list == 0 ? "weights for list 0" : "weights for list 1",
                    $"{count} entries", $"{explicitLuma} with an explicit luma weight, {explicitChroma} with explicit chroma weights");
        }
        return AvcSliceStatus.Ok;
    }

    private static AvcSliceStatus ParseMarking(AvcSliceHeader h, ref AvcBits bits)
    {
        if (h.IsIdr)
        {
            h.NoOutputOfPriorPics = bits.Flag("no_output_of_prior_pics_flag", "no_output_of_prior_pics_flag");
            h.LongTermReference = bits.Flag("long_term_reference_flag", "long_term_reference_flag");
            return bits.Failed ? AvcSliceStatus.Incomplete : AvcSliceStatus.Ok;
        }
        h.AdaptiveRefPicMarking = bits.Flag("adaptive_ref_pic_marking_mode_flag", "adaptive_ref_pic_marking_mode_flag");
        if (bits.Failed) return AvcSliceStatus.Incomplete;
        if (!h.AdaptiveRefPicMarking) return AvcSliceStatus.Ok;
        for (var operations = 0; ; operations++)
        {
            var op = bits.Ue("memory_management_control_operation", "memory_management_control_operation", AvcNames.Mmco);
            if (bits.Failed) return AvcSliceStatus.Incomplete;
            if (op == 0) return AvcSliceStatus.Ok;
            if (op > 6) return Invalid(h, $"memory_management_control_operation is {op}; the allowed range is 0 to 6");
            if (operations >= 255) return Invalid(h, "the slice header lists more than 255 memory management operations");
            switch (op)
            {
                case 1:
                    bits.Ue("difference_of_pic_nums_minus1", "difference_of_pic_nums_minus1");
                    break;
                case 2:
                    bits.Ue("long_term_pic_num", "long_term_pic_num");
                    break;
                case 3:
                    bits.Ue("difference_of_pic_nums_minus1", "difference_of_pic_nums_minus1");
                    bits.Ue("long_term_frame_idx", "long_term_frame_idx");
                    break;
                case 4:
                    bits.Ue("max_long_term_frame_idx_plus1", "max_long_term_frame_idx_plus1");
                    break;
                case 5:
                    h.HasMmco5 = true;
                    break;
                case 6:
                    bits.Ue("long_term_frame_idx", "long_term_frame_idx");
                    break;
            }
            h.MmcoCount++;
            if (bits.Failed) return AvcSliceStatus.Incomplete;
        }
    }

    private static AvcSliceStatus ParseTail(AvcSliceHeader h, ref AvcBits bits, AvcSps sps, AvcPps pps)
    {
        var type = h.SliceType;
        if (pps.Cabac && type is not (2 or 4))
        {
            h.CabacInitIdc = bits.Ue("cabac_init_idc", "cabac_init_idc");
            if (!bits.Failed && h.CabacInitIdc > 2) return Invalid(h, $"cabac_init_idc is {h.CabacInitIdc}; the allowed range is 0 to 2");
        }
        h.SliceQpDelta = bits.Se("slice_qp_delta", "slice_qp_delta");
        if (type is 3 or 4)
        {
            if (type == 3) bits.Flag("sp_for_switch_flag", "sp_for_switch_flag");
            bits.Se("slice_qs_delta", "slice_qs_delta");
        }
        if (pps.DeblockingFilterControlPresent)
        {
            h.DisableDeblockingFilterIdc = bits.Ue("disable_deblocking_filter_idc", "disable_deblocking_filter_idc", AvcNames.DisableDeblocking);
            if (!bits.Failed && h.DisableDeblockingFilterIdc > 2)
                return Invalid(h, $"disable_deblocking_filter_idc is {h.DisableDeblockingFilterIdc}; the allowed range is 0 to 2");
            if (h.DisableDeblockingFilterIdc != 1)
            {
                var alpha = bits.Se("slice_alpha_c0_offset_div2", "slice_alpha_c0_offset_div2");
                var beta = bits.Se("slice_beta_offset_div2", "slice_beta_offset_div2");
                if (!bits.Failed && (alpha is < -6 or > 6 || beta is < -6 or > 6))
                    return Invalid(h, $"the deblocking offsets ({alpha}, {beta}) are outside -6 to 6");
            }
        }
        if (pps.NumSliceGroupsMinus1 > 0 && pps.SliceGroupMapType is >= 3 and <= 5)
        {
            var units = sps.PicSizeInMapUnits;
            var rate = (long)pps.SliceGroupChangeRateMinus1 + 1;
            var width = 0;
            while ((rate << width) < units + rate && width < 40) width++;
            bits.U(Math.Min(width, 32), "slice_group_change_cycle", "slice_group_change_cycle");
        }
        if (bits.Failed) return AvcSliceStatus.Incomplete;
        h.TailParsed = true;
        return AvcSliceStatus.Ok;
    }
}
