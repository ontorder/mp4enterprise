using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;

/// <summary>
/// Plain-language help for the boxes described in this folder. Every box has a <c>box.&lt;fourcc&gt;</c> entry (repeated under the path of its root group row,
/// which is the key the field table asks for) and every field row has an entry under its dotted row path. The help for <c>esds</c> lives in <c>AacHelp</c>.
/// </summary>
internal static class BoxHelp
{
    private const string RaColours = "MP4RA colour type registry (mp4ra.org)";
    private const string RaReferences = "MP4RA track reference registry (mp4ra.org)";
    private const string RaGroups = "MP4RA sample group registry (mp4ra.org)";
    private const string RaSchemes = "MP4RA protection scheme registry (mp4ra.org)";
    private const string RaKeys = "MP4RA key namespace registry (mp4ra.org)";
    private const string RaDataReferences = "MP4RA data reference registry (mp4ra.org)";

    public static IReadOnlyList<HelpEntry> All { get; } = Build();

    private static List<HelpEntry> Build()
    {
        var h = new HelpList();
        Pictures(h);
        MediaHeaders(h);
        DataReferences(h);
        PaddingAndMediaData(h);
        Fragments(h);
        TrackReferences(h);
        SampleTables(h);
        Protection(h);
        Metadata(h);
        VersionsAndFlags(h);
        return h.Entries;
    }

