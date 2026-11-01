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

    public static readonly RuleInfo NoMoov = new("layout.no-moov", Severity.Error, FindingBasis.Spec,
        "No movie box (moov)",
        "The file has no moov box, which holds the track list, the codec setup and the sample tables. Without it a player cannot find or decode anything, even if mdat is full of data. This is what an interrupted recording, upload or copy usually looks like, because most muxers write moov last. A file with only moof boxes is a media segment of a fragmented stream; it is played together with its initialization segment, which carries the moov.",
        "Look at the size of mdat: a large mdat without moov is a recording that was never finalized. Its samples may be recoverable with the help of a reference file made by the same device or encoder settings.")
    { Source = new("ISO/IEC 14496-12", "Movie Box (moov): exactly one"), MinSeverity = Severity.Info };

    public static readonly RuleInfo MultipleMoov = new("layout.multiple-moov", Severity.Warning, FindingBasis.Spec,
        "More than one movie box",
        "The file contains several moov boxes, but exactly one is allowed. Players differ in which one they use, so the same file can play differently (or not at all) depending on the player. This appears when a recording was appended to or a tool concatenated files without rewriting the structure.",
        "Compare the moov boxes in the box tree: the one that lists the most samples is usually the intended one.")
    { Source = new("ISO/IEC 14496-12", "Movie Box (moov): exactly one") };

    public static readonly RuleInfo NoFtyp = new("layout.no-ftyp", Severity.Info, FindingBasis.Interop,
        "No file type box (ftyp)",
        "ISO base media files start with a file type box that lists the brands the file complies with. Old QuickTime movies do not have one and are still valid, but many tools and web servers use it to recognise the format.",
        "Nothing to do for QuickTime (.mov) files. For an MP4 file a missing ftyp suggests the first bytes of the file were lost or overwritten.");

    public static readonly RuleInfo FtypNotFirst = new("layout.ftyp-not-first", Severity.Info, FindingBasis.Spec,
        "File type box is not the first box",
        "The file type box has to come before any variable-length box such as moov, mdat or free. Tools that sniff the format from the first bytes of a file (some upload services, browsers and thumbnailers) can fail to recognise a file that starts with something else.",
        "Check what comes before ftyp in the box tree; a stray free or wide box is harmless to most players.")
    { Source = new("ISO/IEC 14496-12", "File Type Box (ftyp): before any variable-length box") };

    public static readonly RuleInfo MoovAfterMdat = new("layout.moov-after-mdat", Severity.Info, FindingBasis.Interop,
        "Movie box is after the media data",
        "moov comes after mdat, so a player that downloads the file from the start cannot begin playback until the end of the file has been read (or a second request fetches the tail). It is the usual layout of a file that was just recorded.",
        "For streaming and progressive download, rewrite the file with the movie box in front (the 'fast start' layout).");

    public static IReadOnlyList<RuleInfo> All { get; } =
    [
        TruncatedBoxHeader, TruncatedExtendedHeader, InvalidBoxExtent, BoxExceedsFile, FormatUnconfirmed, DepthBudget, BoxBudget,
        HeaderBudget, NoMoov, MultipleMoov, NoFtyp, FtypNotFirst, MoovAfterMdat
    ];
}
