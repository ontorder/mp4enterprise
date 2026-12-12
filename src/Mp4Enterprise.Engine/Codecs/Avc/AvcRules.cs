using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>Rules about H.264/AVC bitstreams inside MP4 tracks: decoder configuration, NAL structure, parameter sets, picture order and random access.</summary>
internal static class AvcRules
{
    // Decoder configuration and parameter sets

    public static readonly RuleInfo ConfigInvalid = new("avc.config-invalid", Severity.Error, FindingBasis.Spec,
        "avcC decoder configuration is malformed",
        "The avcC box tells a decoder the profile, level, NAL length size and the parameter sets of the video. Here it is cut short, has a version other than 1, or declares more parameter-set bytes than it contains. A decoder cannot read the parameter sets from it and usually refuses to start the video.",
        "Re-mux the file with a current tool (for example ffmpeg -c copy or GPAC) and compare the avcC box size with the counts it declares. A truncated or hand-edited avcC is the usual cause.");

    public static readonly RuleInfo LengthSizeReserved = new("avc.length-size-reserved", Severity.Error, FindingBasis.Spec,
        "NAL length size of 3 bytes is not allowed",
        "lengthSizeMinusOne = 2 would mean 3-byte length prefixes in front of every NAL unit. The AVC file format allows only 1, 2 or 4 bytes. FFmpeg tolerates 3, but Chrome and Android's Media3 refuse such a stream, so it plays in some players and fails in others.",
        "Re-mux the video with 4-byte NAL lengths, which is what virtually every muxer writes.");

    public static readonly RuleInfo ConfigNoSps = new("avc.config-no-sps", Severity.Warning, FindingBasis.Spec,
        "Sample entry carries no sequence parameter set",
        "An avc1/avc2 sample entry must list every sequence parameter set (SPS) in its avcC box, because players configure the decoder from it before reading the first frame. avc3/avc4 entries may deliver parameter sets inside the stream instead, which is reported only as information.",
        "If the entry is avc1, re-mux so that the SPS is stored in avcC. If the producer meant to send parameter sets in-band, the entry type should be avc3.")
    { MinSeverity = Severity.Info };

    public static readonly RuleInfo ConfigNoPps = new("avc.config-no-pps", Severity.Warning, FindingBasis.Spec,
        "Sample entry carries no picture parameter set",
        "An avc1/avc2 sample entry must list every picture parameter set (PPS) in its avcC box. Without it a player cannot decode the first frame unless the PPS is repeated inside the stream. avc3/avc4 entries may deliver parameter sets in-band, which is reported only as information.",
        "If the entry is avc1, re-mux so that the PPS is stored in avcC. If the producer meant to send parameter sets in-band, the entry type should be avc3.")
    { MinSeverity = Severity.Info };

    public static readonly RuleInfo PpsMissing = new("avc.pps-missing", Severity.Warning, FindingBasis.Spec,
        "Slice refers to a picture parameter set that was never delivered",
        "A slice names a picture parameter set id that is neither in the sample entry nor was sent in the stream before it. A decoder has no way to decode such a slice.",
        "Check that the sample entry used for these samples is the right one, and that the PPS was not dropped when the file was cut or edited.");

    public static readonly RuleInfo SpsMissing = new("avc.sps-missing", Severity.Warning, FindingBasis.Spec,
        "Slice refers to a sequence parameter set that was never delivered",
        "The picture parameter set used by a slice names a sequence parameter set id that is neither in the sample entry nor was sent in the stream before it. Without it the picture size and the slice syntax are unknown.",
        "Check that the sample entry used for these samples is the right one, and that the SPS was not dropped when the file was cut or edited.");

    public static readonly RuleInfo SpsParseFailed = new("avc.sps-parse-failed", Severity.Error, FindingBasis.Spec,
        "Sequence parameter set cannot be read",
        "The bytes of a complete SPS ended before its mandatory fields did, or contain a code that cannot be decoded. The decoder cannot learn picture size, reference structure or timing, so the video cannot be decoded.",
        "Look at the SPS rows in the details view. The SPS was probably truncated or damaged when the file was written or edited.");

    public static readonly RuleInfo PpsParseFailed = new("avc.pps-parse-failed", Severity.Error, FindingBasis.Spec,
        "Picture parameter set cannot be read",
        "The bytes of a complete PPS ended before its mandatory fields did, or hold a value outside the allowed range. Slices that use it cannot be decoded.",
        "Look at the PPS rows in the details view. The PPS was probably truncated or damaged when the file was written or edited.");