    private static void Pictures(HelpList h)
    {
        h.Box("colr", "Colour information: how to interpret the pixel values (primaries, transfer function, matrix, range).",
            "Players use it to turn the coded numbers into the intended colours. When it is missing or wrong they guess from the picture size, and colours can look washed out, over-saturated or shifted. HDR files should always state it.");
        h.Add("colr.colour_type", "Kind of colour description: nclx or nclc (code points) or an embedded ICC profile (prof, rICC).",
            "'nclx' is the ISO form with a full-range flag, 'nclc' is the older QuickTime form without it, 'prof' and 'rICC' embed an ICC profile. A type this tool does not know is shown but not interpreted.", RaColours);
        h.Add("colr.colour_primaries", "Colour primaries: which red, green, blue and white the picture was made for (ITU-T H.273 code).",
            "1 is BT.709 (HD), 5 and 6 are the BT.601 sets (SD), 9 is BT.2020 (UHD and HDR), 2 means unspecified. A wrong value changes how saturated colours look.");
        h.Add("colr.transfer_characteristics", "Transfer characteristics: the curve between stored values and light (ITU-T H.273 code).",
            "1 is BT.709, 13 is sRGB, 16 is PQ (HDR10, Dolby Vision), 18 is HLG. A wrong value makes brightness and contrast look wrong; HDR content then looks flat or too dark.");
        h.Add("colr.matrix_coefficients", "Matrix coefficients: how luma and chroma are derived from red, green and blue (ITU-T H.273 code).",
            "1 is BT.709, 5 and 6 are BT.601, 9 is BT.2020 non-constant luminance, 0 is identity (RGB). A wrong matrix gives slightly wrong hues, most visible in saturated reds and greens.");
        h.Add("colr.full_range_flag", "Range of the sample values: 1 is full range (0-255 for 8 bit), 0 is limited range (16-235).",
            "Most video is limited range. Marking limited-range video as full (or the reverse) crushes blacks and clips whites, or washes the picture out.");
        h.Add("colr.reserved", "Seven reserved bits that the standard requires to be 0.",
            "Players ignore them. A non-zero value is reported because it suggests a writer bug.");
        h.Add("colr.icc", "Header of the embedded ICC colour profile.",
            "The first 128 bytes of an ICC profile state its size, version, class and colour spaces. The rest of the profile is not interpreted by this tool.");
        h.Add("colr.icc.profile_size", "Size the ICC profile declares for itself, in bytes.",
            "It should match the number of profile bytes in the box. A mismatch usually means the box was cut or rewritten wrongly.");
        h.Add("colr.icc.preferred_cmm", "Preferred colour management module: a four-letter code naming the engine the profile maker suggests.",
            "Informational; 0 means no preference. It never changes how the picture is decoded.");
        h.Add("colr.icc.profile_version", "ICC profile version, for example 2.1.0 or 4.3.0.", "Older players may only understand version 2 profiles.");
        h.Add("colr.icc.device_class", "Profile class: for example display (mntr), input device (scnr) or colour space conversion (spac).");
        h.Add("colr.icc.colour_space", "Data colour space of the profile; RGB for most video.");
        h.Add("colr.icc.pcs", "Profile connection space: the device-independent space the profile converts to, XYZ or Lab.");
        h.Add("colr.icc.signature", "ICC signature: the four letters 'acsp' that every ICC profile carries.", "Any other value means the bytes are not an ICC profile.");
        h.Add("colr.icc_profile", "The ICC profile bytes after the header; they are not interpreted here.");

        h.Box("pasp", "Pixel aspect ratio: the shape of one pixel (horizontal spacing : vertical spacing).",
            "Players stretch non-square pixels so the picture is shown in its intended shape, for example the 16:11 or 4:3 pixels of PAL and NTSC DV. 1:1 means square pixels. A wrong value makes the picture look squeezed or stretched.");
        h.Add("pasp.hSpacing", "Relative width of a pixel.", "Only the ratio of hSpacing to vSpacing matters (4:3 is the same as 8:6). Zero in either field is invalid.");
        h.Add("pasp.vSpacing", "Relative height of a pixel.", "Only the ratio of hSpacing to vSpacing matters. Zero in either field is invalid.");
        h.Add("pasp.ratio", "hSpacing divided by vSpacing, worked out by this tool.", "Above 1 the pixels are wider than they are tall; the display width is the stored width times this ratio.");

        h.Box("clap", "Clean aperture: the part of the picture meant to be shown, as a centred rectangle.",
            "Lets a file mark a region to show and treat the rest as edge area. Players that honour it crop and rescale; many ignore it and show the whole coded picture.");
        h.Add("clap.cleanApertureWidthN", "Width of the clean aperture, numerator: width = numerator / denominator pixels.");
        h.Add("clap.cleanApertureWidthD", "Width of the clean aperture, denominator; it must not be 0.");
        h.Add("clap.cleanApertureHeightN", "Height of the clean aperture, numerator: height = numerator / denominator pixels.");
        h.Add("clap.cleanApertureHeightD", "Height of the clean aperture, denominator; it must not be 0.");
        h.Add("clap.horizOffN", "Horizontal offset of the aperture centre from the picture centre, numerator (pixels = numerator / denominator).");
        h.Add("clap.horizOffD", "Horizontal offset, denominator; it must not be 0.");
        h.Add("clap.vertOffN", "Vertical offset of the aperture centre from the picture centre, numerator (pixels = numerator / denominator).");
        h.Add("clap.vertOffD", "Vertical offset, denominator; it must not be 0.");
        h.Add("clap.aperture", "The clean aperture worked out as a size in pixels and the offset of its centre.",
            "An aperture larger than the coded picture, or one that does not fit inside it, is reported as a finding.");

        h.Box("btrt", "Bit rate: the size of the decoding buffer and the maximum and average bit rate of the stream.",
            "Packagers and players use it to choose buffer sizes and to show the bit rate. It is informative; 0 means the writer did not state a value.");
        h.Add("btrt.bufferSizeDB", "Size in bytes of the decoder buffer the stream needs; 0 means not stated.");
        h.Add("btrt.maxBitrate", "Largest bit rate over any one-second window, in bits per second; 0 means not stated.");
        h.Add("btrt.avgBitrate", "Average bit rate over the whole stream, in bits per second; 0 means not stated.");

        h.Box("mdcv", "Mastering display colour volume: primaries, white point and luminance range of the grading display (SMPTE ST 2086).",
            "HDR10 metadata. Players use it to map the picture to a different display; without it an HDR picture still plays but may be mapped less well.");
        h.Add("mdcv.primary", "One of the three display primaries; the box stores them in the order green, blue, red.",
            "Chromaticity coordinates in units of 0.00002, so 0.265 is stored as 13250. The order green, blue, red is the one FFmpeg reads from the box.");
        h.Add("mdcv.primary.x", "Chromaticity x of the primary, in units of 0.00002.");
        h.Add("mdcv.primary.y", "Chromaticity y of the primary, in units of 0.00002.");
        h.Add("mdcv.white_point", "White point of the mastering display.", "D65 is (0.3127, 0.3290), stored as 15635 and 16450.");
        h.Add("mdcv.white_point.x", "Chromaticity x of the white point, in units of 0.00002.");
        h.Add("mdcv.white_point.y", "Chromaticity y of the white point, in units of 0.00002.");
        h.Add("mdcv.max_display_mastering_luminance", "Peak brightness of the mastering display, in units of 0.0001 cd/m\u00B2.",
            "10000000 means 1000 cd/m\u00B2 (nits). Common HDR10 grades use 1000 or 4000 nits.");
        h.Add("mdcv.min_display_mastering_luminance", "Black level of the mastering display, in units of 0.0001 cd/m\u00B2.",
            "1 means 0.0001 cd/m\u00B2, the usual HDR10 value.");

        h.Box("clli", "Content light level: the brightest pixel (MaxCLL) and the brightest frame average (MaxFALL) of the video.",
            "HDR10 metadata in cd/m\u00B2. Players use it to decide how strongly to tone-map. 0 means unknown.");
        h.Add("clli.max_content_light_level", "MaxCLL: the brightest single pixel anywhere in the video, in cd/m\u00B2.", "0 means not known.");
        h.Add("clli.max_pic_average_light_level", "MaxFALL: the highest frame-average brightness in the video, in cd/m\u00B2.", "It is normally not higher than MaxCLL.");

        foreach (var (type, summary) in new[]
                 {
                     ("dvcC", "Dolby Vision configuration: the profile, level and layers of a Dolby Vision stream (profiles up to 7)."),
                     ("dvvC", "Dolby Vision configuration: the profile, level and layers of a Dolby Vision stream (profiles 8 to 10)."),
                     ("dvwC", "Dolby Vision configuration: the profile, level and layers of a Dolby Vision stream (profiles above 10).")
                 })
        {
            h.Box(type, summary,
                "Players that support Dolby Vision use it to choose the decoding path; others play the base layer when there is one (for profile 8 with compatibility id 1 that is HDR10).");
            h.Add(type + ".dv_version_major", "Major version of the Dolby Vision configuration record.", "Currently 1.");
            h.Add(type + ".dv_version_minor", "Minor version of the Dolby Vision configuration record.");
            h.Add(type + ".dv_profile", "Dolby Vision profile: which combination of codec and layers the stream uses (5, 7, 8, 9, 10 ...).",
                "Profile 5 has no HDR fallback, profile 8 has a backward compatible base layer. A player that does not support the profile cannot show the Dolby Vision picture.");
            h.Add(type + ".dv_level", "Dolby Vision level: the resolution and frame rate class of the stream.", "A device whose decoder supports a lower level may refuse the stream.");
            h.Add(type + ".rpu_present_flag", "1 when the pictures carry RPU (reshaping and mapping) metadata.");
            h.Add(type + ".el_present_flag", "1 when an enhancement layer is present (dual-layer profiles).");
            h.Add(type + ".bl_present_flag", "1 when a base layer is present.");
            h.Add(type + ".dv_bl_signal_compatibility_id", "Which signal the base layer is compatible with: 0 none, 1 HDR10, 2 SDR, 4 HLG.",
                "It tells a player without Dolby Vision support which standard picture it can fall back to.");
            h.Add(type + ".dv_md_compression", "How the RPU metadata is compressed: 0 none, 1 limited, 3 extended.");
        }
    }

