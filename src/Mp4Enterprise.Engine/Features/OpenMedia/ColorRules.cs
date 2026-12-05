using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;

namespace Mp4Enterprise.Engine.Features.OpenMedia;

internal static class ColorRules
{
    public static readonly RuleInfo MetadataConflict = new("color.metadata-conflict", Severity.Warning, FindingBasis.Interop,
        "Container and bitstream colour descriptions disagree",
        "Explicit colr codes or the nclx range flag disagree with the AVC VUI. The container description takes precedence in the file format, but players that use only the bitstream may render different colours. This compares declarations, not decoded pixel values.",
        "Compare colr with the SPS VUI and confirm the intended interpretation with the producer before changing metadata.")
    { Source = new("ISO/IEC 14496-15", "AVC sample entry colour information") };

    public static readonly RuleInfo HdrIncomplete = new("color.hdr-incomplete", Severity.Info, FindingBasis.Heuristic,
        "PQ video has no observed mastering display metadata",
        "The effective transfer characteristic is PQ (SMPTE ST 2084), but neither container mdcv nor observed mastering-display SEI was found. PQ alone does not require static HDR10 metadata; this is a hint, not an invalid-stream verdict. Limited bitstream scanning can miss metadata.",
        "Confirm the intended HDR format and scan the complete stream before concluding that mastering information is absent.");

    public static IReadOnlyList<RuleInfo> All { get; } = [MetadataConflict, HdrIncomplete];
}