    public static readonly RuleInfo SpsValueInvalid = new("avc.sps-value-invalid", Severity.Error, FindingBasis.Spec,
        "Sequence parameter set value out of range",
        "A field in the SPS holds a value outside what H.264 allows (for example a reference-frame count above 16, a reserved profile number or level 0). Values that stop a decoder from working are Errors; values that decoders usually shrug off, such as an unknown profile number, are Warnings.",
        "Check the encoder or muxer that wrote the SPS; the message names the field and the value.")
    { MinSeverity = Severity.Warning, MaxSeverity = Severity.Error };

    public static readonly RuleInfo VuiInvalid = new("avc.vui-invalid", Severity.Warning, FindingBasis.Spec,
        "Video usability information holds an invalid value",
        "The optional VUI part of the SPS carries a reserved aspect-ratio code, a sample aspect ratio with a zero part, a timing record with a zero tick or time scale, or a reorder depth no decoder can have. Players may ignore the VUI, show the wrong aspect ratio or derive a wrong frame rate from it.",
        "Check the encoder settings for aspect ratio and frame rate; the message names the field and the value.");

    public static readonly RuleInfo ConfigSpsMismatch = new("avc.config-sps-mismatch", Severity.Info, FindingBasis.Interop,
        "avcC profile or level differs from the SPS",
        "The profile, compatibility flags or level written in the avcC box differ from what the SPS inside it says. The avcC level may legitimately be the highest of several SPS; a different profile is a clear inconsistency that makes players choose different decoders or reject the file.",
        "Re-mux so that the avcC header bytes are copied from the SPS (bytes 1 to 3 of the SPS NAL unit).")
    { MaxSeverity = Severity.Warning };

    public static readonly RuleInfo EntrySizeMismatch = new("avc.entry-size-mismatch", Severity.Warning, FindingBasis.Interop,
        "Sample entry size matches neither the coded nor the cropped picture size",
        "The width and height in the stsd sample entry are neither the coded size nor the cropped (displayed) size given by the SPS. Players that trust the sample entry will scale or letterbox the video wrongly, others will use the SPS and disagree with them.",
        "Check the muxer settings; the sample entry should state the cropped (displayed) size of the SPS.");

    // Samples and NAL units

    public static readonly RuleInfo NalLengthOverrun = new("avc.nal-length-overrun", Severity.Error, FindingBasis.Spec,
        "NAL length runs past the end of the sample",
        "In a length-prefixed sample every NAL unit starts with its byte count. Here a count is larger than what is left of the sample, so the sample is cut short or a length is damaged, and the pictures in it cannot be decoded reliably.",
        "Compare the sample size in the sample table with the NAL lengths; a wrong stsz entry or a truncated mdat is the usual cause. Also check the NAL length size in avcC.");

    public static readonly RuleInfo NalTiling = new("avc.nal-tiling", Severity.Warning, FindingBasis.Spec,
        "Stray bytes after the last NAL unit",
        "The last NAL unit of a sample ends and some bytes remain that are too few to hold another length prefix and NAL header. Decoders skip them or fail depending on the implementation.",
        "Check the sample sizes in the sample table; padding or a wrong size was added after the NAL units.");

    public static readonly RuleInfo ZeroLengthNal = new("avc.zero-length-nal", Severity.Info, FindingBasis.Spec,
        "NAL unit of length zero",
        "A length prefix of zero introduces a NAL unit without even a header byte. Decoders skip it, but some strict ones treat it as a damaged sample.",
        "Usually harmless padding; remove it if a particular player stumbles on this stream.");

    public static readonly RuleInfo ForbiddenBit = new("avc.forbidden-bit", Severity.Error, FindingBasis.Spec,
        "NAL unit header has the forbidden bit set",
        "The first bit of every NAL unit header must be zero. A one means the data is damaged or is not an H.264 NAL unit (for example because the NAL length size is wrong), and decoders discard the NAL unit.",
        "Check the NAL length size in avcC and whether the sample bytes were corrupted.");

    public static readonly RuleInfo ReservedNalType = new("avc.reserved-nal-type", Severity.Info, FindingBasis.Spec,
        "NAL unit of a reserved or unspecified type",
        "The NAL unit type is one the standard leaves unspecified or reserved. Decoders must ignore such units, so it does no harm, but it can be a sign of a damaged stream or of a producer's private data.",
        "Look at the producer; a private NAL type may be harmless, while many of them can mean the NAL length size is wrong.");