    private static void MediaHeaders(HelpList h)
    {
        h.Box("smhd", "Sound media header: marks a track as audio and holds its stereo balance.",
            "Every audio track has one in its minf box. The balance is almost always 0 (centred).");
        h.Add("smhd.balance", "Stereo balance as an 8.8 fixed-point number: 0 is centred, negative is left, positive is right.");

        h.Box("vmhd", "Video media header: marks a track as video and holds its graphics mode.",
            "Every video track has one in its minf box. The graphics mode and operation colour are almost always 0 (copy).");
        h.Add("vmhd.graphicsmode", "How the picture is combined with what is behind it; 0 copies the picture as it is.",
            "Other modes come from QuickTime and are rarely used; players normally ignore the field.");
        h.Add("vmhd.opcolor", "Colour used by some graphics modes (red, green and blue, 16 bits each).");
        h.Add("vmhd.opcolor.red", "Red component of the operation colour.");
        h.Add("vmhd.opcolor.green", "Green component of the operation colour.");
        h.Add("vmhd.opcolor.blue", "Blue component of the operation colour.");

        h.Box("nmhd", "Null media header: the media header of tracks that are neither audio, video nor hint (for example subtitles).",
            "It carries no information beyond its version and flags.");

        h.Box("hmhd", "Hint media header: statistics of a hint track (packet sizes and bit rates).",
            "Hint tracks tell a streaming server how to packetise media. Only files prepared for RTP streaming have them; players ignore them.");
        h.Add("hmhd.maxPDUsize", "Size of the largest packet of the hint track, in bytes.");
        h.Add("hmhd.avgPDUsize", "Average packet size of the hint track, in bytes.");
        h.Add("hmhd.maxbitrate", "Maximum bit rate over any one-second window, in bits per second.");
        h.Add("hmhd.avgbitrate", "Average bit rate, in bits per second.");
    }

    private static void DataReferences(HelpList h)
    {
        h.Box("dref", "Data reference: says where each track's media data is stored (almost always inside this same file).",
            "Every entry is a 'url ' or 'urn ' box; an entry with the self-contained flag set means the media is in this file. External references are not followed by this tool and most players refuse them.");
        h.Add("dref.entry_count", "Number of data entries that follow.", "Sample entries choose one by its 1-based index (data_reference_index).");
        h.Add("dref.entry", "One data entry (a 'url ' or 'urn ' box).");
        h.Add("dref.entry.type", "Type of the entry: 'url ' (a location) or 'urn ' (a name and optionally a location).", source: RaDataReferences);
        h.Add("dref.entry.size", "Size of the entry box in bytes, including its header.");
        h.Add("dref.entry.self_contained", "Whether the media data is in this same file (flag bit 0 of the entry).",
            "Anything but a self-contained entry needs another file or URL, which this tool does not follow.");

        h.Box("url ", "Data entry URL: a location that holds media data; empty and self-contained when the data is in this file.",
            "A self-contained entry (flags = 1) has no location. A location means the media lives elsewhere, and the track cannot be played from this file alone.");
        h.Add("url.location", "The location (URL or file path) of the external media data, as zero-terminated text.");
        h.Box("urn ", "Data entry URN: a name for media data, optionally with a location where it can be found.",
            "Rarely used. A location, when present, is where a reader can look for the named data.");
        h.Add("urn.name", "The name of the media data, as zero-terminated text.");
        h.Add("urn.location", "Optional location where the named data can be found, as zero-terminated text.");
    }

