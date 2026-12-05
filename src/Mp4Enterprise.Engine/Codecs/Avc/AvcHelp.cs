using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>
/// Plain-language help for every field row the AVC describers record. The id of an entry is the row path; the parameter-set tables are written once
/// and expanded over the prefixes under which the same syntax appears (the avcC record and the NAL units of a sample).
/// </summary>
internal static partial class AvcHelp
{
    private const string AvccSource = "ISO/IEC 14496-15, AVCDecoderConfigurationRecord";
    private const string SpsSource = "ITU-T H.264, 7.4.2.1.1 (sequence parameter set semantics)";
    private const string ScalingSource = "ITU-T H.264, 7.3.2.1.1.1 (scaling list syntax)";
    private const string VuiSource = "ITU-T H.264, E.2.1 (VUI semantics)";
    private const string HrdSource = "ITU-T H.264, E.1.2 (HRD parameters syntax)";
    private const string PpsSource = "ITU-T H.264, 7.4.2.2 (picture parameter set semantics)";
    private const string SliceSource = "ITU-T H.264, 7.4.3 (slice header semantics)";
    private const string ModificationSource = "ITU-T H.264, 7.4.3.1 (reference picture list modification semantics)";
    private const string MarkingSource = "ITU-T H.264, 7.4.3.3 (decoded reference picture marking semantics)";
    private const string SeiSource = "ITU-T H.264, 7.3.2.3 and D.1.1 (SEI message syntax)";

    private static readonly string[] SpsPrefixes = ["avcC.sps.", "nal.sps."];
    private static readonly string[] VuiPrefixes = ["avcC.sps.vui.", "nal.sps.vui."];
    private static readonly string[] HrdPrefixes = ["avcC.sps.vui.nal_hrd.", "avcC.sps.vui.vcl_hrd.", "nal.sps.vui.nal_hrd.", "nal.sps.vui.vcl_hrd."];
    private static readonly string[] PpsPrefixes = ["avcC.pps.", "nal.pps."];
    private static readonly string[] HeaderPrefixes = ["nal.", "avcC.sps.", "avcC.pps.", "avcC.sps_ext."];

    /// <summary>One entry per row path, in a stable order.</summary>
    public static IReadOnlyList<HelpEntry> All { get; } = Build();

    private static List<HelpEntry> Build()
    {
        var entries = new List<HelpEntry>(640);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string[] prefixes, (string Path, string Summary, string Detail)[] items, string? source)
        {
            foreach (var prefix in prefixes)
            {
                foreach (var (path, summary, detail) in items)
                {
                    var id = prefix + path;
                    if (seen.Add(id)) entries.Add(new HelpEntry(id, summary, detail, source));
                }
            }
        }

