using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

/// <summary>
/// Explanations of the boxes and fields the movie parsers record: <c>box.&lt;type&gt;</c> for a box and the dotted field path
/// for a field (<c>mvhd.timescale</c>). A few entries are shared by every box that has such a field (<c>version</c>, <c>flags</c>,
/// the time stamps and the reserved bytes). Text states what the standard says and, where it matters to an operator, what
/// real writers do; opinions about a particular file belong to the rules, not here.
/// </summary>
internal static class MovieHelp
{
    private const string Iso = "ISO/IEC 14496-12";

    public static IReadOnlyList<HelpEntry> All { get; } = Build();

    private static List<HelpEntry> Build()
    {
        List<HelpEntry> list = [];
        void Box(string type, string summary, string? detail = null) => list.Add(new HelpEntry("box." + type, summary, detail, Iso));
        void Field(string id, string summary, string? detail = null) => list.Add(new HelpEntry(id, summary, detail, Iso));

        Box("ftyp", "File type: the brand of the file and the brands it is compatible with.",
            "A reader looks here first to decide whether it can handle the file. Brands are the writer's statement, not proof of what the file contains. The box is normally the first one in the file.");
        Box("moov", "Movie box: the metadata of the whole presentation. It holds the movie header and one trak per track; the tables inside the traks say where every sample lies in mdat.",
            "Without a usable moov the sample data cannot be played. A moov placed before mdat lets playback start while the file is still downloading ('fast start'); a moov after mdat means a reader must reach the end of the file first. A recording that was cut off usually has no moov at all.");
        Box("mvhd", "Movie header: timescale and duration of the whole movie, preferred rate and volume, and the next unused track ID.");
        Box("trak", "Track box: one stream of the movie (video, audio, subtitles ...). It holds the track header, an optional edit list and the media box with the sample tables.");
        Box("tkhd", "Track header: track ID, enabled flag, duration in movie time units, layer, volume, transformation matrix and display size.");
        Box("edts", "Edit box: container for the edit list of a track.");
        Box("elst", "Edit list: maps the movie timeline onto the track's media. It is how a start offset, a trimmed start or end and deliberate gaps are expressed without touching the samples.",
            "Each entry shows a stretch of the media (media_time, in the track's timescale) for segment_duration (in the movie timescale). A media_time of -1 is an empty edit: nothing is shown for that long. A media_time above 0 skips the beginning of the media, which is how the encoder delay (priming) of AAC is normally hidden.");
        Box("mdia", "Media box: the media of one track, with its header, handler and media information.");
        Box("mdhd", "Media header: timescale, duration and language of the track's media. The timestamps of this track's samples are counted in this timescale.");
        Box("hdlr", "Handler reference: says what kind of media the track holds (vide, soun, text ...) and carries a name that often identifies the software that wrote the track.");
        Box("minf", "Media information: container for the data reference and the sample table of a track.");
        Box("stbl", "Sample table: the tables that turn the bytes of mdat into timed samples.",
            "stsd says what the samples are, stts and ctts when they decode and show, stsz how big each is, stsc which chunk it belongs to, stco or co64 where the chunks lie in the file, and stss which samples can be decoded on their own.");
        Box("stsd", "Sample description: one entry per codec configuration used in the track (for example avc1 with its avcC). Samples refer to an entry by number.");
        Box("stts", "Decoding time to sample: runs of samples with the same duration (sample_count, sample_delta). Adding them up gives each sample's decode timestamp.");
        Box("ctts", "Composition time offsets: how much later than its decode time a sample is shown. Present only when frames are reordered (B-frames).",
            "Version 0 offsets are unsigned; version 1 allows negative offsets, which lets the first frame be shown at time 0. Some writers store negative values in version 0, which readers may take as huge positive offsets.");
        Box("stss", "Sync sample table: the numbers of the samples that can be decoded without earlier samples (key frames). Without it every sample is a sync sample.");
        Box("stsc", "Sample to chunk: how many samples each chunk holds, as runs of chunks (first_chunk, samples_per_chunk, sample_description_index).");
        Box("stsz", "Sample sizes: the size in bytes of every sample, or one common size when all samples are equal.");
        Box("stz2", "Compact sample sizes: like stsz, but with 4, 8 or 16 bits per size.");
        Box("stco", "Chunk offsets (32-bit): where each chunk starts, as an absolute file offset. A file larger than 4 GiB needs co64 instead.");
        Box("co64", "Chunk offsets (64-bit): like stco, with 64-bit offsets.");

        Field("version", "Box version. 0 uses 32-bit times and durations, 1 uses 64-bit fields. Other values are not defined, so the tool cannot read the box.");
        Field("flags", "Box-specific flag bits. Most boxes define none and write 0.");
        Field("creation_time", "When this was created, in seconds since 1904-01-01 00:00 UTC. 0 means not set. Writers differ on whether they store UTC or local time, so treat it as informative only.");
        Field("modification_time", "When this was last modified, in the same format as the creation time. Informative only.");
        foreach (var id in new[] { "reserved", "reserved1", "reserved2", "reserved3", "pre_defined" })
            Field(id, "Reserved by the standard: writers must store zero. A non-zero value rarely matters to a reader, but it can point to a writer that does not follow the standard.");

        Field("ftyp.major_brand", "The brand that best describes the file (isom, mp42, avc1, M4A, qt ...). Readers use it to choose a parser or profile.");
        Field("ftyp.minor_version", "Version of the major brand. Informative; what it means depends on the brand.");
        Field("ftyp.compatible_brands", "Every brand the file claims to be compatible with. A reader that knows any of them may try to play the file.");
        Field("ftyp.stray_bytes", "Bytes after the last whole brand. The box length should be 16 bytes plus a multiple of 4.");

        Field("mvhd.timescale", "Time units per second for the whole movie. The movie duration and the segment durations of edit lists are counted in them.");
        Field("mvhd.duration", "Length of the movie in movie timescale units: normally that of the longest track. All bits set means the writer did not know it.");
        Field("mvhd.rate", "Preferred playback rate as a 16.16 fixed-point number; 1.0 is normal speed.");
        Field("mvhd.volume", "Preferred playback volume as an 8.8 fixed-point number; 1.0 is full volume.");
        Field("mvhd.matrix", "Transformation matrix of the whole movie, nine numbers a b u / c d v / x y w. a, b, c, d (16.16 fixed point) hold rotation and scale, x and y the shift, and u, v, w (2.30 fixed point) are 0, 0, 1 in practice. The identity has a = d = w = 1. A quarter turn has a and d equal to 0 and b and c equal to 1 or -1. Most writers leave this identity and store the rotation in each track's tkhd.");
        Field("mvhd.next_track_id", "A track ID no track uses yet. It must be higher than every track ID in the movie; muxers write the highest ID plus one.");

        Field("tkhd.flags", "Bit 0: track is enabled (played). Bit 1: track is used in the movie. Bit 2: track is used in preview. Bit 3: width and height give an aspect ratio rather than a size.",
            "A track that is not enabled is skipped by most players, which is the usual way a writer ships an alternative audio or subtitle track switched off.");
        Field("tkhd.track_id", "Identifies the track in edit lists, track references and fragments. It must be unique within the file and never 0.");
        Field("tkhd.duration", "Length of the track on the movie timeline in movie timescale units (mvhd.timescale), after edits. It should equal the sum of the edit-list segments, or the media duration converted to the movie timescale when there is no edit list.");
        Field("tkhd.layer", "Front-to-back order of visual tracks: lower numbers are closer to the viewer. Normally 0.");
        Field("tkhd.alternate_group", "Tracks with the same non-zero group are alternatives of each other (for example the same audio in two languages). 0 means no group.");
        Field("tkhd.volume", "Volume of an audio track as an 8.8 fixed-point number: 1.0 for audio, 0 for video.");
        Field("tkhd.matrix", "Transformation matrix applied to this track's picture: rotation, scale and shift (see the movie header matrix). Phones record the orientation of the camera here, so a vertical video usually carries a quarter-turn matrix.");
        Field("tkhd.width", "Width the track is meant to be shown at, as a 16.16 fixed-point number. It differs from the coded width when pixels are not square. Zero for audio tracks.");
        Field("tkhd.height", "Height the track is meant to be shown at, as a 16.16 fixed-point number. Zero for audio tracks.");

        Field("mdhd.timescale", "Time units per second for this track. Every sample duration and timestamp of the track is counted in them; for video it is usually a multiple of the frame rate, for audio the sample rate.");
        Field("mdhd.duration", "Length of the track's media in media timescale units, before edits. It should equal the sum of the stts durations. All bits set means the writer did not know it.");
        Field("mdhd.language", "Language of the track as an ISO 639-2/T code packed into three 5-bit letters ('eng', 'ita'); 'und' means undetermined. QuickTime files may hold an older Macintosh language number instead.");

        Field("hdlr.pre_defined", "0 in ISO files. QuickTime files store 'mhlr' (media handler) or 'dhlr' (data handler) here.");
        Field("hdlr.handler_type", "The kind of media of the track: vide (video), soun (audio), text, sbtl or subt (subtitles), tmcd (timecode), meta (timed metadata) ... The sample description in stsd should agree with it.");
        Field("hdlr.name", "A human-readable name, such as VideoHandler, SoundHandler or Core Media Video. Every muxer uses its own, so it is a clue to the software that wrote the track.");
        Field("hdlr.name_length", "QuickTime stores the handler name as a counted string; this is its length.");
        Field("hdlr.padding", "Unused bytes after the counted name.");
        Field("hdlr.trailing", "Bytes after the terminator of the name.");

        Field("elst.entry_count", "Number of entries (edits) in the list.");
        Field("elst.entry.segment_duration", "How long this edit lasts on the movie timeline, in movie timescale (mvhd.timescale) units.");
        Field("elst.entry.media_time", "Where in the track's media this edit starts, in the track's own timescale (mdhd.timescale). -1 marks an empty edit (nothing is shown during it); a positive value skips that much of the start of the media.");
        Field("elst.entry.media_rate_integer", "Playback speed of the edit, integer part: 1 is normal speed; 0 makes the edit a dwell that holds one frame for its whole duration.");
        Field("elst.entry.media_rate_fraction", "Fractional part of the playback speed. Always 0 in practice.");
        return list;
    }
}
