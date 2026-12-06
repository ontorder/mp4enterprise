using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Details;

/// <summary>
/// Explanations for the rows the details pages produce themselves (file, track, group, sample, chunk, finding and placement
/// rows), for the entries of the sample tables and for the layout of sample entries. The rows of the box parsers are
/// explained in <c>MovieHelp</c>; the codec and box describers bring their own. These entries state what a field is; the
/// meaning of the value in front of the operator is the row's own text.
/// </summary>
internal static class DetailsHelp
{
    private const string Iso = "ISO/IEC 14496-12";
    private const string QuickTime = "QuickTime File Format Specification";

    public static IReadOnlyList<HelpEntry> All { get; } = Build();

    private sealed class Writer(List<HelpEntry> list, string? source)
    {
        public void Add(string id, string summary) => list.Add(new HelpEntry(id, summary, null, source));
    }

    private static List<HelpEntry> Build()
    {
        List<HelpEntry> list = [];
        Writer tool = new(list, null), iso = new(list, Iso), apple = new(list, QuickTime);
        FileEntries(tool);
        ProducerEntries(tool);
        TrackEntries(tool);
        GroupEntries(tool);
        SampleEntries(tool);
        FindingEntries(tool);
        PlacementEntries(tool, iso);
        TableEntries(iso);
        SampleEntryLayouts(iso, apple);
        return list;
    }

    private static void FileEntries(Writer tool)
    {
        tool.Add("file.path", "Where the file was when it was opened. The analysis keeps the file open and checks, before it re-reads any bytes for a page, that it has not been replaced or changed.");
        tool.Add("file.size", "Size of the file in bytes when it was opened. Every offset shown counts from the first byte of the file.");
        tool.Add("file.last_write", "The last-write time of the file as the file system reported it. It is compared again before bytes are re-read, so that a page never describes bytes that are no longer the analysed ones.");
        tool.Add("file.state", "Completed: every requested check ran. Partial: something could not be checked, and the Not checked list says what and why. Cancelled: the operator stopped the analysis. Failed: a stage could not run at all.");
        tool.Add("file.elapsed", "How long the analysis took, from opening the file to the last check.");
        tool.Add("file.bytes_read", "Bytes read from the file by the analysis. Far fewer than the file size is normal: sample data is only read by the bitstream check, which in Light mode reads the start of each sample and in Full mode every byte.");
        tool.Add("file.brand", "The major brand of the ftyp box and the brands the file says it is compatible with. Brands are what the writer declares: they hint at the producer (mp42 and isom for most muxers, qt for QuickTime, M4A for iTunes audio) but prove nothing about the content.");
        tool.Add("file.boxes", "Number of boxes found at every depth of the file, damaged ones included.");
        tool.Add("file.tracks", "Number of trak boxes. This tool numbers tracks by their position (1, 2, ...); the track ID in a header can be duplicated or wrong in a damaged file.");
        tool.Add("file.duration", "Duration of the movie from the movie header: normally the length of the longest track, counted in the movie timescale.");
        tool.Add("file.fragmented", "A fragmented file stores its samples in moof and mdat pairs (fragmented MP4, CMAF, DASH and HLS segments) instead of in the sample tables of moov. Their samples are resolved from the track runs (trun) of every fragment in this file, after any samples of moov; a media segment without its initialization segment cannot be resolved.");
        tool.Add("file.findings", "How many times the checks found something: errors, warnings and information. Every occurrence counts, even when the findings list keeps only the first few of a rule.");
        tool.Add("file.decisive", "Occurrences that can fail an unattended job: errors reported by rules that rest on the specification or on known player behaviour. Hints from heuristics never count here.");
        tool.Add("tracks.track", "One track of the movie. Select it in the outline for its details.");
        tool.Add("external.tool", "An external executable used for this analysis, identified before use by the SHA-256 of its bytes and by its own version banner. The report also records its build configuration. The same file analysed with another build can give other messages.");
        tool.Add("external.stream", "A stream as FFprobe lists it, and the track it was matched to. Matching uses the track ID only, and only when exactly one stream and one track carry it. With packets requested, each packet is compared with the sample of the same number by file offset and size; timestamps are not compared.");
        tool.Add("external.decode", "One FFmpeg decode run of a track: the whole stream, or one sample window. The counts are lines of the decoder's log. A run without errors shows that this build accepted the data; it does not show that the data is undamaged, because decoders conceal some damage and accept other damage silently.");
        tool.Add("coverage.complete", "This check ran over everything it was meant to look at.");
        tool.Add("coverage.partial", "This check ran but could not look at everything (a limit was reached, or part of the file was unreadable). The absence of findings does not clear what it did not see.");
        tool.Add("coverage.skipped", "This check did not run: it was turned off, does not apply to this file, or is not supported yet. Nothing is known about what it would have found.");
        tool.Add("coverage.failed", "This check stopped because of a fault. Treat its result as missing.");
    }

