using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>A picture parameter set (7.3.2.2), including slice groups (FMO) and the High-profile tail.</summary>
internal sealed class AvcPps
{
    private readonly List<AvcProblem> problems = [];

    public AvcParseStatus Status { get; private set; } = AvcParseStatus.Ok;
    public IReadOnlyList<AvcProblem> Problems => problems;
    /// <summary>The complete NAL unit (header byte and escaped payload), set by whoever stores this PPS.</summary>
    public byte[]? Raw { get; set; }
    /// <summary>File offset of <see cref="Raw"/>[0], or -1.</summary>
    public long Offset { get; set; } = -1;

    public uint Id { get; private set; }
    public uint SpsId { get; private set; }
    public bool Cabac { get; private set; }
    public bool BottomFieldPicOrderInFramePresent { get; private set; }
    public uint NumSliceGroupsMinus1 { get; private set; }
    public uint SliceGroupMapType { get; private set; }
    public uint SliceGroupChangeRateMinus1 { get; private set; }
    public uint NumRefIdxL0DefaultActiveMinus1 { get; private set; }
    public uint NumRefIdxL1DefaultActiveMinus1 { get; private set; }
    public bool WeightedPred { get; private set; }
    public uint WeightedBipredIdc { get; private set; }
    public int PicInitQpMinus26 { get; private set; }
    public int PicInitQsMinus26 { get; private set; }
    public int ChromaQpIndexOffset { get; private set; }
    public bool DeblockingFilterControlPresent { get; private set; }
    public bool ConstrainedIntraPred { get; private set; }
    public bool RedundantPicCntPresent { get; private set; }
    /// <summary>The optional tail (transform_8x8_mode_flag and what follows) was present.</summary>
    public bool HasTail { get; private set; }
    public bool Transform8x8Mode { get; private set; }
    public bool PicScalingMatrixPresent { get; private set; }
    public int SecondChromaQpIndexOffset { get; private set; }
    /// <summary>The tail started but could not be read to its end (bytes missing, or the SPS needed for the list count was unknown). Not an error.</summary>
    public bool TailIncomplete { get; private set; }

    public bool IsUsable => Status == AvcParseStatus.Ok;
    public bool UsesSliceGroups => NumSliceGroupsMinus1 > 0;

    /// <summary>
    /// Parses the RBSP of a PPS NAL unit. <paramref name="sps"/> (the SPS this PPS refers to, when already known) supplies chroma_format_idc
    /// for the scaling-list count of the tail; without it a tail that needs it is reported as incomplete.
    /// </summary>
    public static AvcPps Parse(ReadOnlySpan<byte> rbsp, AvcSps? sps = null, FieldRecorder? recorder = null, long baseOffset = -1,
        ReadOnlySpan<int> removals = default)
    {
        var pps = new AvcPps();
        var bits = new AvcBits(rbsp, recorder, baseOffset, removals);
        pps.ParseCore(ref bits, sps);
        return pps;
    }

    private bool Fail(string message, string path)
    {
        problems.Add(new AvcProblem(AvcProblemKind.Pps, message, path));
        Status = AvcParseStatus.Invalid;
        return false;
    }

    private bool Incomplete()
    {
        Status = AvcParseStatus.Incomplete;
        return false;
    }

    private void ParseCore(ref AvcBits bits, AvcSps? sps)
    {
        Id = bits.Ue("pic_parameter_set_id", "pic_parameter_set_id");
        SpsId = bits.Ue("seq_parameter_set_id", "seq_parameter_set_id");
        Cabac = bits.Flag("entropy_coding_mode_flag", "entropy_coding_mode_flag", EntropyMeaning);
        BottomFieldPicOrderInFramePresent = bits.Flag("bottom_field_pic_order_in_frame_present_flag", "bottom_field_pic_order_in_frame_present_flag");
        NumSliceGroupsMinus1 = bits.Ue("num_slice_groups_minus1", "num_slice_groups_minus1");
        if (bits.Failed) { Incomplete(); return; }
        if (Id > 255) { Fail($"pic_parameter_set_id is {Id}; the allowed range is 0 to 255", "pic_parameter_set_id"); return; }
        if (SpsId > 31) { Fail($"seq_parameter_set_id is {SpsId}; the allowed range is 0 to 31", "seq_parameter_set_id"); return; }
        if (NumSliceGroupsMinus1 > 7) { Fail($"num_slice_groups_minus1 is {NumSliceGroupsMinus1}; the allowed range is 0 to 7", "num_slice_groups_minus1"); return; }
        if (NumSliceGroupsMinus1 > 0 && !ParseSliceGroups(ref bits)) return;

        NumRefIdxL0DefaultActiveMinus1 = bits.Ue("num_ref_idx_l0_default_active_minus1", "num_ref_idx_l0_default_active_minus1");
        NumRefIdxL1DefaultActiveMinus1 = bits.Ue("num_ref_idx_l1_default_active_minus1", "num_ref_idx_l1_default_active_minus1");
        WeightedPred = bits.Flag("weighted_pred_flag", "weighted_pred_flag");
        WeightedBipredIdc = bits.U(2, "weighted_bipred_idc", "weighted_bipred_idc", AvcNames.WeightedBipredIdc);
        PicInitQpMinus26 = bits.Se("pic_init_qp_minus26", "pic_init_qp_minus26");
        PicInitQsMinus26 = bits.Se("pic_init_qs_minus26", "pic_init_qs_minus26");
        ChromaQpIndexOffset = bits.Se("chroma_qp_index_offset", "chroma_qp_index_offset");
        DeblockingFilterControlPresent = bits.Flag("deblocking_filter_control_present_flag", "deblocking_filter_control_present_flag");
        ConstrainedIntraPred = bits.Flag("constrained_intra_pred_flag", "constrained_intra_pred_flag");
        RedundantPicCntPresent = bits.Flag("redundant_pic_cnt_present_flag", "redundant_pic_cnt_present_flag");
        if (bits.Failed) { Incomplete(); return; }
        if (NumRefIdxL0DefaultActiveMinus1 > 31)
        {
            Fail($"num_ref_idx_l0_default_active_minus1 is {NumRefIdxL0DefaultActiveMinus1}; the allowed range is 0 to 31", "num_ref_idx_l0_default_active_minus1");
            return;
        }
        if (NumRefIdxL1DefaultActiveMinus1 > 31)
        {
            Fail($"num_ref_idx_l1_default_active_minus1 is {NumRefIdxL1DefaultActiveMinus1}; the allowed range is 0 to 31", "num_ref_idx_l1_default_active_minus1");
            return;
        }
        if (WeightedBipredIdc == 3) { Fail("weighted_bipred_idc is 3, a reserved value (the allowed range is 0 to 2)", "weighted_bipred_idc"); return; }
        if (ChromaQpIndexOffset is < -12 or > 12)
        {
            Fail($"chroma_qp_index_offset is {ChromaQpIndexOffset}; the allowed range is -12 to 12", "chroma_qp_index_offset");
            return;
        }
        ParseTail(ref bits, sps);
    }

