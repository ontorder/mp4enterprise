using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;

namespace Mp4Enterprise.Engine.Validate;

/// <summary>Rules about sample times, edit lists and the duration fields that have to agree with them.</summary>
internal static class TimeRules
{
    public static readonly RuleInfo ZeroDelta = new("time.zero-delta", Severity.Warning, FindingBasis.Interop,
        "Samples with a duration of zero",
        "Consecutive samples share the same decoding time because the duration in stts is 0. Players cannot tell them apart in time: some drop all but one, some report non-monotonic timestamps when the file is remuxed or segmented. Recorders that stamp frames with a coarse clock, and streams that were cut or joined carelessly, produce this. The last sample of a track is exempt because many muxers leave its duration at 0.",
        "Look at the sample list around the first occurrence: runs of zero-duration frames usually come from a source clock that did not advance.")
    { Source = new("ISO/IEC 14496-12", "Decoding Time to Sample Box (sample_delta)") };

    public static readonly RuleInfo HugeDelta = new("time.huge-delta", Severity.Warning, FindingBasis.Interop,
        "Sample duration of 2^31 ticks or more",
        "A single sample lasts at least 2^31 ticks. That reads as a negative number in readers that use signed 32-bit arithmetic and is far beyond any real frame, so it is nearly always a corrupt stts entry or an uninitialised value. Everything after the sample moves by that amount.",
        "Look at the stts entries; a value close to 0xFFFFFFFF usually means a negative number was written into an unsigned field.")
    { Source = new("ISO/IEC 14496-12", "Decoding Time to Sample Box (sample_delta)") };

    public static readonly RuleInfo CttsV0Signed = new("time.ctts-v0-signed", Severity.Info, FindingBasis.Spec,
        "Negative composition offsets stored in a version 0 table",
        "A version 0 composition offset table holds unsigned numbers, but some of its values are 2^31 or more. QuickTime, FFmpeg and most players read these as negative offsets, which is what the writer meant; a strict reader sees delays of hours and shows the frames in the wrong order. Version 1 of the table is the one that allows negative values.",
        "Rewriting the table as version 1 (with an edit list that skips the negative start) makes it unambiguous.")
    { Source = new("ISO/IEC 14496-12", "Composition Time to Sample Box (version)") };

    public static readonly RuleInfo NegativeCompositionOffset = new("time.negative-composition-offset", Severity.Info, FindingBasis.Interop,
        "Negative composition offsets",
        "The composition offset table has negative values (version 1). Newer editions of the specification allow them, but older parsers, some hardware decoders and simple players do not understand them, so the first frames or the audio/video sync can be off by the amount of the offset. An edit list normally compensates for it.",
        "Check the edit list of the track and test playback on the oldest player you need to support.")
    { Source = new("ISO/IEC 14496-12", "Composition Time to Sample Box (version 1)") };

    public static readonly RuleInfo CttsLarge = new("time.ctts-large", Severity.Warning, FindingBasis.Heuristic,
        "Composition offset of more than ten seconds",
        "The difference between decoding and presentation time of some samples is larger than ten seconds. The reordering delay of real video is a few frames, so an offset this large is almost certainly a corrupt value, which puts the frame far away from where it belongs.",
        "Compare with the frame rate: an offset of a few frame durations is normal, seconds are not.");

    public static readonly RuleInfo DuplicatePts = new("time.duplicate-pts", Severity.Warning, FindingBasis.Interop,
        "Samples with the same presentation time",
        "Two samples of a track have the same composition (presentation) time although their decoding times differ. A player shows only one of them or reports duplicate timestamps; most muxers refuse such input. Composition offsets (ctts) that do not match the frame order produce this.",
        "Look at the composition offsets around the first occurrence; the duplicates sit next to each other in decoding order.")
    { Source = new("ISO/IEC 14496-12", "Composition Time to Sample Box") };

    public static readonly RuleInfo EditMediaBeyondEnd = new("time.edit-media-beyond-end", Severity.Warning, FindingBasis.Spec,
        "Edit starts after the end of the media",
        "An edit list entry starts playing at a media time that is at or after the end of the samples of the track, so the entry presents nothing and the track plays as empty or silent. The edit list and the sample tables describe different recordings, or one of them was trimmed without the other.",
        "Compare the edit's media time with the duration of the track's samples.")
    { Source = new("ISO/IEC 14496-12", "Edit List Box (media_time)") };

