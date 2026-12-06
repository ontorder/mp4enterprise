using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

/// <summary>
/// Rules about movie fragments (moof/traf/tfhd/tfdt/trun) and how their samples are resolved: which track a fragment
/// belongs to, where its sample data starts, which defaults its samples inherit and how its decode times continue.
/// They are raised while the fragment runs are indexed. Rules whose id starts with <c>fragment.cmaf-</c> belong to the
/// CMAF profile and are only evaluated when the file declares a CMAF brand; elsewhere they are not defects.
/// </summary>
internal static class FragmentRules
{
    public static readonly RuleInfo TfhdMissing = new("fragment.tfhd-missing", Severity.Error, FindingBasis.Spec,
        "Track fragment without a header",
        "Every track fragment (traf) must start with a track fragment header (tfhd), which names the track the samples belong to and where their data starts. Without it the runs of the fragment cannot be attributed to any track, so their samples are not indexed.",
        "Look at the traf in the box tree; a fragment cut while it was written, or a tool that dropped boxes, leaves this behind.")
    { Source = new("ISO/IEC 14496-12", "Track Fragment Header Box (tfhd)") };

    public static readonly RuleInfo UnknownTrack = new("fragment.unknown-track", Severity.Error, FindingBasis.Spec,
        "Track fragment refers to a track the movie does not have",
        "The track_ID of a track fragment header (tfhd) does not match the track id of any track in the movie box. Players skip such fragments, so their samples are never played. The samples are not indexed.",
        "Compare the track ids in tkhd with the one in tfhd. Segments that were joined with the initialization segment of a different encode produce this.")
    { Source = new("ISO/IEC 14496-12", "Track Fragment Header Box (track_ID)") };

    public static readonly RuleInfo MissingDefault = new("fragment.missing-default", Severity.Error, FindingBasis.Spec,
        "Sample value has no source in the fragment or the movie",
        "A sample of a track run (trun) leaves out a value, and neither the track fragment header (tfhd) nor the track extends box (trex) supplies a default. Without a size the sample cannot be located and without a duration it cannot be timed, so the run is not indexed and the samples after it wait for the next tfdt. Without sample flags the sync state is unknown, and without a sample description index no sample entry applies: those samples are indexed, but no group of pictures is derived from them and their bytes are not examined. No value is guessed.",
        "Check whether the movie has a trex box for the track (mvex) and which fields the tfhd and trun flags declare.")
    { Source = new("ISO/IEC 14496-12", "Track Extends Box / Track Fragment Header Box / Track Fragment Run Box"), MinSeverity = Severity.Warning, MaxSeverity = Severity.Error };

    public static readonly RuleInfo DescriptionIndex = new("fragment.description-index", Severity.Error, FindingBasis.Spec,
        "Fragment refers to a sample description that does not exist",
        "The sample description index that applies to a track fragment (from tfhd, or the trex default) is zero or larger than the number of entries in stsd. Its samples cannot be decoded with any known configuration.",
        "Compare the sample_description_index of tfhd and trex with the entries listed in stsd of the track.")
    { Source = new("ISO/IEC 14496-12", "Track Fragment Header Box (sample_description_index)") };

    public static readonly RuleInfo SequenceOrder = new("fragment.sequence-order", Severity.Warning, FindingBasis.Spec,
        "Fragment sequence numbers do not increase",
        "The sequence_number of the movie fragment header (mfhd) must increase from one fragment to the next in file order. A repeated or smaller number means fragments were reordered, duplicated or spliced from another stream; players that use it to detect lost fragments may drop data.",
        "Look at the mfhd of the fragment and of the one before it.")
    { Source = new("ISO/IEC 14496-12", "Movie Fragment Header Box (sequence_number)") };

    public static readonly RuleInfo DecodeTimeJump = new("fragment.decode-time-jump", Severity.Info, FindingBasis.Interop,
        "Fragment decode time does not continue the previous samples",
        "The base media decode time of a track fragment (tfdt) differs from the decode time at which the previous samples of the track end. A later time leaves a gap in the timeline; an earlier one makes decode times go backwards, which players and segmenters handle badly. The time in tfdt is used from that point on.",
        "Look at the tfdt of the fragment and at the durations of the samples before it. A gap can be deliberate (a pause in a live stream); going backwards points to joined or reordered segments.")
    { Source = new("ISO/IEC 14496-12", "Track Fragment Base Media Decode Time Box (tfdt)"), MinSeverity = Severity.Info, MaxSeverity = Severity.Warning };