    private static void ProducerEntries(Writer tool)
    {
        tool.Add("producer.stated", "What the file says about its origin: brands, handler names, encoder strings in the bitstream. Writers can put anything there, and many copy the strings of others, so a statement is a clue and not proof.");
        tool.Add("producer.observed", "A habit measured in the file: the order of boxes, how timestamps are rounded, the encoder settings. Habits are how a producer is recognised when the file does not say; they narrow the field but are not proof.");
    }

    private static void TrackEntries(Writer tool)
    {
        tool.Add("track.ordinal", "The position of the trak box among the tracks of the movie. The tool identifies tracks by position because the track ID can be duplicated or wrong in a damaged file.");
        tool.Add("track.id", "The track_ID of the track header: the number that edit lists, track references and fragments use to name the track. It should be unique and not 0.");
        tool.Add("track.enabled", "The enabled flag (bit 0) of the track header. A disabled track is normally not played.");
        tool.Add("track.display_size", "Width and height of the track header: the size the picture should be shown at. It differs from the coded size of the sample entry when pixels are not square.");
        tool.Add("track.handler", "What kind of media the track holds, from the handler type of hdlr: vide is video, soun audio, text, sbtl and subt subtitles, tmcd timecode.");
        tool.Add("track.handler_name", "A name the muxer wrote in the hdlr box. Each software uses its own (VideoHandler, SoundHandler, Core Media Video ...), so it often shows which software wrote the track.");
        tool.Add("track.language", "The language of the media header: an ISO 639-2/T code packed into 15 bits. und means undetermined.");
        tool.Add("track.timescale", "Ticks per second of the track's own clock. Sample durations, decode times and composition times are counted in them.");
        tool.Add("track.media_duration", "Length of the media from the media header, before edit lists. It should equal the sum of the sample durations.");
        tool.Add("track.edits", "The edit list maps the movie timeline onto the media: a leading empty edit delays the start, a first edit that starts inside the media skips its beginning (the priming of AAC), and several edits can cut or repeat parts of the track.");
        tool.Add("track.samples", "Number of samples the tables describe: frames for video, audio frames for AAC.");
        tool.Add("track.chunks", "Number of chunks. A chunk is a run of samples stored next to each other in the file; alternating chunks of different tracks is how a file is interleaved.");
        tool.Add("track.bytes", "The sum of all sample sizes: the media data of the track without container overhead.");
        tool.Add("track.duration", "The sum of the sample durations (the stts table): how long the samples last, before edit lists.");
        tool.Add("track.rate", "Samples per second, from the sample durations. Constant for a fixed frame rate; variable when the durations differ, as in variable-frame-rate recordings or when timestamps were rounded unevenly.");
        tool.Add("track.bitrate", "Average bitrate: the sample data divided by the duration. Container overhead is not counted.");
        tool.Add("track.peak_bitrate", "Bitrate of the busiest whole second of decode time. A peak far above the average matters for streaming buffers and for the limits of hardware decoders.");
        tool.Add("track.sample_size", "The smallest and the largest sample of the track.");
        tool.Add("track.sync", "Sync samples can be decoded without any earlier sample (for video, the key frames). The sync sample table (stss) lists them; without it every sample is one.");
        tool.Add("track.gop", "Groups of pictures: the runs from one sync sample to the next. A fixed length is typical of a fixed keyframe interval; irregular lengths of scene-cut detection or of a stream copied from another source.");
        tool.Add("track.reorder", "Whether some samples are shown earlier than ones decoded before them, which the composition offsets (ctts) say. B-frames need it.");
        tool.Add("track.entry", "A sample entry of the track: its four-letter codec code, the picture size or the channel count and sample rate, and the data reference. Every sample names the entry it uses.");
        tool.Add("analysis.fact", "A fact the codec analyzer read from the bitstream or its configuration: profile, level, resolution, frame rate, colour and so on. Wherever the container states the same thing, a rule compares the two.");
    }

