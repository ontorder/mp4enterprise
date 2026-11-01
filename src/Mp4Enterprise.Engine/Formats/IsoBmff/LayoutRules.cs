using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;

namespace Mp4Enterprise.Engine.Formats.IsoBmff;

/// <summary>Rules about the box skeleton of the file and the analysis budgets that stopped a scan early.</summary>
internal static class LayoutRules
{
    public static readonly RuleInfo TruncatedBoxHeader = new("layout.truncated-box-header", Severity.Warning, FindingBasis.Spec,
        "Truncated box header",
        "Fewer than 8 bytes remain where a box header (4-byte size + 4-byte type) was expected. The region ends in the middle of a header, which usually means the file was cut short, a size field before it is wrong, or a few stray bytes were appended after the last box.",
        "Compare the file size with what the recorder or uploader reported, and check the declared size of the previous box.")
    { Source = new("ISO/IEC 14496-12", "Box header (size, type)") };

    public static readonly RuleInfo TruncatedExtendedHeader = new("layout.truncated-extended-header", Severity.Warning, FindingBasis.Spec,
        "Truncated extended box header",
        "A box announced a 64-bit size (size field = 1) or a UUID type, but the extra header bytes do not fit in the enclosing region.",
        "This is almost always truncation. Check whether the file ends inside this box.")
    { Source = new("ISO/IEC 14496-12", "Box header (largesize, usertype)") };

    public static readonly RuleInfo InvalidBoxExtent = new("layout.invalid-box-extent", Severity.Warning, FindingBasis.Spec,
        "Invalid box size",
        "The box size is smaller than its own header, or it extends past the end of the box that contains it. Everything after this point inside that container cannot be located reliably.",
        "A size field is corrupt, or the file was edited by a tool that did not update the parent box sizes.")
    { Source = new("ISO/IEC 14496-12", "Box header (size)") };

    public static readonly RuleInfo BoxExceedsFile = new("layout.box-exceeds-file", Severity.Error, FindingBasis.Spec,
        "Top-level box extends past the end of the file",
        "A top-level box declares more bytes than the file contains. The file was cut inside that box: an interrupted recording, upload or copy. Data inside the box that is present may still be usable; a missing movie header (moov) means players cannot play the file at all.",
        "Compare the file size with the original. If this is mdat and there is no moov, the recording never finished and a repair needs a reference or the sample tables must be reconstructed from the data.")
    { Source = new("ISO/IEC 14496-12", "Box header (size)") };

    public static readonly RuleInfo FormatUnconfirmed = new("layout.format-unconfirmed", Severity.Warning, FindingBasis.Limitation,
        "Format not confirmed",
        "No ftyp, moov or moof box was found at the top level, so this file could not be confirmed as ISO base media (MP4/MOV). The file extension is not evidence.",
        "Check that this is really an MP4/MOV file. Raw H.264/AAC streams, MPEG-TS and damaged files all look like this.");

    public static readonly RuleInfo DepthBudget = new("limit.depth-budget", Severity.Info, FindingBasis.Limitation,
        "Nesting depth limit reached",
        "A container nested deeper than the configured limit, so its children were not inspected. Coverage is partial.",
        "Raise the depth limit if the file is legitimate; absurd nesting is also a sign of a damaged or hostile file.");

    public static readonly RuleInfo BoxBudget = new("limit.box-budget", Severity.Info, FindingBasis.Limitation,
        "Box limit reached",
        "The scan stopped after the configured number of boxes. Boxes after that point were not inspected and any conclusion about them is unknown.",
        "Raise the box limit for very long fragmented files, or check whether the file contains an unreasonable number of tiny boxes.");

    public static readonly RuleInfo HeaderBudget = new("limit.header-byte-budget", Severity.Info, FindingBasis.Limitation,
        "Header read budget reached",
        "The scan stopped after reading the configured number of header bytes. Boxes after that point were not inspected.",
        "Raise the header byte budget if the file is legitimate.");

    public static IReadOnlyList<RuleInfo> All { get; } =
        [TruncatedBoxHeader, TruncatedExtendedHeader, InvalidBoxExtent, BoxExceedsFile, FormatUnconfirmed, DepthBudget, BoxBudget, HeaderBudget];
}