    public static readonly RuleInfo EditMediaTimeNegative = new("time.edit-media-time-negative", Severity.Warning, FindingBasis.Spec,
        "Edit with an invalid media time",
        "The media time of an edit list entry is negative but not -1. Only -1 is defined (an empty edit); any other negative value has no meaning, and players either ignore the edit or misplace the track.",
        "Look at the elst entries of the track in the table view.")
    { Source = new("ISO/IEC 14496-12", "Edit List Box (media_time)") };

    public static readonly RuleInfo EditNonUnitRate = new("time.edit-nonunit-rate", Severity.Info, FindingBasis.Heuristic,
        "Edit with a playback rate other than 1",
        "An edit list entry asks for slow motion, fast forward or a freeze (rate 0). Many players ignore the rate, so the track is shown at normal speed and falls out of step with the other tracks.",
        "Confirm that this was intended; ordinary recordings use a rate of 1.");

    public static readonly RuleInfo DurationMdhdVsStts = new("time.duration-mdhd-vs-stts", Severity.Warning, FindingBasis.Interop,
        "Media duration disagrees with the sample durations",
        "The duration in the media header (mdhd) differs from the sum of the sample durations in stts by more than one sample. Players differ in which of the two they believe, so the file can report different lengths in different tools. A duration of 0 or all ones means the writer did not know it, which is what an unfinished recording or a live muxer leaves behind.",
        "Compare the two values; a difference of exactly 2^32 ticks means a 64-bit value was stored in 32 bits.")
    { Source = new("ISO/IEC 14496-12", "Media Header Box (duration) / Decoding Time to Sample Box"), MinSeverity = Severity.Info };

    public static readonly RuleInfo DurationTkhdVsEdits = new("time.duration-tkhd-vs-edits", Severity.Warning, FindingBasis.Spec,
        "Track duration disagrees with its edits",
        "The duration in the track header (tkhd, in movie timescale ticks) has to equal the sum of the track's edit durations, or the sample durations converted to the movie timescale when there is no edit list. Players use different ones of these numbers, so the length of the track differs between tools. Differences of a tenth of a second or less are informational under this tool's policy because small discrepancies occur in muxer output, including FFmpeg timecode tracks. This threshold does not guarantee that the difference is imperceptible or safe for frame-accurate editing.",
        "Compare the tkhd duration with the edit list and with the media duration shown for the track.")
    { Source = new("ISO/IEC 14496-12", "Track Header Box (duration)"), MinSeverity = Severity.Info };

    public static readonly RuleInfo DurationMvhdVsTracks = new("time.duration-mvhd-vs-tracks", Severity.Info, FindingBasis.Spec,
        "Movie duration disagrees with the longest track",
        "The duration in the movie header (mvhd) has to equal the duration of the longest track. A different value is mostly cosmetic, but progress bars and some players use it to decide when playback ends.",
        "Compare the movie duration with the track durations.")
    { Source = new("ISO/IEC 14496-12", "Movie Header Box (duration)") };

    public static readonly RuleInfo AvStartOffset = new("time.av-start-offset", Severity.Info, FindingBasis.Heuristic,
        "Audio and video start at different times",
        "After applying the edit lists, the first audio sample and the first video frame are presented at different times. Small offsets are normal (encoder delay, audio priming), larger ones show up as audio that starts late or video that waits for the sound.",
        "Check the edit lists of both tracks and, for a large offset, how the file was produced.")
    { MinSeverity = Severity.Info, MaxSeverity = Severity.Warning };

    public static IReadOnlyList<RuleInfo> All { get; } =
    [
        ZeroDelta, HugeDelta, CttsV0Signed, NegativeCompositionOffset, CttsLarge, DuplicatePts, EditMediaBeyondEnd,
        EditMediaTimeNegative, EditNonUnitRate, DurationMdhdVsStts, DurationTkhdVsEdits, DurationMvhdVsTracks, AvStartOffset
    ];
}