    private static void GroupEntries(Writer tool)
    {
        tool.Add("group.samples", "How many samples the run holds and which ones, counted from 1 in decode order.");
        tool.Add("group.start", "Decode time of the first sample of the run.");
        tool.Add("group.span", "Time from the first sample of the run to the end of its last one.");
        tool.Add("group.bitrate", "The sample data of the run divided by its span.");
        tool.Add("group.bytes", "The sum of the sizes of the samples of the run.");
        tool.Add("group.sync", "How many samples of the run can be decoded without earlier samples.");
        tool.Add("group.offset", "File offset of the first sample of the run. The later samples are not necessarily near it, because tracks are interleaved.");
        tool.Add("group.pattern", "The picture type of each sample in decode order: I intra, P predicted from earlier pictures, B predicted from earlier and later ones. The codec analyzer reads it from the slice headers, not from the container.");
    }

    private static void SampleEntries(Writer tool)
    {
        tool.Add("sample.number", "Samples are numbered from 1 in decode order, as the sample tables count them.");
        tool.Add("sample.dts", "Decode time: when the decoder has to receive the sample. It is the sum of the stts durations of the earlier samples; edit lists are not applied.");
        tool.Add("sample.cts", "Composition time: when the sample is shown. It is the decode time plus the composition offset (ctts).");
        tool.Add("sample.composition_offset", "The ctts value of the sample: how much later than it is decoded it is shown. Needed whenever B-frames make the decode order differ from the display order.");
        tool.Add("sample.duration", "The stts delta of the sample: how long it lasts.");
        tool.Add("sample.size", "Size in bytes, from the sample size table (stsz or stz2).");
        tool.Add("sample.offset", "Position of the first byte of the sample in the file: the offset of its chunk plus the sizes of the earlier samples of the chunk.");
        tool.Add("sample.chunk", "The chunk that holds the sample, from the sample-to-chunk table (stsc).");
        tool.Add("sample.description", "Which entry of the sample description box (stsd) describes how this sample is encoded.");
        tool.Add("sample.sync", "Whether decoding can start at this sample, from the sync sample table (stss) or, in a movie fragment, from the sample flags of trun, tfhd or trex. Not declared means none of them gives flags for the sample.");
        tool.Add("sample.kind", "The type of the picture or frame as read from the bitstream: IDR and I are intra pictures, P and B are predicted. Audio frames are not classified. Not examined means the bitstream stage did not read the sample.");
        tool.Add("track.stts_total", "The raw total of the decoding time table (stts), shown only when the table lists more samples than the track has. The surplus entries are evidence of an inconsistent table; they are not counted as duration of the track.");
        tool.Add("track.ctts_total", "The raw totals of the composition offset table (ctts), shown only when the table lists more samples than the track has. The surplus offsets are evidence of an inconsistent table; they belong to no sample and are not used to judge the track's composition times.");
        tool.Add("chunk.number", "Chunks are numbered from 1 in the order of the chunk offset table.");
        tool.Add("chunk.offset", "Where the chunk starts in the file, from the chunk offset table (stco or co64).");
        tool.Add("chunk.first_sample", "The number of the first sample stored in the chunk.");
        tool.Add("chunk.samples", "How many samples the chunk holds, from the sample-to-chunk table (stsc).");
        tool.Add("chunk.description", "The sample entry that every sample of the chunk uses.");
        tool.Add("chunk.flags", "Whether the samples of a track run have sample flags (sync state, dependencies) from trun, tfhd or trex. Not declared means none of them gives any, so the sync state is unknown.");
        tool.Add("chunk.size", "The sum of the sizes of the samples of the chunk.");
        tool.Add("chunk.end", "The first byte after the chunk, if its samples are stored without gaps between them.");
    }

