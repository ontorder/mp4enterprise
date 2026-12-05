namespace Mp4Enterprise.Engine.Codecs.Avc;

internal static partial class AvcHelp
{
    private static (string Path, string Summary, string Detail)[] Slice() =>
    [
        ("first_mb_in_slice", "Address of the first macroblock of this slice; 0 normally means the slice starts a new picture.",
            "A picture made of several slices has one slice header per slice, each starting where the previous one ended. With MBAFF the address counts macroblock pairs."),
        ("slice_type", "Slice kind: 0 P, 1 B, 2 I, 3 SP, 4 SI. Values 5 to 9 mean the same, for every slice of the picture.",
            "I slices are coded without reference pictures, P slices predict from earlier pictures, B slices from earlier and later ones. SP and SI are the Extended profile's switching slices."),
        ("pic_parameter_set_id", "Number of the PPS this slice uses.", "That PPS in turn names the SPS. A number that was never sent makes the slice undecodable."),
        ("colour_plane_id", "Colour plane of the slice when the three planes are coded separately (0 = Y, 1 = Cb, 2 = Cr).", "Only present when separate_colour_plane_flag is 1."),
        ("frame_num", "Counter of reference frames in decoding order, wrapping at the size set in the SPS.",
            "A non-reference picture carries the value the next reference picture reuses. A jump larger than 1 means pictures were dropped, unless the SPS allows gaps in frame_num."),
        ("field_pic_flag", "1 = the slice belongs to a field picture; 0 = it belongs to a frame (possibly MBAFF).",
            "Streams coded as fields (PAFF) store two field pictures per frame; both slices then carry the same frame_num."),
        ("bottom_field_flag", "Field pictures only: 1 = bottom field, 0 = top field.", "The two fields of a frame normally arrive top first, but bottom-field-first material exists."),
        ("idr_pic_id", "Number that tells consecutive IDR pictures apart.", "Two IDR pictures in a row must not share it; slices of the same picture carry the same value."),
        ("pic_order_cnt_lsb", "Display order counter (low bits) of the picture; the decoder rebuilds the full count.",
            "Pictures are shown in increasing order count, so B-frames carry a value between those of their neighbours. Present when pic_order_cnt_type is 0."),
        ("delta_pic_order_cnt_bottom", "Order count distance of the bottom field to the top field of a frame picture.", "Only sent when the PPS allows it; 0 or absent means the fields are equal."),
        ("delta_pic_order_cnt[0]", "Order count offset of the top field (or frame) from the cycle in the SPS.", "Present when pic_order_cnt_type is 1 and delta_pic_order_always_zero_flag is 0."),
        ("delta_pic_order_cnt[1]", "Order count offset of the bottom field of a frame from the cycle in the SPS.", "Present when pic_order_cnt_type is 1 and delta_pic_order_always_zero_flag is 0."),
        ("redundant_pic_cnt", "0 = a normal (primary) picture; more than 0 = a redundant copy that decoders use only if the primary is lost.",
            "Only streams with redundant_pic_cnt_present_flag have it. Most decoders skip redundant slices."),
        ("direct_spatial_mv_pred_flag", "B slices: 1 = spatial direct prediction, 0 = temporal direct prediction.", "Selects how motion vectors of 'direct' macroblocks are derived."),
        ("num_ref_idx_active_override_flag", "1 = this slice states its own number of active reference pictures instead of the PPS default.", "The counts follow."),
        ("num_ref_idx_l0_active_minus1", "Number of reference pictures in list 0 for this slice, minus 1.", "List 0 is the main reference list of P and B slices."),
        ("num_ref_idx_l1_active_minus1", "Number of reference pictures in list 1 for this slice, minus 1 (B slices).", "List 1 is the second reference list of B slices."),
        ("ref_pic_list_modification", "Re-ordering of the reference picture lists of this slice.", "Instead of the default order (by distance in display order) the encoder lists the pictures it wants first."),
        ("pred_weight_table", "Explicit prediction weights of this slice (weighted prediction).", "Used for fades and brightness changes: reference samples are scaled and shifted before they are used."),
        ("dec_ref_pic_marking", "Reference picture marking: how this picture changes the set of reference pictures.",
            "It is either the automatic 'sliding window' or an explicit list of memory management operations. Present in reference pictures only."),
        ("cabac_init_idc", "Selects one of three context initialisation tables for the CABAC coder (0 to 2).", "Only present with CABAC in P, B and SP slices; the encoder picks the one that fits best."),
        ("slice_qp_delta", "Quantiser of this slice relative to pic_init_qp from the PPS.", "The slice quantiser is pic_init_qp + slice_qp_delta; lower means higher quality."),
        ("sp_for_switch_flag", "SP slices: 1 = the slice is a switching picture.", "Extended profile only."),
        ("slice_qs_delta", "Quantiser of the switching macroblocks of SP and SI slices, relative to pic_init_qs.", "Extended profile only."),
        ("disable_deblocking_filter_idc", "0 = deblocking filter on, 1 = off, 2 = on except across slice edges.", "Only present when the PPS has deblocking controls; otherwise the filter always runs."),
        ("slice_alpha_c0_offset_div2", "Deblocking strength offset (alpha and C0 tables) divided by 2; range -6 to 6.", "Positive values filter more strongly."),
        ("slice_beta_offset_div2", "Deblocking strength offset (beta table) divided by 2; range -6 to 6.", "Positive values filter more strongly."),
        ("slice_group_change_cycle", "Slice group pattern position of types 3 to 5 of flexible macroblock ordering.", "Together with slice_group_change_rate it says how far the pattern has moved."),
    ];