    public static readonly RuleInfo NalRefIdcInvalid = new("avc.nal-ref-idc-invalid", Severity.Error, FindingBasis.Spec,
        "nal_ref_idc is not allowed for this NAL unit type",
        "An IDR picture must be a reference picture, so its nal_ref_idc may not be zero (Error). SEI, access unit delimiter, end-of-sequence, end-of-stream and filler NAL units should have nal_ref_idc zero (reported as information, because decoders ignore it). Decoders may drop such an IDR picture or mishandle the stream.",
        "Check the encoder or the tool that rewrote the NAL unit headers.")
    { MinSeverity = Severity.Info };

    public static readonly RuleInfo AnnexBInMp4 = new("avc.annexb-in-mp4", Severity.Error, FindingBasis.Spec,
        "Annex B start codes found where NAL lengths are expected",
        "The sample starts with 00 00 01 or 00 00 00 01 instead of a length prefix, which means the video was copied into the MP4 as a raw Annex B stream without conversion. Most players cannot decode such a track. It is also a hint about the producer: a tool that skipped the Annex B to length-prefix conversion.",
        "Re-mux with a tool that converts Annex B to length-prefixed NAL units (for example ffmpeg -c copy with the h264_mp4toannexb direction reversed, or GPAC).");

    public static readonly RuleInfo SliceHeaderInvalid = new("avc.slice-header-invalid", Severity.Error, FindingBasis.Spec,
        "Slice header holds a value out of range",
        "A slice header has a value outside what H.264 allows (for example a first macroblock beyond the picture, a slice type above 9, or more reference indices than allowed). A decoder rejects the slice, which shows up as a missing or corrupt picture.",
        "The message names the value. Check whether the sample is damaged or the parameter sets used for it are the wrong ones.");

    public static readonly RuleInfo SampleNoVcl = new("avc.sample-no-vcl", Severity.Warning, FindingBasis.Interop,
        "Sample contains no slice data",
        "A video sample is expected to hold at least one picture slice (NAL type 1 to 5). A sample without one, for example only parameter sets or SEI, shows no picture, and players may stall or count it as a dropped frame.",
        "Look at the NAL units of the sample. Such samples are sometimes left by editing tools that cut inside an access unit.");

    public static readonly RuleInfo SampleMultiplePictures = new("avc.sample-multiple-pictures", Severity.Warning, FindingBasis.Interop,
        "Sample contains more than one picture",
        "An MP4 sample should hold exactly one coded picture (one access unit). Several pictures in one sample confuse timing: players show one frame and skip the others. Two fields that together form one frame in a single sample are legitimate and only reported as information.",
        "Check how the video was muxed; an Annex B stream muxed without access-unit splitting is the typical cause.")
    { MinSeverity = Severity.Info };

    public static readonly RuleInfo PictureSplitAcrossSamples = new("avc.picture-split-across-samples", Severity.Warning, FindingBasis.Interop,
        "One picture is spread over several samples",
        "The slices at the start of a sample belong to the same picture as the end of the previous sample. Every sample must hold complete pictures; otherwise players present parts of a frame with the wrong timestamp.",
        "Check the muxer: it split an access unit across samples, for example one slice per sample.");

    // Random access and GOP structure

    public static readonly RuleInfo FirstSampleNotRandomAccess = new("avc.first-sample-not-random-access", Severity.Warning, FindingBasis.Interop,
        "First sample is not a random access point",
        "Decoding must start at an IDR picture, or at an I picture marked by a recovery-point SEI (an open-GOP start, reported only as information). A first sample that is neither gives a decoder nothing to predict from, so the first frames are missing or garbled.",
        "Check whether the start of the file was cut from the middle of a GOP; re-cut at a keyframe.")
    { MinSeverity = Severity.Info };

    public static readonly RuleInfo SyncSampleIsInter = new("avc.sync-sample-is-inter", Severity.Warning, FindingBasis.Interop,
        "Sync sample holds a P or B picture",
        "The sample table (stss) lists this sample as a sync sample, so players seek to it and start decoding there, but its picture depends on earlier pictures. After a seek the picture is garbled until the next real keyframe.",
        "Rebuild the sync-sample table from the stream, or re-encode with regular IDR frames.");

    public static readonly RuleInfo RandomAccessNotMarked = new("avc.random-access-not-marked", Severity.Info, FindingBasis.Heuristic,
        "Keyframe not listed as a sync sample",
        "An IDR picture (or an I picture with a recovery-point SEI) is not marked as a sync sample in the sample table. Players that seek by sync samples cannot jump to it, so seeking is coarser than it could be. Open-GOP files may legitimately list only some of these.",
        "If seeking is imprecise, rebuild the sync-sample table from the stream.");