    private static void FindingEntries(Writer tool)
    {
        tool.Add("finding.message", "What was found, in words.");
        tool.Add("finding.severity", "Error: breaks a requirement or is likely to make a player fail. Warning: unusual; players may cope, but it is worth a look. Info: worth knowing, nothing is wrong by itself.");
        tool.Add("finding.basis", "Why the rule exists. Spec: a requirement of the standard. Interop: players or demuxers are known to reject or mishandle it. Heuristic: a suspicion from experience or statistics, never proof. Limitation: something the tool could not look at.");
        tool.Add("finding.rule", "The rule that raised the finding. Its identifier is stable and is the one that reports and logs use.");
        tool.Add("finding.subject", "What the finding is about: a box, a track, a sample, an offset or the whole file.");
        tool.Add("finding.offset", "The file offset the finding points at.");
        tool.Add("finding.field", "The field the finding concerns, as the path of its row in the details of the box. The row carries the mark of the finding.");
        tool.Add("finding.count", "How many occurrences this entry stands for. A rule keeps its first occurrences one by one and folds the rest into a summary entry; the counts are exact.");
        tool.Add("finding.evidence", "A measurement behind the finding, as the rule recorded it.");
        tool.Add("rule.explanation", "What the rule checks and why a violation matters.");
        tool.Add("rule.check", "What an operator can do to confirm the finding with other tools.");
        tool.Add("rule.source", "Where the requirement comes from.");
        tool.Add("rule.severity", "The severity the rule normally gives. A rule can lower or raise it with the evidence, within this range.");
        tool.Add("rule.parameter", "A threshold or constant the rule uses. Reports quote it, so that a result can be reproduced.");
        tool.Add("rule.revision", "Changes when the wording or the logic of the rule changes, so that a saved report can be tied to the rule as it was.");
    }

    private static void PlacementEntries(Writer tool, Writer iso)
    {
        iso.Add("header.size", "The size field of the box header: the length of the whole box, header and payload, in bytes. 0 means the last box of the file: it extends to the end of the file. 1 means a 64-bit size follows the type.");
        iso.Add("header.type", "The four-character code that says what the box is.");
        iso.Add("header.largesize", "The 64-bit size used when the 32-bit size is 1, which boxes of 4 GiB and more (mdat above all) need.");
        iso.Add("header.usertype", "The 16-byte identifier of a uuid box: vendor-specific data named by a UUID instead of a four-character code.");
        tool.Add("position.offset", "Where the box starts in the file.");
        tool.Add("position.declared_size", "The size the box header declares.");
        tool.Add("position.available_size", "How many bytes of the box the file holds. Less than declared means the file is cut or the size is wrong.");
        tool.Add("position.payload", "Offset and length of the bytes after the header.");
        tool.Add("position.end", "Offset of the first byte after the box.");
        tool.Add("position.parent", "The boxes that contain this one, outermost first.");
        tool.Add("position.children", "How many boxes lie inside this one.");
        tool.Add("position.state", "Whether the box could be read whole. A cut or invalid box says so here.");
        tool.Add("children.box", "A box inside this one: its type, where it starts and how many bytes of it the file holds.");
        tool.Add("gap.offset", "The offset this page is about: bytes that no box covers.");
        tool.Add("gap.box", "The box nearest to the offset.");
        tool.Add("gap.extent", "How many bytes there are from the offset to the next box, or to the end of the file.");
    }

