using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>
/// Rules raised by the leaf-box describers. Syntax problems that every box shares (payload too short, unknown version)
/// live in <see cref="BoxRules"/>. Findings are raised against the box being described, never on behalf of its children,
/// so a caller that describes every box of a file counts each problem once.
/// </summary>
internal static class BoxDescriberRules
{
    public static readonly RuleInfo ColrInvalid = new("color.colr-invalid", Severity.Warning, FindingBasis.Spec,
        "Colour information box breaks its syntax",
        "The colr box sets a bit that its syntax requires to be zero. Players usually ignore such a box or guess, so the picture may be shown with the wrong primaries, transfer function or range.",
        "Re-export the file with a tool that writes standard colour information and compare the container tags with the colour values inside the video stream.");

    public static readonly RuleInfo ColrReservedCode = new("color.colr-reserved-code", Severity.Warning, FindingBasis.Interop,
        "Colour information uses a reserved code",
        "The colr box carries a primaries, transfer or matrix code that the colour-code table (ITU-T H.273) keeps reserved. A player cannot know what such a code means and falls back to its own guess.",
        "Check how the colour tags were written; a typo or a tool that stores its own numbering are the usual causes.");

    public static readonly RuleInfo ColrUnspecified = new("color.colr-unspecified", Severity.Info, FindingBasis.Heuristic,
        "Colour information says nothing",
        "The colr box exists but states primaries, transfer and matrix as 'unspecified', so it adds no information. Players then pick a default from the picture size, which is usually right for SD and HD but not for HDR or wide-gamut video.",
        "If the video is not plain BT.709, write real colour values at export time.");

    public static readonly RuleInfo NclcNoRange = new("color.nclc-no-range", Severity.Info, FindingBasis.Heuristic,
        "QuickTime colour box has no range flag",
        "A QuickTime nclc colour box lists primaries, transfer and matrix but cannot say whether the picture uses limited (16-235) or full (0-255) range. Players assume limited range unless the video stream says otherwise.",
        "For full-range video use an ISO nclx box, which carries a range flag.");

    public static readonly RuleInfo MdcvInvalid = new("color.mdcv-invalid", Severity.Warning, FindingBasis.Spec,
        "Mastering display values are not plausible",
        "The mdcv box (HDR mastering display colour volume) holds values outside the allowed range, a maximum luminance of zero, or a maximum below the minimum. HDR displays use these numbers for tone mapping, so wrong values can make the picture too dark or clipped.",
        "Check the HDR metadata of the source and re-export with correct mastering display values. A box with every field zero is treated as 'not set' and reported as information only.")
    { MinSeverity = Severity.Info };

    public static readonly RuleInfo ClliInvalid = new("color.clli-invalid", Severity.Info, FindingBasis.Heuristic,
        "Content light level values look inconsistent",
        "The clli box states a maximum frame-average light level above the maximum content light level. An average of pixel values cannot be larger than their maximum, so one of the numbers is probably wrong. HDR players use them to decide how much to compress highlights.",
        "Recompute MaxCLL and MaxFALL from the final graded picture, or write 0 for 'unknown'.");

    public static readonly RuleInfo PaspInvalid = new("box.pasp-invalid", Severity.Warning, FindingBasis.Spec,
        "Pixel aspect ratio has a zero part",
        "The pasp box describes the shape of a pixel as horizontal:vertical spacing; both numbers must be positive. With a zero part the picture cannot be scaled, so players ignore the box or show the picture stretched.",
        "Use 1:1 for square pixels, or the real ratio (for example 16:11 for PAL widescreen).");

    public static readonly RuleInfo ClapInvalid = new("box.clap-invalid", Severity.Warning, FindingBasis.Spec,
        "Clean aperture is not valid",
        "The clap box describes the visible part of the coded picture as fractions. A denominator of zero makes a fraction meaningless, and an aperture larger than the coded picture cannot exist. Players that honour clap would crop or scale wrongly.",
        "Re-export the file; compare the clap values with the coded picture size.");

