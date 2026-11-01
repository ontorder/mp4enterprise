using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;

namespace Mp4Enterprise.Engine.Formats.IsoBmff;

/// <summary>
/// Syntax rules shared by every box parser, so each parser reports "too short" or "unknown version" the same way
/// and the catalog carries the text once. Box-specific rules live beside the parser that knows the structure.
/// A parser never reports these for a box whose extent was already reported as damaged (the caller passes no sink).
/// </summary>
internal static class BoxRules
{
    public static readonly RuleInfo PayloadTooShort = new("box.payload-too-short", Severity.Error, FindingBasis.Spec,
        "Box payload too short",
        "The box is smaller than the fixed part of its structure, so its fields cannot all be read. Players either ignore the box or reject the file.",
        "Check which tool wrote this box. A box cut short inside a larger damaged region is reported separately as a layout problem.")
    { Source = new("ISO/IEC 14496-12", "Box and FullBox syntax") };

    public static readonly RuleInfo VersionUnsupported = new("box.version-unsupported", Severity.Info, FindingBasis.Limitation,
        "Box version not understood",
        "This box uses a version or format this tool does not decode, so its fields are not interpreted. This says nothing about the file being damaged.",
        "No action needed unless the field is important for your case; use another tool to read it.");

    public static IReadOnlyList<RuleInfo> All { get; } = [PayloadTooShort, VersionUnsupported];
}