    private static void PaddingAndMediaData(HelpList h)
    {
        h.Box("free", "Free space: padding that readers skip, often reserved so metadata can be edited in place.",
            "Its content has no meaning and is normally zeros. A very large free box wastes space and is usually left over from editing; it does not affect playback.");
        h.Add("free.padding_length", "Number of padding bytes in this box.");
        h.Add("free.content", "The padding bytes; readers ignore them.", "They are normally all zero. Anything else is shown as bytes because it may be leftover data.");
        h.Box("skip", "Free space (skip): the same as 'free', padding that readers skip.",
            "Its content has no meaning and is normally zeros. QuickTime and some cameras write skip instead of free.");
        h.Add("skip.padding_length", "Number of padding bytes in this box.");
        h.Add("skip.content", "The padding bytes; readers ignore them.", "They are normally all zero. Anything else is shown as bytes because it may be leftover data.");
        h.Box("wide", "Wide placeholder (QuickTime): 8 reserved bytes so that the box after it can grow to a 64-bit size.",
            "QuickTime writes it before mdat so a file can switch to a 64-bit size without moving data. It carries no information and readers skip it.");
        h.Add("wide.padding_length", "Number of bytes in the wide box after its header; normally 0.");

        h.Box("mdat", "Media data: the audio and video samples themselves; the sample tables point into it.",
            "This is where most of the bytes of the file are. Its header is shown here, its content is read by the track analyses.");
        h.Add("mdat.size", "Size of the box in bytes, header included. 1 means a 64-bit size follows; 0 means the box runs to the end of the file.");
        h.Add("mdat.type", "The box type, mdat.");
        h.Add("mdat.largesize", "64-bit size of the box, used when the 32-bit size field is 1 (boxes of 4 GiB or more).");
        h.Add("mdat.payload_length", "Number of media bytes in the box, not counting its header.");
    }

    private static void Fragments(HelpList h)
    {
        h.Box("mvex", "Movie extends: announces that the movie continues in fragments after the main moov box.",
            "Its presence means the file is fragmented: most samples are in moof and mdat pairs. It holds the trex defaults of every track and optionally the total duration (mehd).");
        h.Add("mvex.child", "A box inside mvex (an mehd and one trex per track).");

        h.Box("mehd", "Movie extends header: the total duration of the movie including all its fragments.",
            "Optional. Without it a player cannot know the full length of a fragmented file before reading every fragment; live and some DASH files leave it out.");
        h.Add("mehd.fragment_duration", "Total duration of the movie with all fragments, in movie time-scale units.",
            "A value that differs from the sum of the fragment durations means the stored duration is stale.");
        h.Add("mehd.duration", "The fragment duration shown in seconds, using the time scale of the movie.");

        h.Box("trex", "Track extends: default sample values (duration, size, flags) for the fragments of one track.",
            "Every track of a fragmented movie needs one. Fragments that leave out their own values fall back to these defaults.");
        h.Add("trex.track_ID", "Number of the track these defaults apply to.");
        h.Add("trex.default_sample_description_index", "Sample description (stsd entry, 1-based) that fragments use unless they say otherwise.");
        h.Add("trex.default_sample_duration", "Default duration of a sample, in the track's time scale; 0 means not set.");
        h.Add("trex.default_sample_size", "Default size of a sample in bytes; 0 means not set.");
        h.Add("trex.default_sample_flags", "Default sample flags: whether samples are sync samples and whether they depend on other samples.",
            "Shown as a 32-bit value. 0x02000000 is a sync sample that depends on no other sample, 0x01010000 a non-sync sample that depends on others.");

        h.Box("tfhd", "Track fragment header: which track a fragment belongs to, and defaults for its samples.",
            "It can override the trex defaults for one fragment, say what the sample data offsets are measured from and mark a fragment without samples. The runs (trun) of the fragment use these values.");
        h.Add("tfhd.track_ID", "Number of the track this fragment adds samples to.");
        h.Add("tfhd.base_data_offset", "File offset that the sample data offsets of this fragment are measured from.",
            "Present only when its flag is set; otherwise offsets are measured from the start of the moof (default-base-is-moof) or from the end of the previous fragment.");
        h.Add("tfhd.sample_description_index", "Sample description (stsd entry, 1-based) used by the samples of this fragment.");
        h.Add("tfhd.default_sample_duration", "Default duration of a sample in this fragment, in the track's time scale.");
        h.Add("tfhd.default_sample_size", "Default size of a sample in this fragment, in bytes.");
        h.Add("tfhd.default_sample_flags", "Default flags of the samples in this fragment (sync, dependencies).");

        h.Box("tfdt", "Track fragment decode time: the decode time of the first sample of the fragment.",
            "Lets a player place a fragment on the timeline without adding up all earlier fragments, which makes seeking and splicing work. Without it the position is the sum of the earlier sample durations.");
        h.Add("tfdt.baseMediaDecodeTime", "Decode time of the first sample of this fragment, in the track's time scale.");

        h.Box("trun", "Track run: a list of samples (sizes, durations, flags, composition offsets) of one fragment.",
            "A moof holds one or more runs. Fields not listed in the flags fall back to the tfhd or trex defaults. The sizes must fit in the media data of the fragment.");
        h.Add("trun.sample_count", "Number of samples in this run.");
        h.Add("trun.data_offset", "Offset from the base data offset to the first sample of this run, in bytes; it can be negative.");
        h.Add("trun.first_sample_flags", "Flags used for the first sample of the run instead of the default; usually it marks a sync sample.");
        h.Add("trun.total_size", "Total size of the samples listed in this run, added up by this tool.");
        h.Add("trun.total_duration", "Total duration of the samples of this run in the track's time scale, added up by this tool.");
        h.Add("trun.sample", "One sample of the run.");
        h.Add("trun.sample.sample_duration", "Duration of this sample in the track's time scale.");
        h.Add("trun.sample.sample_size", "Size of this sample in bytes.");
        h.Add("trun.sample.sample_flags", "Flags of this sample (sync, dependencies).");
        h.Add("trun.sample.sample_composition_time_offset", "Composition time offset: how much later than its decode time the sample is shown; version 1 allows negative values.");

        h.Box("sidx", "Segment index: a table of the pieces of media that follow, with their sizes and durations, for seeking.",
            "Used by DASH and CMAF so a player can seek without downloading everything. A wrong size breaks byte-range requests.");
        h.Add("sidx.reference_ID", "Number of the track (or stream) the index refers to.");
        h.Add("sidx.timescale", "Ticks per second of the times in this box.");
        h.Add("sidx.earliest_presentation_time", "Presentation time of the first referenced piece, in the time scale of this box.");
        h.Add("sidx.first_offset", "Distance in bytes from the end of this box to the first referenced piece.");
        h.Add("sidx.reference_count", "Number of references (pieces of media or other index boxes).");
        h.Add("sidx.total_duration", "Sum of the durations of all references, added up by this tool.");
        h.Add("sidx.reference", "One reference: a piece of media or another sidx box.");
        h.Add("sidx.reference.reference_type", "0 means the reference is to media (a moof), 1 means it is to another sidx box.");
        h.Add("sidx.reference.referenced_size", "Size in bytes of the referenced piece.");
        h.Add("sidx.reference.subsegment_duration", "Duration of the referenced piece, in the time scale of this box.");
        h.Add("sidx.reference.starts_with_SAP", "1 when the piece starts with a stream access point (a position where decoding can start).");
        h.Add("sidx.reference.SAP_type", "Kind of stream access point the piece starts with, 1 to 6; 0 means not stated.");
        h.Add("sidx.reference.SAP_delta_time", "Time from the start of the piece to its first stream access point, in the time scale of this box.");

        h.Box("pssh", "Protection system specific header: data a DRM system needs to obtain the keys of encrypted media.",
            "One box per DRM system (Widevine, PlayReady, ...). The system id names the DRM; the data is opaque to everyone else. Version 1 also lists the key ids.");
        h.Add("pssh.system_id", "Identifier (UUID) of the DRM system this data belongs to.");
        h.Add("pssh.key_id_count", "Number of key ids that follow (version 1 only).");
        h.Add("pssh.key_id", "A key id the content is encrypted with.");
        h.Add("pssh.data_size", "Size of the system-specific data in bytes.");
        h.Add("pssh.data", "The system-specific data, opaque to everyone except that DRM system.");
    }