    private static string? EntropyMeaning(long value) => value != 0 ? "CABAC" : "CAVLC";

    private bool ParseSliceGroups(ref AvcBits bits)
    {
        SliceGroupMapType = bits.Ue("slice_group_map_type", "slice_group_map_type", AvcNames.SliceGroupMapType);
        if (bits.Failed) return Incomplete();
        if (SliceGroupMapType > 6) return Fail($"slice_group_map_type is {SliceGroupMapType}; the allowed range is 0 to 6", "slice_group_map_type");
        var groups = (int)NumSliceGroupsMinus1 + 1;
        switch (SliceGroupMapType)
        {
            case 0:
                for (var i = 0; i < groups; i++)
                    bits.Ue("run_length_minus1", bits.Recording ? $"run_length_minus1[{i}]" : "");
                break;
            case 2:
                for (var i = 0; i < groups - 1; i++)
                {
                    bits.Ue("top_left", bits.Recording ? $"top_left[{i}]" : "");
                    bits.Ue("bottom_right", bits.Recording ? $"bottom_right[{i}]" : "");
                }
                break;
            case 3 or 4 or 5:
                bits.Flag("slice_group_change_direction_flag", "slice_group_change_direction_flag");
                SliceGroupChangeRateMinus1 = bits.Ue("slice_group_change_rate_minus1", "slice_group_change_rate_minus1");
                break;
            case 6:
                var sizeMinus1 = bits.Ue("pic_size_in_map_units_minus1", "pic_size_in_map_units_minus1");
                if (bits.Failed) return Incomplete();
                var bitsPerId = groups <= 2 ? 1 : groups <= 4 ? 2 : 3;
                var total = ((long)sizeMinus1 + 1) * bitsPerId;
                if (total > bits.BitsRemaining) return Incomplete();
                var start = bits.BitPosition;
                bits.Skip(total);
                bits.RecordSince(start, "slice_group_id", "slice_group_id[]", $"{(long)sizeMinus1 + 1} entries of {bitsPerId} bits");
                break;
        }
        return !bits.Failed || Incomplete();
    }

    private void ParseTail(ref AvcBits bits, AvcSps? sps)
    {
        if (!bits.MoreRbspData()) return;
        HasTail = true;
        Transform8x8Mode = bits.Flag("transform_8x8_mode_flag", "transform_8x8_mode_flag");
        PicScalingMatrixPresent = bits.Flag("pic_scaling_matrix_present_flag", "pic_scaling_matrix_present_flag");
        if (bits.Failed) { TailIncomplete = true; return; }
        if (PicScalingMatrixPresent)
        {
            if (Transform8x8Mode && sps is null) { TailIncomplete = true; return; }
            var count = 6 + (Transform8x8Mode ? (sps!.ChromaFormatIdc != 3 ? 2 : 6) : 0);
            for (var i = 0; i < count; i++)
            {
                var present = bits.Flag("pic_scaling_list_present_flag", bits.Recording ? $"pic_scaling_list_present_flag[{i}]" : "");
                if (bits.Failed) { TailIncomplete = true; return; }
                if (!present) continue;
                var legal = AvcScalingList.Parse(ref bits, i < 6 ? 16 : 64, bits.Recording ? $"scaling_list[{i}]" : "");
                if (!legal)
                {
                    Fail($"picture scaling list {i} has a delta_scale outside -128 to 127", "pic_scaling_list_present_flag");
                    return;
                }
                if (bits.Failed) { TailIncomplete = true; return; }
            }
        }
        SecondChromaQpIndexOffset = bits.Se("second_chroma_qp_index_offset", "second_chroma_qp_index_offset");
        if (bits.Failed) { TailIncomplete = true; return; }
        if (SecondChromaQpIndexOffset is < -12 or > 12)
            Fail($"second_chroma_qp_index_offset is {SecondChromaQpIndexOffset}; the allowed range is -12 to 12", "second_chroma_qp_index_offset");
    }
}
