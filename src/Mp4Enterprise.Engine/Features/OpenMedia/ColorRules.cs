using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;

namespace Mp4Enterprise.Engine.Features.OpenMedia;

internal static class ColorRules
{
    public static readonly RuleInfo MetadataConflict = new("color.metadata-conflict", Severity.Warning, FindingBasis.Interop,
        "Container and bitstream colour descriptions disagree",
        "The colour codes or the range flag of a colr box differ from what the SPS VUI declares for samples of the same sample entry. Players read one or the other, so the same file can be shown with different colours. Both declarations are reported; this compares declarations, not decoded pixel values.",
        "Compare colr with the SPS VUI and confirm the intended interpretation with the producer before changing metadata.")
    { Source = new("ISO/IEC 14496-15", "AVC sample entry colour information") };

    public static readonly RuleInfo HdrMetadataConflict = new("color.hdr-metadata-conflict", Severity.Warning, FindingBasis.Interop,
        "Container HDR metadata differs from the bitstream SEI",
        "The mastering display or content light level stored in the sample entry is not the one carried by the SEI messages of the video. Players read one or the other, so the same file can be tone-mapped differently. Decoded pixels were not checked.",
        "Compare the mdcv and clli boxes with SEI messages 137 and 144 and ask the producer which is intended; a remux that copied the boxes from another source is a common cause.");

    public static readonly RuleInfo HdrIncomplete = new("color.hdr-incomplete", Severity.Info, FindingBasis.Heuristic,
        "PQ video has no observed mastering display metadata",
        "The effective transfer characteristic is PQ (SMPTE ST 2084), but neither container mdcv nor observed mastering-display SEI was found. PQ alone does not require static HDR10 metadata; this is a hint, not an invalid-stream verdict. Limited bitstream scanning can miss metadata.",
        "Confirm the intended HDR format and scan the complete stream before concluding that mastering information is absent.");

    public static IReadOnlyList<RuleInfo> All { get; } = [MetadataConflict, HdrMetadataConflict, HdrIncomplete];
}