    public static readonly RuleInfo FrameNumGap = new("avc.frame-num-gap", Severity.Info, FindingBasis.Heuristic,
        "frame_num jumps without a keyframe",
        "frame_num counts reference pictures. It jumped by more than the next value after the previous reference picture, which normally means pictures were dropped (cut file, lost data). The SPS may explicitly allow such gaps (reported as information); otherwise decoders conceal the missing frames.",
        "Check whether frames were removed after encoding, or whether the file was cut and joined.")
    { MaxSeverity = Severity.Warning };

    public static readonly RuleInfo PocOrderVsCts = new("avc.poc-order-vs-cts", Severity.Warning, FindingBasis.Interop,
        "Display order in the stream disagrees with the container's timestamps",
        "The order in which pictures should be shown according to the stream (picture order count) differs from the order given by the container's composition times, in many places. Players follow one or the other, so frames are shown out of order or the timeline stutters.",
        "Check how the composition offsets (ctts) were generated; the muxer probably did not account for B-frame reordering.")
    {
        Parameters =
        [
            new("block-size", "64 pictures", "Pictures are compared in blocks of up to 64 consecutive pictures in decoding order inside one coded video sequence; only blocks of at least 8 pictures are compared."),
            new("displaced-pictures", "4 and 1/8 of the block", "In display order by picture order count, the pictures that are not part of the longest run also ordered by composition time are the displaced ones. A block is clearly out of order when at least 4 pictures, and at least an eighth of the block, are displaced."),
            new("systematic-blocks", "2 blocks and 25 %", "At least two blocks, and a quarter of all compared blocks, must be clearly out of order before the finding is a Warning; otherwise it is reported as information."),
            new("comparison", "rank order", "Only the order of the values within a block is compared, never their magnitudes.")
        ]
    };

    public static readonly RuleInfo PocOrderVsCtsIsolated = new("avc.poc-order-vs-cts-isolated", Severity.Info, FindingBasis.Heuristic,
        "A few pictures are out of display order",
        "A few pictures are ordered differently by the stream (picture order count) than by the container's composition times. A handful of such cases can come from edits or from streams with unusual reordering and are only reported as information.",
        "If playback shows frames out of order, check the composition offsets (ctts) around the affected samples.");

    public static readonly RuleInfo PocDuplicate = new("avc.poc-duplicate", Severity.Info, FindingBasis.Heuristic,
        "Two pictures share the same picture order count",
        "Within one coded video sequence every picture should have its own picture order count. Equal values mean the display order of those pictures is undefined; this can happen after cutting and joining streams.",
        "Check whether streams were concatenated without an IDR picture at the join.");

    public static readonly RuleInfo PocIdrNonzero = new("avc.poc-idr-nonzero", Severity.Info, FindingBasis.Heuristic,
        "IDR picture does not start the picture order count at zero",
        "The first picture of a coded video sequence normally has picture order count 0. A different value is legal but unusual; it can mean the stream was edited or produced by an unusual encoder.",
        "Usually harmless. Check the producer if timing at this point looks wrong.");

    public static readonly RuleInfo ResolutionChange = new("avc.resolution-change", Severity.Warning, FindingBasis.Interop,
        "Picture size changes inside one sample entry",
        "The coded or displayed picture size changes at an IDR picture although the track keeps using the same sample entry. Many players keep the size they started with, so the picture is cropped, stretched or the decoder restarts and stalls.",
        "Split the video at the change into separate sample entries, or re-encode to a fixed size.");

    public static readonly RuleInfo ParamSetChangeInband = new("avc.param-set-change-inband", Severity.Info, FindingBasis.Heuristic,
        "Parameter sets change inside the stream",
        "An SPS or PPS sent inside the stream differs from the one used before. avc3/avc4 tracks may do this on purpose; the decoder then reconfigures, which some players handle with a short stall.",
        "No action needed unless playback glitches at these points.");

    public static readonly RuleInfo ParamSetInbandDiffers = new("avc.param-set-inband-differs", Severity.Warning, FindingBasis.Interop,
        "In-stream parameter set differs from the sample entry",
        "In an avc1/avc2 track the parameter sets belong in the sample entry. A parameter set inside the stream that differs from it makes players disagree about which one to use, depending on whether they honour in-band updates.",
        "Re-mux so that all parameter sets are in the avcC box, or use an avc3/avc4 sample entry when in-band changes are intended.");