    public static readonly RuleInfo FlagsConflict = new("fragment.flags-conflict", Severity.Warning, FindingBasis.Spec,
        "Track run has both first-sample flags and per-sample flags",
        "A track run (trun) may carry either first_sample_flags or a sample_flags field for every sample, not both. Readers disagree about which value applies to the first sample, so its sync state is ambiguous. The per-sample value is used here.",
        "Look at the flags of the trun.")
    { Source = new("ISO/IEC 14496-12", "Track Fragment Run Box (first_sample_flags)") };

    public static readonly RuleInfo EmptyWithSamples = new("fragment.empty-with-samples", Severity.Warning, FindingBasis.Spec,
        "Fragment declared empty but has samples",
        "The track fragment header (tfhd) sets duration-is-empty, which means the fragment has no samples, yet its track runs list samples. Readers that trust the flag skip them. The samples are indexed.",
        "Look at the flags of the tfhd and the sample count of its trun boxes.")
    { Source = new("ISO/IEC 14496-12", "Track Fragment Header Box (duration-is-empty)") };

    public static readonly RuleInfo DataOffsetInvalid = new("fragment.data-offset-invalid", Severity.Error, FindingBasis.Spec,
        "Track run data cannot be located",
        "The base data offset and the data offset of a track run do not give a position inside the file: the sum is negative or too large, or the base depends on an earlier track fragment whose data could not be determined. The samples of the run are not indexed.",
        "Look at base_data_offset in tfhd, the default-base-is-moof flag and data_offset in trun.")
    { Source = new("ISO/IEC 14496-12", "Track Fragment Header Box / Track Fragment Run Box (data_offset)") };

    public static readonly RuleInfo MehdDuration = new("fragment.mehd-duration", Severity.Info, FindingBasis.Interop,
        "Declared fragmented duration differs from the fragments",
        "The movie extends header (mehd) states the duration of the whole fragmented movie, but the samples of the longest track, moov and fragments together, last a different time. Players that show the length from mehd show the wrong one; the samples are what is played.",
        "Compare mehd with the duration of the longest track in the track view. Recordings that were stopped early or segments that were appended later produce this.")
    { Source = new("ISO/IEC 14496-12", "Movie Extends Header Box (fragment_duration)") };

    public static readonly RuleInfo CmafTfdtMissing = new("fragment.cmaf-tfdt-missing", Severity.Warning, FindingBasis.Spec,
        "CMAF track fragment without a decode time",
        "The file declares a CMAF brand, and CMAF requires every track fragment to carry a base media decode time (tfdt) so that each fragment can be decoded and placed on the timeline on its own. Without it the time is only known by adding up all earlier fragments. Outside CMAF and DASH this box is optional.",
        "Look at the traf boxes of the fragment; a packager that does not write tfdt is not CMAF conformant.")
    { Source = new("ISO/IEC 23000-19", "CMAF fragment constraints (TrackFragmentBaseMediaDecodeTimeBox)") };

    public static readonly RuleInfo CmafBaseOffset = new("fragment.cmaf-base-offset", Severity.Warning, FindingBasis.Spec,
        "CMAF track fragment does not address its data from the moof",
        "The file declares a CMAF brand, and CMAF requires track fragments to address their data relative to the start of their moof (default-base-is-moof set, no base_data_offset), so that a fragment can be moved or served on its own. Outside CMAF either form is allowed.",
        "Look at the flags and base_data_offset of the tfhd.")
    { Source = new("ISO/IEC 23000-19", "CMAF fragment constraints (TrackFragmentHeaderBox)") };

    public static IReadOnlyList<RuleInfo> All { get; } =
    [
        TfhdMissing, UnknownTrack, MissingDefault, DescriptionIndex, SequenceOrder, DecodeTimeJump, FlagsConflict,
        EmptyWithSamples, DataOffsetInvalid, MehdDuration, CmafTfdtMissing, CmafBaseOffset
    ];
}