    private static void TableEntries(Writer iso)
    {
        iso.Add("stsd.entry_count", "Number of sample entries that follow: one per codec configuration the track uses.");
        iso.Add("stts.entry_count", "Number of runs in the decoding time table.");
        iso.Add("stts.entry", "A run of samples that last the same time.");
        iso.Add("stts.entry.sample_count", "How many consecutive samples have this duration.");
        iso.Add("stts.entry.sample_delta", "The duration of each of those samples in the media timescale. Zero gives samples the same decode time, which decoders handle badly; a delta that differs from run to run is a variable frame rate.");
        iso.Add("ctts.entry_count", "Number of runs in the composition offset table.");
        iso.Add("ctts.entry", "A run of samples with the same composition offset.");
        iso.Add("ctts.entry.sample_count", "How many consecutive samples have this offset.");
        iso.Add("ctts.entry.sample_offset", "Composition time minus decode time, in the media timescale. Version 0 stores it as an unsigned number, version 1 as a signed one.");
        iso.Add("stsc.entry_count", "Number of runs in the sample-to-chunk table.");
        iso.Add("stsc.entry", "A run of chunks that hold the same number of samples.");
        iso.Add("stsc.entry.first_chunk", "The number of the first chunk of the run, counted from 1. The run lasts until the first chunk of the next run.");
        iso.Add("stsc.entry.samples_per_chunk", "How many samples each chunk of the run holds.");
        iso.Add("stsc.entry.sample_description_index", "Which sample entry the samples of the run use, counted from 1.");
        iso.Add("stsz.sample_size", "When not 0, every sample has this size and the box stores no list. 0 means the size of each sample is listed.");
        iso.Add("stsz.sample_count", "Number of samples in the track.");
        iso.Add("stsz.entry", "The size in bytes of one sample.");
        iso.Add("stz2.field_size", "Bits used for each sample size: 4, 8 or 16.");
        iso.Add("stz2.sample_count", "Number of samples in the track.");
        iso.Add("stz2.entry", "The size in bytes of one sample.");
        iso.Add("stco.entry_count", "Number of chunks.");
        iso.Add("stco.entry", "The offset of one chunk from the start of the file, in 32 bits.");
        iso.Add("co64.entry_count", "Number of chunks.");
        iso.Add("co64.entry", "The offset of one chunk from the start of the file, in 64 bits.");
        iso.Add("stss.entry_count", "Number of sync samples.");
        iso.Add("stss.entry", "The number of one sync sample, counted from 1. A sync sample can be decoded without any earlier one.");
    }