    private static void TrackReferences(HelpList h)
    {
        h.Box("tref", "Track reference: links this track to other tracks of the movie (chapters, timecode, subtitles ...).",
            "Each child box has a reference type and a list of track ids. A link to a track that does not exist is reported, because players ignore it or fail on it.");
        h.Add("tref.child", "A reference box inside tref; its type says what the link means.");
        h.Add("tref.reference_type", "Kind of link, for example chap (chapters), tmcd (timecode), sync, cdsc (description), subt, hint or font.",
            "Types this tool does not know are listed but not explained.", RaReferences);
        h.Add("tref.track_ID", "Number of a track this track points to.");
        h.Add("box.tref-reference", "Track reference of a type this tool does not know: a list of the track ids this track points to.",
            "Players follow only the reference types they know; a link to a track that does not exist is reported.");

        foreach (var (type, meaning) in new[]
                 {
                     ("hint", "links a hint track to the media track it was made from"),
                     ("cdsc", "this track describes the referenced track"),
                     ("subt", "subtitle, timed text or overlay graphics for the referenced track"),
                     ("chap", "chapter or scene list, usually referencing a text track"),
                     ("tmcd", "time code, usually referencing a time code track"),
                     ("vdep", "auxiliary video depth"),
                     ("vplx", "auxiliary video parallax"),
                     ("thmb", "thumbnail track reference"),
                     ("auxl", "auxiliary track reference"),
                     ("font", "this track uses fonts carried in the referenced track"),
                     ("dpnd", "this track has an MPEG-4 dependency on the referenced track"),
                     ("ipir", "this track contains IPI declarations for the referenced track"),
                     ("mpod", "this track is an OD track that uses the referenced track as an included elementary stream"),
                     ("sync", "this track uses the referenced track as its synchronization source"),
                     ("adda", "additional audio track"),
                     ("adrc", "DRC metadata track")
                 })
            h.Add("box." + type, $"Track reference '{type}': {meaning}.",
                "A box of this type inside tref lists the tracks it points to. Players follow the link only for the types they know.", RaReferences);
    }