    public static readonly RuleInfo FreeLarge = new("box.free-large", Severity.Info, FindingBasis.Heuristic,
        "Large padding box inside the movie box",
        "A free/skip box inside moov is padding that lets editors grow the metadata without rewriting the file. A very large one is harmless but makes the movie box, which players must read before playing, bigger than needed.",
        "Informational. Remove the padding if the file is final and its startup size matters.");

    public static readonly RuleInfo UdtaUnterminated = new("box.udta-unterminated", Severity.Info, FindingBasis.Interop,
        "QuickTime user data has no terminator",
        "QuickTime ends a user-data box with four zero bytes. This QuickTime file does not, which is legal in ISO files. Some QuickTime-based readers may then misread the last atom.",
        "Informational for files meant for QuickTime or Final Cut; ISO MP4 files need no terminator.");

    public static readonly RuleInfo MetaHandlerMissing = new("box.meta-handler-missing", Severity.Info, FindingBasis.Spec,
        "Metadata box has no handler",
        "An ISO meta box is expected to contain a handler (hdlr) box that says what kind of metadata follows. Without it, readers have to guess the format of the content.",
        "Informational. Re-write the metadata with a tool that adds the handler box.");

    public static readonly RuleInfo IlstMalformed = new("box.ilst-malformed", Severity.Warning, FindingBasis.Interop,
        "Metadata item is malformed",
        "An item of the iTunes-style metadata list has no usable data box (it is too short or runs past the item). Players skip such items, so the tag - title, artist, cover art - silently disappears.",
        "Re-tag the file with a metadata editor.");

    public static readonly RuleInfo TrexMissing = new("movie.trex-missing", Severity.Warning, FindingBasis.Interop,
        "Fragmented file lacks defaults for a track",
        "A file with a movie-extends (mvex) box needs one trex box per track to give the defaults for its fragments. Without it, readers such as FFmpeg ignore every fragment of that track, so the track plays as empty.",
        "Check the muxer that wrote the file: it must write a trex box for every track in moov.");

    public static readonly RuleInfo DrefExternal = new("movie.dref-external", Severity.Warning, FindingBasis.Interop,
        "Media data is stored outside this file",
        "A data reference is not marked 'self-contained', so the track's samples live in another file or at a URL. This tool, and most players, can only read the file they were given, so those samples cannot be checked or played from here.",
        "Flatten or re-export the movie so that all media data is inside one file.");

    public static readonly RuleInfo TrefBadTrack = new("movie.tref-bad-track", Severity.Warning, FindingBasis.Spec,
        "Track reference points to a missing track",
        "A track reference (chapters, timecode, subtitles, hint...) names a track id that does not exist in the movie. Players cannot follow the reference, so the chapter list, timecode or related track is lost.",
        "Check the track ids in the reference box against the tkhd boxes; a muxer may have renumbered tracks.");

    public static readonly RuleInfo SgpdUnknownType = new("movie.sgpd-unknown-type", Severity.Info, FindingBasis.Heuristic,
        "Sample group of an unfamiliar type",
        "A sample group description has a grouping type that is not among the common registered ones (roll, prol, rap, seig, sap, sync, tele...), so its entries are shown as raw bytes. This says nothing about the file being damaged.",
        "Informational. Look the type up in the MP4 registration authority list if it matters.");

    public static readonly RuleInfo SbgpCountMismatch = new("movie.sbgp-count-mismatch", Severity.Warning, FindingBasis.Spec,
        "Sample-to-group table does not cover the track",
        "The entries of a sample-to-group box add up to a different number of samples than the track has. Readers then apply the group to the wrong samples (for example pre-roll or random-access marks), which can break seeking.",
        "Check the muxer: the runs in sbgp must add up to the track's sample count.");

    public static IReadOnlyList<RuleInfo> All { get; } =
    [
        ColrInvalid, ColrReservedCode, ColrUnspecified, NclcNoRange, MdcvInvalid, ClliInvalid, PaspInvalid, ClapInvalid,
        FreeLarge, UdtaUnterminated, MetaHandlerMissing, IlstMalformed, TrexMissing, DrefExternal, TrefBadTrack,
        SgpdUnknownType, SbgpCountMismatch
    ];
}