        Add([""], Record(), AvccSource);
        Add([""], Nal(), null);
        Add(HeaderPrefixes, NalHeader(), null);
        Add(SpsPrefixes, Sps(), SpsSource);
        Add(SpsPrefixes, ScalingList(), ScalingSource);
        Add(VuiPrefixes, Vui(), VuiSource);
        Add(HrdPrefixes, Hrd(), HrdSource);
        Add(PpsPrefixes, Pps(), PpsSource);
        Add(PpsPrefixes, ScalingList(), ScalingSource);
        Add(["nal.slice."], Slice(), SliceSource);
        Add(["nal.slice.ref_pic_list_modification."], Modification(), ModificationSource);
        Add(["nal.slice.pred_weight_table."], Weights(), SliceSource);
        Add(["nal.slice.dec_ref_pic_marking."], Marking(), MarkingSource);
        Add(["nal.sei."], Sei(), SeiSource);
        Add(["nal.aud."], Aud(), null);
        return entries;
    }

    private static (string Path, string Summary, string Detail)[] Record() =>
    [
        ("avcC", "AVC decoder configuration record: the set-up data a player needs before the first sample.",
            "Stored in the avcC box of the sample entry. It repeats the profile and level and carries the parameter sets (SPS and PPS) that every slice depends on. A wrong or missing record can stop playback even when the samples themselves are fine."),
        ("avcC.configurationVersion", "Version of the record layout. Only version 1 exists.",
            "Any other value means the record cannot be read as specified, so a player may refuse the track."),
        ("avcC.AVCProfileIndication", "Profile of the stream, copied from the SPS (66 Baseline, 77 Main, 100 High, 110 High 10).",
            "A player can decide from the profile and level whether it can decode the stream at all, before it reads the SPS. It should equal profile_idc inside the SPS."),
        ("avcC.profile_compatibility", "The constraint flags of the SPS (constraint_set0 to 5 and two reserved bits), copied into the record.",
            "The flags narrow the profile; for example Constrained Baseline is Baseline with constraint_set1_flag set. Normally identical to the byte inside the SPS."),
        ("avcC.AVCLevelIndication", "Level of the stream, copied from the SPS (level_idc is 10 x the level, so 31 means level 3.1).",
            "The level caps picture size, macroblock rate and buffer size. Hardware decoders reject levels they do not support. With several SPS the record may hold the highest level used."),
        ("avcC.reserved_length_size", "Six reserved bits, normally all 1.", "Reserved by the file format. A different value does not change decoding but points to a careless writer."),
        ("avcC.lengthSizeMinusOne", "Width of the length prefix in front of every NAL unit in the samples, minus one (3 means 4 bytes).",
            "Each sample is a series of NAL units, each preceded by its byte count written with this many bytes. 0, 1 and 3 (1, 2 or 4 bytes) are allowed; 2 (3 bytes) is reserved. A wrong value garbles every sample."),
        ("avcC.reserved_sps_count", "Three reserved bits, normally all 1.", "Reserved by the file format."),
        ("avcC.numOfSequenceParameterSets", "Number of SPS NAL units stored in the record (0 to 31).",
            "The SPS holds picture size, profile, level and the frame ordering rules. avc1 and avc2 entries must carry them here; avc3 and avc4 entries may deliver them inside the samples instead."),
        ("avcC.numOfPictureParameterSets", "Number of PPS NAL units stored in the record (0 to 255).",
            "A PPS holds coding choices such as CAVLC or CABAC and weighted prediction. Same rule as for the SPS: required here for avc1 and avc2, optional for avc3 and avc4."),
        ("avcC.reserved_chroma_format", "Six reserved bits (normally all 1) of the High-profile extension of the record.", "Reserved by the file format."),
        ("avcC.chroma_format", "chroma_format_idc of the stream, repeated for High-family profiles (1 = 4:2:0, 2 = 4:2:2, 3 = 4:4:4).",
            "The extension (chroma format, bit depths, SPS extensions) is only defined for the High-family profiles. It lets a player choose a decoder without parsing the SPS."),
        ("avcC.reserved_bit_depth_luma", "Five reserved bits (normally all 1) in front of the luma bit depth.", "Reserved by the file format."),
        ("avcC.bit_depth_luma_minus8", "Luma bit depth minus 8 (0 = 8-bit, 2 = 10-bit), repeated from the SPS.",
            "Bit depths above 8 need a High 10 or higher profile, and many devices only play 8-bit H.264."),
        ("avcC.reserved_bit_depth_chroma", "Five reserved bits (normally all 1) in front of the chroma bit depth.", "Reserved by the file format."),
        ("avcC.bit_depth_chroma_minus8", "Chroma bit depth minus 8, repeated from the SPS (usually equal to the luma value).", "See the luma bit depth."),
        ("avcC.numOfSequenceParameterSetExt", "Number of SPS extension NAL units (type 13) stored in the record.",
            "SPS extensions describe auxiliary pictures such as an alpha plane. Ordinary video has none."),
        ("avcC.sps", "A sequence parameter set (SPS) stored in the record.",
            "The SPS defines picture size, profile, level, frame numbering, display order rules and optional VUI hints. A decoder needs it before it can decode any slice."),
        ("avcC.sps.sequenceParameterSetLength", "Byte size of the SPS NAL unit that follows (a 16-bit count).", "A size larger than the rest of the record makes the record unreadable."),
        ("avcC.pps", "A picture parameter set (PPS) stored in the record.",
            "The PPS defines picture-level coding tools: CAVLC or CABAC, weighted prediction, quantiser defaults, slice groups. Slices select it by number."),
        ("avcC.pps.pictureParameterSetLength", "Byte size of the PPS NAL unit that follows (a 16-bit count).", "A size larger than the rest of the record makes the record unreadable."),
        ("avcC.sps_ext", "An SPS extension (NAL type 13) stored in the record.", "Describes an auxiliary picture such as an alpha plane. Rare; this tool shows it as raw bytes."),
        ("avcC.sps_ext.sequenceParameterSetExtLength", "Byte size of the SPS extension NAL unit that follows (a 16-bit count).", "A size larger than the rest of the record makes the record unreadable."),
        ("avcC.sps_ext.sequence_parameter_set_extension", "Raw bytes of the SPS extension (auxiliary picture format and alpha settings).",
            "Auxiliary pictures are not decoded by this tool, so the content is shown as bytes."),
    ];

    private static (string Path, string Summary, string Detail)[] Nal() =>
    [
        ("nal", "One NAL unit (network abstraction layer unit) of the sample.",
            "A sample is a series of NAL units: picture slices, parameter sets, SEI messages and delimiters. Each group is one of them, listed in stream order."),
        ("nal.length", "Byte count of the NAL unit, read from the length prefix in front of it.",
            "The prefix is lengthSizeMinusOne + 1 bytes wide. A count that runs past the end of the sample means the sample is truncated or a length is damaged."),
        ("nal.sps", "A sequence parameter set (SPS) sent inside the sample (in-band).",
            "In-band parameter sets are normal in avc3 and avc4 entries. In avc1 and avc2 entries a copy that differs from the one in the sample entry is a compatibility risk."),
        ("nal.pps", "A picture parameter set (PPS) sent inside the sample (in-band).",
            "In-band parameter sets are normal in avc3 and avc4 entries. In avc1 and avc2 entries a copy that differs from the one in the sample entry is a compatibility risk."),
        ("nal.slice", "Slice header: the first part of a slice, naming the picture it belongs to and how it is predicted.",
            "A picture is made of one or more slices. The header tells the decoder which PPS to use, the picture's frame number and display order, and which reference pictures to use."),
        ("nal.sei", "SEI: supplemental enhancement information, side data that does not change how pictures are decoded.",
            "Carries timing, recovery points, HDR metadata or encoder settings. Players may ignore it, though some rely on it for random access or HDR display."),
        ("nal.aud", "Access unit delimiter: marks the start of a new picture (access unit).",
            "Optional. Broadcast and some hardware workflows require it; ordinary MP4 files normally omit it."),
    ];

    private static (string Path, string Summary, string Detail)[] NalHeader() =>
    [
        ("forbidden_zero_bit", "Must be 0. A 1 marks a damaged NAL unit or data that is not H.264.", "Decoders normally skip a NAL unit that has this bit set."),
        ("nal_ref_idc", "0 = not used for reference; 1 to 3 = a reference picture or important data such as parameter sets.",
            "For slices a non-zero value means later pictures may predict from this picture; 0 means it can be dropped without breaking others (typical for B-frames). Parameter sets normally use a non-zero value."),
        ("nal_unit_type", "Kind of NAL unit: 1 slice, 5 IDR slice, 6 SEI, 7 SPS, 8 PPS, 9 access unit delimiter, 12 filler.",
            "Types 1 and 5 carry the picture data; the others carry parameters or side information. Types 14, 15, 19, 20 and 21 belong to scalable video, multiview video and auxiliary pictures."),
    ];

    private static (string Path, string Summary, string Detail)[] Sei() =>
    [
        ("payload_type", "Kind of SEI message (1 picture timing, 5 user data, 6 recovery point, 137 mastering display, 144 content light level).",
            "Unknown types are skipped by decoders, so new kinds of side data can be added without breaking old players."),
        ("payload_size", "Byte size of the message payload.", "Sizes are written in 255-byte steps; a size that runs past the NAL unit makes the rest unreadable."),
        ("cpb_removal_delay", "Picture timing: wait before this picture is taken out of the decoder buffer, in clock ticks.",
            "Part of the buffer model that transport streams and broadcast encoders follow. Ordinary MP4 playback does not use it."),
        ("dpb_output_delay", "Picture timing: delay between taking the picture out of the buffer and showing it, in clock ticks.",
            "Together with cpb_removal_delay it fixes the display time of the picture in the buffer model."),
        ("pic_struct", "Picture timing: how the picture is displayed (frame, field, field pair, repeated field or frame).",
            "Interlaced and telecined material uses it to tell players about field order and repeats."),
        ("recovery_frame_cnt", "Recovery point: number of frames after this picture until the content is fully correct (0 = at once).",
            "Streams that start a GOP at a recovery point instead of an IDR picture (open GOP) rely on it for random access."),
        ("exact_match_flag", "Recovery point: 1 = decoding from here reproduces the pictures exactly.", "0 means the pictures after the recovery point may differ slightly from a decode that started earlier."),
        ("broken_link_flag", "Recovery point: 1 = the stream was cut here and some following pictures may refer to missing ones.", "Typical after splicing or when a clip was cut at a non-IDR point."),
        ("changing_slice_group_idc", "Recovery point: how changing slice groups behave while the decoder recovers.", "Only meaningful for streams that use flexible macroblock ordering."),
        ("uuid_iso_iec_11578", "Unregistered user data: 16-byte identifier of the producer of the data that follows.",
            "x264 uses dc45e9bd-e6d9-48b7-962c-d820d923eeef for its encoder settings string."),
        ("user_identifier", "Registered user data (ITU-T T.35): four-byte identifier, for example GA94 for ATSC closed captions.", "Tells which application defined the bytes that follow."),
        ("user_data_payload_byte", "The data bytes of the message, shown as text when they are printable.", "For x264 this is the version and the encoder options."),
        ("itu_t_t35_country_code", "Registered user data: country code of the provider (181 = United States).", "Together with the provider code it identifies the specification behind the data."),
        ("itu_t_t35_country_code_extension_byte", "Registered user data: extension of the country code, present when the country code is 255.", "Only used for countries that need a second code byte."),
        ("itu_t_t35_provider_code", "Registered user data: provider code (49 is used by ATSC for closed captions).", "Together with the country code it identifies the specification behind the data."),
        ("display_primaries_x", "Mastering display: x chromaticity of a primary in units of 0.00002 (order green, blue, red).",
            "Describes the colour gamut of the display the content was graded on (HDR10 metadata)."),
        ("display_primaries_y", "Mastering display: y chromaticity of a primary in units of 0.00002 (order green, blue, red).",
            "Describes the colour gamut of the display the content was graded on (HDR10 metadata)."),
        ("white_point_x", "Mastering display: x chromaticity of the white point in units of 0.00002.", "Part of the HDR10 mastering display metadata."),
        ("white_point_y", "Mastering display: y chromaticity of the white point in units of 0.00002.", "Part of the HDR10 mastering display metadata."),
        ("max_display_mastering_luminance", "Mastering display: peak luminance in units of 0.0001 cd/m2.", "10000000 means 1000 cd/m2. Displays use it to tone-map brighter content."),
        ("min_display_mastering_luminance", "Mastering display: lowest luminance in units of 0.0001 cd/m2.", "Describes the black level of the mastering display."),
        ("max_content_light_level", "Content light level: brightest single pixel in the stream (MaxCLL) in cd/m2.", "0 means unknown. Displays use it to decide how much to tone-map."),
        ("max_pic_average_light_level", "Content light level: highest frame-average brightness (MaxFALL) in cd/m2.", "0 means unknown. Displays use it to decide how much to tone-map."),
        ("preferred_transfer_characteristics", "Alternative transfer characteristics: the transfer function the stream prefers (18 = HLG).",
            "Lets a stream that the VUI marks as SDR be recognised as HLG by capable players, while others still show a usable picture."),
    ];

    private static (string Path, string Summary, string Detail)[] Aud() =>
    [
        ("primary_pic_type", "Which slice types the picture may contain: 0 I only, 1 I and P, 2 I, P and B, 3 to 7 add SI and SP slices.",
            "A hint for the decoder only; the slices themselves say what they are."),
    ];
}