    private static void SampleEntryLayouts(Writer iso, Writer apple)
    {
        iso.Add("sample_entry.data_reference_index", "Which entry of the data reference box (dref) says where the samples are. 1 is the usual value, and the entry is normally self-contained: the samples are in this file.");
        iso.Add("sample_entry.reserved", "Reserved by the standard: six bytes that must be 0.");

        const string visual = "visual_sample_entry.";
        iso.Add(visual + "reserved", "Reserved by the standard: six bytes that must be 0.");
        iso.Add(visual + "data_reference_index", "Which entry of the data reference box (dref) says where the samples are. 1 is the usual value.");
        iso.Add(visual + "pre_defined", "Pre-defined by the standard as 0. QuickTime keeps the version of its video description here.");
        iso.Add(visual + "reserved2", "Reserved by the standard as 0. QuickTime keeps a revision level here.");
        iso.Add(visual + "pre_defined2", "Twelve bytes pre-defined as 0. QuickTime keeps a vendor code and quality values here.");
        iso.Add(visual + "width", "Coded width of the pictures in pixels. The display width is in the track header, and the bitstream may crop the picture further.");
        iso.Add(visual + "height", "Coded height of the pictures in pixels.");
        iso.Add(visual + "horizresolution", "Horizontal resolution as a 16.16 fixed point number in pixels per inch. 72 is the usual value and players ignore it.");
        iso.Add(visual + "vertresolution", "Vertical resolution as a 16.16 fixed point number in pixels per inch.");
        iso.Add(visual + "reserved3", "Reserved by the standard as 0. QuickTime keeps a data size here.");
        iso.Add(visual + "frame_count", "How many frames one sample holds. It is 1 for every codec used here.");
        iso.Add(visual + "compressorname", "A counted string of at most 31 characters naming the compressor, padded to 32 bytes. It is informative: encoders put their own name there, or leave it empty.");
        iso.Add(visual + "depth", "Bits per pixel: 0x18 (24) is colour without alpha and 0x20 (32) colour with alpha. QuickTime counts 32 plus the bit depth for grey scale, so 40 is 8-bit grey.");
        iso.Add(visual + "pre_defined3", "Always -1 (0xFFFF) in ISO files. QuickTime stores a colour table ID here and uses -1 for none.");

        const string audio = "audio_sample_entry.";
        iso.Add(audio + "reserved", "Reserved by the standard: six bytes that must be 0.");
        iso.Add(audio + "data_reference_index", "Which entry of the data reference box (dref) says where the samples are. 1 is the usual value.");
        iso.Add(audio + "version", "The sound description version. 0 is the plain layout of ISO and QuickTime files. QuickTime's version 1 adds four packet fields, and its version 2 has a different, longer layout with a 64-bit floating point sample rate.");
        iso.Add(audio + "revision", "A revision level: reserved as 0 in ISO files and 0 in QuickTime files.");
        iso.Add(audio + "vendor", "A vendor code of QuickTime files; reserved as 0 in ISO files.");
        iso.Add(audio + "channelcount", "Number of audio channels the sample entry declares. For AAC the codec configuration is authoritative and the two should agree.");
        iso.Add(audio + "samplesize", "Bits per uncompressed sample. Compressed formats such as AAC conventionally write 16.");
        iso.Add(audio + "pre_defined", "Pre-defined as 0. QuickTime keeps the compression ID here: 0, or -2 for a version 1 description of variable-rate compression.");
        iso.Add(audio + "reserved2", "Reserved as 0. QuickTime keeps the packet size here.");
        iso.Add(audio + "samplerate", "The sample rate in Hz as a 16.16 fixed point number, so rates above 65535 Hz cannot be stored here. For AAC the codec configuration is authoritative.");
        apple.Add(audio + "samples_per_packet", "Version 1 sound description: how many samples one compressed packet holds.");
        apple.Add(audio + "bytes_per_packet", "Version 1 sound description: bytes in one compressed packet.");
        apple.Add(audio + "bytes_per_frame", "Version 1 sound description: bytes in one frame, that is one sample of all channels.");
        apple.Add(audio + "bytes_per_sample", "Version 1 sound description: bytes in one uncompressed sample of one channel.");
        foreach (var constant in new[] { "always3", "always16", "alwaysminus2", "always0", "always65536", "always7f000000" })
            apple.Add(audio + constant, "A constant of the version 2 sound description. Another value means the description is not a well-formed version 2 one.");
        apple.Add(audio + "sizeofstructonly", "Version 2 sound description: its size in bytes without the child boxes.");
        apple.Add(audio + "audio_sample_rate", "Version 2 sound description: the sample rate in Hz as a 64-bit floating point number.");
        apple.Add(audio + "constbitsperchannel", "Version 2 sound description: bits per channel of an uncompressed format; 0 when the format has no fixed bit depth.");
        apple.Add(audio + "formatspecificflags", "Version 2 sound description: flags of the format, as in the Core Audio format flags of linear PCM.");
        apple.Add(audio + "constbytesperaudiopacket", "Version 2 sound description: bytes in a packet; 0 when packets vary in size.");
        apple.Add(audio + "constlpcmframesperaudiopacket", "Version 2 sound description: frames in a packet; 0 when packets vary in length.");
    }
}