    private static (string Path, string Summary, string Detail)[] Modification() =>
    [
        ("ref_pic_list_modification_flag_l0", "1 = list 0 is re-ordered by the commands that follow.", "0 keeps the default order."),
        ("ref_pic_list_modification_flag_l1", "1 = list 1 is re-ordered by the commands that follow.", "0 keeps the default order. Only B slices have list 1."),
        ("modification_of_pic_nums_idc", "Command: 0 = subtract abs_diff_pic_num, 1 = add abs_diff_pic_num, 2 = use a long-term picture, 3 = end of commands.",
            "Commands 0 and 1 pick a short-term picture relative to the previously picked one; command 2 picks a long-term picture by its number."),
        ("abs_diff_pic_num_minus1", "Distance in picture numbers to the previously picked short-term picture, minus 1.", "Added or subtracted according to modification_of_pic_nums_idc."),
        ("long_term_pic_num", "Number of the long-term picture to place next in the list.", "Used with command 2."),
    ];

    private static (string Path, string Summary, string Detail)[] Weights() =>
    [
        ("luma_log2_weight_denom", "Base-2 logarithm of the luma weight denominator (0 to 7).", "A weight of w means w / 2^value of the reference sample."),
        ("chroma_log2_weight_denom", "Base-2 logarithm of the chroma weight denominator (0 to 7).", "Only present when the stream has chroma."),
        ("weights_l0", "Weights of the list 0 reference pictures: how many carry an explicit luma or chroma weight.", "Pictures without a flag use the default weight (no change)."),
        ("weights_l1", "Weights of the list 1 reference pictures: how many carry an explicit luma or chroma weight.", "Pictures without a flag use the default weight (no change)."),
    ];

    private static (string Path, string Summary, string Detail)[] Marking() =>
    [
        ("no_output_of_prior_pics_flag", "IDR pictures: 1 = pictures still waiting in the decoder buffer are discarded instead of shown.", "A value of 1 can lose the last frames before the IDR picture."),
        ("long_term_reference_flag", "IDR pictures: 1 = the IDR picture is kept as long-term reference; 0 = short-term.", "Long-term pictures stay until a command removes them."),
        ("adaptive_ref_pic_marking_mode_flag", "0 = sliding window (the oldest short-term reference is dropped automatically); 1 = explicit commands follow.",
            "Explicit commands are used by encoders that manage the reference set themselves, for example for long-term references."),
        ("memory_management_control_operation", "Command that changes the set of reference pictures; 0 ends the list.",
            "1 drops a short-term picture, 2 a long-term picture, 3 makes a short-term picture long-term, 4 sets the long-term limit, 5 drops all references and resets the picture order count, 6 makes the current picture long-term."),
        ("difference_of_pic_nums_minus1", "Commands 1 and 3: distance in picture numbers to the short-term picture concerned, minus 1.", "Counted back from the current picture."),
        ("long_term_pic_num", "Commands 2: number of the long-term picture to drop.", "Long-term pictures are numbered separately from short-term ones."),
        ("long_term_frame_idx", "Commands 3 and 6: long-term frame index to assign.", "Must stay below the limit set by command 4."),
        ("max_long_term_frame_idx_plus1", "Command 4: highest long-term frame index allowed, plus 1 (0 = no long-term frames).", "Long-term pictures above the limit are dropped."),
    ];
}