    private static void SampleTables(HelpList h)
    {
        h.Box("sgpd", "Sample group description: the list of descriptions that groups of samples can point to.",
            "Used for roll recovery (audio pre-roll), random access points, temporal layers and per-sample encryption keys. An sbgp entry gives samples one description of this list by its 1-based index.");
        h.Add("sgpd.grouping_type", "Kind of grouping the descriptions are for (roll, prol, rap, sap, sync, tele, seig ...).",
            "The sbgp box that uses these descriptions has the same grouping type. Types this tool does not know are shown as raw bytes.", RaGroups);
        h.Add("sgpd.default_length", "Size in bytes of every description; 0 means each entry states its own length.");
        h.Add("sgpd.default_sample_description_index", "Description used for samples that no sbgp box maps (version 2); 0 means none.");
        h.Add("sgpd.entry_count", "Number of descriptions in this box.");
        h.Add("sgpd.entry", "One description; its layout depends on the grouping type.");
        h.Add("sgpd.entry.description_length", "Length in bytes of this description (when entries have different lengths).");
        h.Add("sgpd.entry.roll_distance", "Roll distance: how many samples before this one decoding has to start for the output to be correct.",
            "A negative value means that many samples earlier. Audio codecs with overlapping windows need it (pre-roll).");
        h.Add("sgpd.entry.num_leading_samples_known", "1 when the number of leading samples is known (rap entries).");
        h.Add("sgpd.entry.num_leading_samples", "Number of leading samples: samples that follow the access point in decode order but are shown before it.");
        h.Add("sgpd.entry.dependent_flag", "Flag of a stream access point entry; see ISO/IEC 14496-12 for the exact meaning.");
        h.Add("sgpd.entry.SAP_type", "Stream access point type, 1 to 6; type 1 is a plain keyframe from which every later sample can be decoded.");
        h.Add("sgpd.entry.NAL_unit_type", "NAL unit type of the samples of a sync group (grouping type 'sync').");
        h.Add("sgpd.entry.level_independently_decodable", "1 when the samples of this temporal level are independently decodable.");
        h.Add("sgpd.entry.crypt_byte_block", "Number of encrypted 16-byte blocks in each pattern (pattern encryption).");
        h.Add("sgpd.entry.skip_byte_block", "Number of clear 16-byte blocks in each pattern (pattern encryption).");
        h.Add("sgpd.entry.isProtected", "1 when the samples of the group are encrypted.");
        h.Add("sgpd.entry.Per_Sample_IV_Size", "Size in bytes of the per-sample initialisation vector (8 or 16); 0 means a constant vector is used.");
        h.Add("sgpd.entry.KID", "Key id of the key that encrypts the samples of the group.");
        h.Add("sgpd.entry.data", "The raw bytes of a description whose layout this tool does not know.");

        h.Box("sbgp", "Sample to group: assigns runs of samples to the descriptions listed in an sgpd box.",
            "Each entry covers a number of consecutive samples and names one sgpd entry by its 1-based index; 0 means no group. The entries must not cover more samples than the track has.");
        h.Add("sbgp.grouping_type", "Kind of grouping; it must match the grouping type of the sgpd box it uses.", source: RaGroups);
        h.Add("sbgp.grouping_type_parameter", "Sub-type of the grouping (version 1 only), for example the layer it applies to.");
        h.Add("sbgp.entry_count", "Number of runs in this box.");
        h.Add("sbgp.entry", "One run of consecutive samples.");
        h.Add("sbgp.entry.sample_count", "Number of consecutive samples in this run.");
        h.Add("sbgp.entry.group_description_index", "1-based index into the sgpd box; 0 means these samples belong to no group.");

        h.Box("sdtp", "Sample dependency types: one byte per sample telling whether it depends on others or is disposable.",
            "Lets a player skip samples safely, for example while seeking or fast-forwarding: a sample that nothing depends on can be dropped. The sample count comes from stsz.");
        h.Add("sdtp.sample_count", "Number of samples described: one byte per sample after the version and flags.");
        h.Add("sdtp.independent_samples", "How many samples depend on no other sample (intra coded).");
        h.Add("sdtp.dependent_samples", "How many samples depend on other samples.");
        h.Add("sdtp.disposable_samples", "How many samples no other sample depends on.");
        h.Add("sdtp.entry", "The dependency bits of one sample.");
        h.Add("sdtp.entry.is_leading", "Whether the sample is a leading sample (shown before the keyframe it follows); 0 means unknown.");
        h.Add("sdtp.entry.sample_depends_on", "0 unknown, 1 depends on other samples, 2 depends on no other sample (an intra picture).");
        h.Add("sdtp.entry.sample_is_depended_on", "0 unknown, 1 other samples may depend on it, 2 no other sample depends on it (disposable).");
        h.Add("sdtp.entry.sample_has_redundancy", "0 unknown, 1 the sample has redundant coding, 2 it has none.");

        h.Box("stps", "Partial sync samples: samples that serve as approximate random access points (QuickTime).",
            "Appears in some QuickTime files, for example with open-GOP video. Players that do not know it use the sync sample table (stss) alone.");
        h.Add("stps.entry_count", "Number of partial sync sample numbers listed.");
        h.Add("stps.sample_number", "1-based number of a partial sync sample.");

        h.Box("padb", "Padding bits: how many padding bits end each sample (rare).",
            "Used by bit-oriented streams whose samples do not end on a byte boundary. Almost no player reads it.");
        h.Add("padb.sample_count", "Number of samples the box describes.");
        h.Add("padb.padded_samples", "How many samples have non-zero padding, counted by this tool.");
        h.Add("padb.padding_bits", "Number of padding bits at the end of this sample, 0 to 7.");

        h.Box("cslg", "Composition to decode timeline: the shift and range between decode times and display times.",
            "Needed when composition time offsets (ctts) can be negative: it says how far to shift so no display time precedes its decode time, and where the presentation starts and ends.");
        h.Add("cslg.compositionToDTSShift", "Shift to add to composition times so that none comes before its decode time.");
        h.Add("cslg.leastDecodeToDisplayDelta", "Smallest composition time minus decode time over all samples.");
        h.Add("cslg.greatestDecodeToDisplayDelta", "Largest composition time minus decode time over all samples.");
        h.Add("cslg.compositionStartTime", "Earliest composition time of the track, in the track's time scale.");
        h.Add("cslg.compositionEndTime", "End of the last composition of the track, in the track's time scale.");
    }

