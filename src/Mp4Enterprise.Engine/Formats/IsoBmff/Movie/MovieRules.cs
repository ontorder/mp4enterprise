using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

/// <summary>Rules about the movie header, the track list and the boxes every track must carry.</summary>
internal static class MovieRules
{
    public static readonly RuleInfo NoMovieHeader = new("movie.no-mvhd", Severity.Error, FindingBasis.Spec,
        "Movie header (mvhd) missing",
        "The movie box (moov) has no movie header. mvhd carries the movie timescale that every movie-level duration and every edit list is measured in, so without it durations cannot be interpreted.",
        "A muxer that was interrupted while writing moov, or a tool that rewrote moov and dropped mvhd, produces this.")
    { Source = new("ISO/IEC 14496-12", "Movie Box (moov) / Movie Header Box (mvhd)") };

    public static readonly RuleInfo ZeroMovieTimescale = new("movie.mvhd-zero-timescale", Severity.Error, FindingBasis.Spec,
        "Movie timescale is zero",
        "mvhd declares a timescale of 0 ticks per second, so no movie duration, track duration or edit can be turned into seconds. Some players substitute 1 tick per second, which makes every duration absurd.",
        "Look at the tool that wrote the file; the timescale is normally 1000 or 90000.")
    { Source = new("ISO/IEC 14496-12", "Movie Header Box (timescale)") };

    public static readonly RuleInfo NoTracks = new("movie.no-tracks", Severity.Error, FindingBasis.Spec,
        "Movie has no tracks",
        "The movie box contains no track (trak) boxes, so there is nothing to play.",
        "If the file is large, the recording probably never got its tracks written: the media data may still be recoverable from mdat.")
    { Source = new("ISO/IEC 14496-12", "Movie Box (moov)") };

    public static readonly RuleInfo DuplicateTrackId = new("movie.duplicate-track-id", Severity.Error, FindingBasis.Spec,
        "Two tracks share a track ID",
        "Track IDs must identify a track uniquely. Edit lists, references between tracks and fragments find tracks by ID, so with a duplicate ID the wrong track may be picked.",
        "Usually caused by merging or copying tracks with a tool that does not renumber them.")
    { Source = new("ISO/IEC 14496-12", "Track Header Box (track_ID)") };

    public static readonly RuleInfo ZeroTrackId = new("movie.zero-track-id", Severity.Warning, FindingBasis.Spec,
        "Track ID is zero",
        "A track_ID of 0 is not allowed. Most players cope, but fragmented files and track references that point at ID 0 do not work.",
        "Check the tool that wrote the file.")
    { Source = new("ISO/IEC 14496-12", "Track Header Box (track_ID)") };

    public static readonly RuleInfo NextTrackIdLow = new("movie.next-track-id-low", Severity.Info, FindingBasis.Spec,
        "next_track_ID is not larger than the existing track IDs",
        "mvhd.next_track_ID should be larger than every track_ID in use. It only matters to a tool that adds a track later, which may then reuse an ID.",
        "No action needed unless you plan to add tracks to this file.")
    { Source = new("ISO/IEC 14496-12", "Movie Header Box (next_track_ID)") };

    public static readonly RuleInfo MissingBox = new("movie.missing-box", Severity.Error, FindingBasis.Spec,
        "Required box missing in track",
        "A box that every track must contain is absent (tkhd, mdia, mdhd, hdlr, minf, stbl or stsd). Without it the track's timing, type or sample table cannot be known and players usually drop the track.",
        "Look at the box tree under the track to see how much of it survived; a cut-off moov often loses its last boxes.")
    { Source = new("ISO/IEC 14496-12", "Track Box (trak) children"), MinSeverity = Severity.Info };

    public static readonly RuleInfo ZeroMediaTimescale = new("movie.zero-media-timescale", Severity.Error, FindingBasis.Spec,
        "Media timescale is zero",
        "mdhd declares a timescale of 0 for this track, so sample durations and timestamps cannot be converted to seconds. FFmpeg falls back to the movie timescale, which is only right by accident.",
        "Check the tool that wrote the file.")
    { Source = new("ISO/IEC 14496-12", "Media Header Box (timescale)") };

    public static readonly RuleInfo StsdEmpty = new("movie.stsd-empty", Severity.Error, FindingBasis.Spec,
        "No sample description",
        "The sample description box (stsd) holds no entries, so the codec and its parameters are unknown and the samples cannot be decoded.",
        "A muxer that never learned the codec parameters (for example an encoder that died before the first keyframe) produces this.")
    { Source = new("ISO/IEC 14496-12", "Sample Description Box (stsd)") };

    public static readonly RuleInfo StsdCountMismatch = new("movie.stsd-count-mismatch", Severity.Warning, FindingBasis.Spec,
        "stsd entry count does not match its content",
        "The entry count in stsd differs from the number of sample entries that are really inside the box. Samples refer to entries by number, so a wrong count can make some entries unreachable.",
        "Compare the count with the entries listed in the box tree.")
    { Source = new("ISO/IEC 14496-12", "Sample Description Box (entry_count)") };

    public static readonly RuleInfo EntryTooShort = new("movie.entry-too-short", Severity.Error, FindingBasis.Spec,
        "Sample entry too short",
        "A sample entry is smaller than the fixed fields every entry of its kind starts with, so its dimensions or audio parameters cannot be read.",
        "The box is cut or its size is wrong; check the layout findings.")
    { Source = new("ISO/IEC 14496-12", "Sample entry (VisualSampleEntry / AudioSampleEntry)") };

    public static readonly RuleInfo HandlerEntryMismatch = new("movie.handler-entry-mismatch", Severity.Warning, FindingBasis.Spec,
        "Sample entry does not fit the track type",
        "The track handler says one kind of media (for example video) but the sample entries are of another kind (for example audio). The entry layout depends on the handler, so players may misread it.",
        "Check which one is right: the handler (hdlr) or the sample entry codec code.")
    { Source = new("ISO/IEC 14496-12", "Handler Reference Box / Sample entries") };

    public static readonly RuleInfo TrackDisabled = new("movie.track-disabled", Severity.Info, FindingBasis.Heuristic,
        "Track is switched off",
        "The track header does not have the 'enabled' flag, so players that honour it will not present this track. A disabled video track makes a file look audio-only in those players.",
        "If this is unexpected, compare with the other tracks; a disabled track is normal for alternative-language or commentary tracks.");

    public static readonly RuleInfo TrackNoSamples = new("movie.track-no-samples", Severity.Warning, FindingBasis.Interop,
        "Track without samples",
        "The sample size table of the track lists no samples, so there is nothing to present. Players drop an empty video or audio track, or refuse the whole file. A recorder that wrote the movie box before any frame was finished, or a trimming tool that cut everything away, leaves this behind.",
        "If mdat is large, the media data is probably still in the file but nothing points to it; see the unreferenced-media-data finding.")
    { MinSeverity = Severity.Info };

    public static IReadOnlyList<RuleInfo> All { get; } =
    [
        NoMovieHeader, ZeroMovieTimescale, NoTracks, DuplicateTrackId, ZeroTrackId, NextTrackIdLow, MissingBox,
        ZeroMediaTimescale, StsdEmpty, StsdCountMismatch, EntryTooShort, HandlerEntryMismatch, TrackDisabled, TrackNoSamples
    ];
}