    public static readonly RuleInfo ReorderExceedsVui = new("avc.reorder-exceeds-vui", Severity.Info, FindingBasis.Heuristic,
        "Picture reordering exceeds the VUI promise",
        "The stream needs more pictures delayed before output than max_num_reorder_frames in the VUI declares. A decoder that trusts the VUI outputs pictures too early and may show them out of order.",
        "Compare the encoder's B-frame / reorder setting with the VUI bitstream restriction.");

    public static readonly RuleInfo VuiFpsMismatch = new("avc.vui-fps-mismatch", Severity.Info, FindingBasis.Heuristic,
        "VUI frame rate differs from the container's frame rate",
        "The frame rate stated by the VUI timing information is different from the one implied by the sample durations of a constant-frame-rate track. Players that use the VUI show a different speed than players that use the container.",
        "Check the frame rate settings of the encoder and the muxer.");

    public static readonly RuleInfo ProfileConstraint = new("avc.profile-constraint", Severity.Info, FindingBasis.Heuristic,
        "Stream uses a feature its declared profile does not allow",
        "The stream uses a tool (for example B slices, CABAC, 8x8 transform or interlaced coding) that the declared profile does not include. Real encoders sometimes mislabel the profile; strict decoders and hardware may refuse a stream that exceeds its profile.",
        "Check the profile in the SPS against the encoder settings.");

    public static readonly RuleInfo LevelTooLow = new("avc.level-too-low", Severity.Info, FindingBasis.Heuristic,
        "Picture size or macroblock rate exceeds the declared level",
        "The picture size, macroblock rate or decoded-picture-buffer need is larger than the declared level allows. Hardware decoders choose their configuration from the level and may refuse the stream.",
        "Check the level in the SPS against the encoder settings; re-encode with a higher level if the stream is correct.");

    public static readonly RuleInfo EmulationPreventionIllegal = new("avc.emulation-prevention-illegal", Severity.Error, FindingBasis.Spec,
        "NAL unit contains a byte pattern that must be escaped",
        "Inside a NAL unit the byte sequences 00 00 00, 00 00 01 and 00 00 02 must never appear; the encoder inserts a 03 byte (emulation prevention). Without it the data looks like a start code and decoders mis-parse it.",
        "The sample is damaged or was rewritten by a tool that does not escape NAL data correctly.");

    public static readonly RuleInfo NalTrailingZeroBytes = new("avc.nal-trailing-zero-bytes", Severity.Info, FindingBasis.Spec,
        "NAL unit ends with zero bytes",
        "A NAL unit must not end with a 00 byte. Trailing zeros come from padding or from a muxer that kept Annex B stuffing. Decoders ignore them.",
        "Harmless in most players; remove the padding for strict conformance.");

    public static readonly RuleInfo SeiMalformed = new("avc.sei-malformed", Severity.Warning, FindingBasis.Spec,
        "SEI message is cut or shorter than its syntax",
        "An SEI message says it is longer than the NAL unit that holds it, or its payload is shorter than the fields its type requires. Decoders skip such messages, so colour, HDR or caption data in them is lost.",
        "Look at the tool that wrote or edited the SEI; re-encoding or re-muxing from the source is the only repair.");

    // Must stay the last member: static initialisers run in textual order.
    public static IReadOnlyList<RuleInfo> All { get; } =
    [
        ConfigInvalid, LengthSizeReserved, ConfigNoSps, ConfigNoPps, PpsMissing, SpsMissing, SpsParseFailed, PpsParseFailed,
        SpsValueInvalid, VuiInvalid, ConfigSpsMismatch, EntrySizeMismatch,
        NalLengthOverrun, NalTiling, ZeroLengthNal, ForbiddenBit, ReservedNalType, NalRefIdcInvalid, AnnexBInMp4, SliceHeaderInvalid,
        SampleNoVcl, SampleMultiplePictures, PictureSplitAcrossSamples,
        FirstSampleNotRandomAccess, SyncSampleIsInter, RandomAccessNotMarked,
        FrameNumGap, PocOrderVsCts, PocOrderVsCtsIsolated, PocDuplicate, PocIdrNonzero,
        ResolutionChange, ParamSetChangeInband, ParamSetInbandDiffers, ReorderExceedsVui, VuiFpsMismatch,
        ProfileConstraint, LevelTooLow, EmulationPreventionIllegal, NalTrailingZeroBytes, SeiMalformed
    ];
}