    private static void Protection(HelpList h)
    {
        h.Box("sinf", "Protection scheme information: says that a stream is encrypted and with which scheme.",
            "Sits in a sample entry whose type was replaced (for example by encv or enca). frma holds the original type, schm the scheme, schi the key information. Without the key the stream cannot be decoded.");
        h.Add("sinf.child", "A box inside sinf (frma, schm or schi).");

        h.Box("frma", "Original format: the sample entry type the stream had before it was protected.",
            "A player needs it to know which codec the decrypted samples use.");
        h.Add("frma.data_format", "The original sample entry type, for example avc1 or mp4a.");

        h.Box("schm", "Scheme type: which protection scheme (for example cenc) is used, and its version.",
            "Players must support the scheme to play the file. cenc and cbcs are the common ones.");
        h.Add("schm.scheme_type", "Four-character scheme: cenc and cens use AES-CTR, cbc1 and cbcs use AES-CBC.", source: RaSchemes);
        h.Add("schm.scheme_version", "Version of the scheme as a 16.16 number: 0x00010000 is 1.0.");
        h.Add("schm.scheme_uri", "Optional URI telling where to find the scheme; present when flag bit 0 is set.");

        h.Box("schi", "Scheme information: the data the protection scheme needs (for common encryption a tenc box).",
            "Its content depends on the scheme; for cenc and cbcs it holds the default key id and IV size in a tenc box.");
        h.Add("schi.child", "A box inside schi, usually tenc.");

        h.Box("wave", "QuickTime sound extension: wraps the sound format boxes that QuickTime sound description versions 1 and 2 use.",
            "Holds frma (the original format), the codec box (for AAC an esds) and a zero terminator. Readers must look for esds inside wave as well as directly inside mp4a.");
        h.Add("wave.child", "A box inside wave: frma, a codec box such as esds, or the 4-byte zero terminator.");
    }

    private static void Metadata(HelpList h)
    {
        h.Box("udta", "User data: free-form information about the movie or track (title, software, copyright ...).",
            "Children are QuickTime text atoms with a language code (their types start with the copyright sign) or ISO boxes such as meta. QuickTime ends the list with four zero bytes. None of it affects decoding.");
        h.Add("udta.child", "An atom or box inside udta.");
        h.Add("udta_text", "User data text: a piece of descriptive text with a language (title, software, comment ...).",
            "QuickTime stores it as a 16-bit length, a 16-bit language and the text. It never affects decoding.");
        h.Add("udta_text.text_size", "Length of the text in bytes.");
        h.Add("udta_text.language", "Language of the text: a packed three-letter ISO 639-2 code, or a QuickTime language number.");
        h.Add("udta_text.text", "The text itself.");
        h.Add("box.udta-text", "QuickTime user data text of a type this tool does not know: a text with a language code.");

        h.Box("meta", "Metadata: a container for descriptive metadata and a handler that says how to read it.",
            "In ISO files meta is a full box (version and flags first), in QuickTime a plain container. The hdlr child tells whether the items are iTunes style (mdir) or key based (mdta). Metadata never affects decoding.");
        h.Add("meta.child", "A box inside meta (hdlr, keys, ilst ...).");
        h.Add("meta.handler", "The handler type found in the hdlr box of meta: mdir is iTunes-style (ilst), mdta is QuickTime keys plus ilst.");

        h.Box("keys", "Metadata keys: the table of key names that the numbered ilst items refer to (QuickTime metadata).",
            "In key-based metadata an ilst item is named by a number that points into this table. Keys are usually reverse-DNS names such as com.apple.quicktime.model.");
        h.Add("keys.entry_count", "Number of keys in the table.");
        h.Add("keys.entry", "One key; items refer to it by position, starting at 1.");
        h.Add("keys.entry.key_size", "Size of the key entry in bytes, including its own size and namespace fields.");
        h.Add("keys.entry.key_namespace", "Namespace of the key; mdta means a reverse-DNS name defined by QuickTime.", source: RaKeys);
        h.Add("keys.entry.key_value", "The key name, for example com.apple.quicktime.software.");

        h.Box("ilst", "Metadata item list: the container of iTunes-style and QuickTime metadata items (title, artist, cover ...).",
            "Each child is one item whose value is in a data box. Players and libraries show them as tags. They never affect decoding.");
        h.Add("ilst.child", "One metadata item; its type names the item or, in key-based metadata, numbers a key.");
        h.Add("item", "A metadata item: a named value such as title, artist, track number or cover art.",
            "The value is stored in a data child box; this row group shows it as text, a number or a short description of binary data.");
        h.Add("item.type", "Four-character item type: it names the item or, in key-based metadata, is a number that points into the keys box.");
        h.Add("item.value", "The value of the item as text, a number or a description of binary data.");
        h.Add("item.mean", "Namespace of a custom item, for example com.apple.iTunes.");
        h.Add("item.name", "Name of a custom item inside its namespace, for example iTunNORM.");
        h.Add("box.ilst-item", "Metadata item of a type this tool does not know, or a number that points into the keys box.",
            "The value is stored in a data child box.");

        h.Box("data", "Metadata value: the value of a metadata item, with a type code and a locale.",
            "Sits inside an ilst item. The type code says whether the value is text, a number or an image.");
        h.Add("data.type_set", "Which table the data type comes from; 0 means the well-known types.");
        h.Add("data.data_type", "Kind of value: 1 UTF-8 text, 13 JPEG image, 14 PNG image, 21 signed integer, 22 unsigned integer, 0 implicit.");
        h.Add("data.locale", "Country and language the value is written for; 0 means the default.");
        h.Add("data.value", "The value itself, shown as text, a number or a short description of binary data.");

        foreach (var (type, name) in MetadataAtoms.All)
        {
            var (summary, detail) = AtomText(Fmt.FourCc(type), name);
            h.Add("box." + Fmt.FourCc(type), summary, detail);
        }
    }

    private static (string Summary, string Detail) AtomText(string type, string name)
    {
        const string Generic = "A descriptive tag stored as a QuickTime text atom in udta or as an iTunes-style item in ilst. It never affects how audio or video is decoded.";
        return type switch
        {
            "----" => ("Custom metadata item: a free-form iTunes item with a namespace (mean), a name and a data box.",
                "Used by programs for their own tags, for example com.apple.iTunes with iTunNORM (the loudness normalisation data)."),
            "covr" => ("Cover art: a JPEG or PNG picture in a data box.", "Players and libraries show it as the album or movie artwork."),
            "trkn" => ("Track number and total number of tracks.", Generic),
            "disk" => ("Disc number and total number of discs.", Generic),
            "gnre" => ("Genre as a number of the ID3v1 genre list.", Generic),
            "tmpo" => ("Tempo in beats per minute.", Generic),
            "cpil" => ("Compilation flag: 1 when the track is part of a compilation.", Generic),
            "pgap" => ("Gapless playback flag: 1 when the track belongs to a gapless album.", Generic),
            "stik" => ("iTunes media kind, for example music, movie or TV show.", Generic),
            "\u00A9xyz" => ("Location of the recording, usually as an ISO 6709 text such as +37.3318-122.0312/.", Generic),
            _ => ($"Metadata tag: {name} (descriptive, not used for decoding).", Generic)
        };
    }

    private static void VersionsAndFlags(HelpList h)
    {
        const string DefaultVersion = "Version of the box layout. Readers only understand the versions the standard defines; for a version this tool does not know the rest of the box is not interpreted.";
        const string DefaultFlags = "Flag bits defined by the standard for this box; most boxes define none and write 0.";

        var versions = new Dictionary<string, string>
        {
            ["cslg"] = "Version 1 uses 64-bit fields, version 0 uses 32-bit fields.",
            ["mehd"] = "Version 1 stores a 64-bit fragment duration (needed for very long movies), version 0 stores 32 bits.",
            ["pssh"] = "Version 1 adds a list of key ids before the system data.",
            ["sbgp"] = "Version 1 adds the grouping type parameter.",
            ["sgpd"] = "Version 1 adds the default entry length, version 2 adds the default sample description index.",
            ["sidx"] = "Version 1 stores 64-bit times and offsets, version 0 stores 32 bits.",
            ["tfdt"] = "Version 1 stores a 64-bit decode time (needed once the time passes about 2^32 ticks), version 0 stores 32 bits.",
            ["trun"] = "Version 1 stores the composition time offsets as signed numbers, version 0 as unsigned numbers."
        };
        var flags = new Dictionary<string, (string Summary, string Detail)>
        {
            ["tfhd"] = ("Which optional fields follow the track id; shown in hex.",
                "Bits: base data offset, sample description index, default duration, default size, default flags, duration is empty, default base is moof. The row's meaning lists the ones that are set."),
            ["trun"] = ("Which optional fields exist per run and per sample; shown in hex.",
                "Bits: data offset, first sample flags, then per sample duration, size, flags and composition time offset. The row's meaning lists the ones that are set."),
            ["url"] = ("Bit 0 (value 1): the media data is in this same file.", "When it is not set, the location says where the media data is."),
            ["urn"] = ("Bit 0 (value 1): the media data is in this same file.", "When it is not set, the name and location say where the media data is."),
            ["vmhd"] = ("The standard requires the flags value 1.", "Players ignore it."),
            ["schm"] = ("Bit 0 (value 1): a scheme URI follows the scheme version.", DefaultFlags)
        };

        foreach (var root in new[]
                 {
                     "cslg", "dref", "hmhd", "keys", "mehd", "meta", "nmhd", "padb", "pssh", "sbgp", "schm", "sdtp", "sgpd", "sidx", "smhd", "stps",
                     "tfdt", "tfhd", "trex", "trun", "url", "urn", "vmhd"
                 })
        {
            h.Add(root + ".version", "Version of this box layout.", versions.GetValueOrDefault(root, DefaultVersion));
            var (summary, detail) = flags.GetValueOrDefault(root, ("Flag bits of this box; 0 when the box defines none.", DefaultFlags));
            h.Add(root + ".flags", summary, detail);
        }
    }

    private sealed class HelpList
    {
        public List<HelpEntry> Entries { get; } = new(420);

        public void Add(string id, string summary, string? detail = null, string? source = null) => Entries.Add(new HelpEntry(id, summary, detail, source));

        /// <summary>Adds the entry of a box under <c>box.&lt;type&gt;</c> and under the path of its root group row (the type without trailing spaces).</summary>
        public void Box(string type, string summary, string detail)
        {
            var path = type.TrimEnd();
            Add("box." + type, summary, detail);
            Add(path, summary, detail);
            if (path != type) Add("box." + path, summary, detail);
        }
    }
}
