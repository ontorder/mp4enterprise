using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Codecs.Aac;

/// <summary>
/// Plain-language help for the AAC rows: the <c>esds</c> box (<c>box.esds</c> and the row paths of its descriptors and of the AudioSpecificConfig)
/// and the rows of a described sample. The <c>esds</c> paths exist twice, with and without the ES descriptor level, because a damaged
/// box may start with the DecoderConfigDescriptor.
/// </summary>
internal static class AacHelp
{
    private const string TagSummary = "Descriptor tag: the kind of descriptor (0x03 ES, 0x04 decoder config, 0x05 decoder specific info, 0x06 SL config).";
    private const string LengthSummary = "Length of the descriptor body in bytes, in 1 to 4 bytes of 7 bits each; a set top bit means another byte follows.";
    private const string LengthDetail = "Writers may use 4 bytes even for short descriptors (80 80 80 xx); that is allowed. A length that runs past the box is reported as a finding.";

    private delegate void AddHelp(string id, string summary, string? detail = null);

    public static IReadOnlyList<HelpEntry> All { get; } = Build();

    private static List<HelpEntry> Build()
    {
        var list = new List<HelpEntry>(200);
        void Add(string id, string summary, string? detail = null) => list.Add(new HelpEntry(id, summary, detail));

        const string esdsSummary = "Elementary stream descriptor: the decoder configuration of an MPEG-4 audio (AAC) stream.";
        const string esdsDetail = "Every mp4a sample entry needs one, directly or inside the QuickTime wave box. It carries the AudioSpecificConfig that tells a decoder the AAC profile, sampling rate and channels. Without a valid one the track cannot be decoded.";
        Add("box.esds", esdsSummary, esdsDetail);
        Add("esds", esdsSummary, esdsDetail);
        Add("esds.version", "Version of the esds box; it must be 0.", "A different version is not understood and the descriptors are not read.");
        Add("esds.flags", "Flag bits of the esds box; the standard defines none and they are 0.");
        Add("esds.trailing_bytes", "Bytes after the last descriptor; readers ignore them.", "A few trailing bytes are harmless; many of them suggest a damaged box.");

        Add("esds.es_descriptor", "ES descriptor: describes the elementary stream and holds its decoder configuration.",
            "It is the outermost descriptor of an esds box. Readers skip its optional fields (dependency, URL, clock reference) and read the decoder configuration inside it.");
        Add("esds.es_descriptor.tag", TagSummary);
        Add("esds.es_descriptor.length", LengthSummary, LengthDetail);
        Add("esds.es_descriptor.es_id", "Elementary stream ID: a number that identifies the stream inside the MPEG-4 system.", "Players normally ignore it in MP4 files.");
        Add("esds.es_descriptor.stream_dependence_flag", "1 when the ID of another stream follows because this stream depends on it.");
        Add("esds.es_descriptor.url_flag", "1 when the stream is at a URL (given below) instead of inside the file.", "MP4 files normally keep the stream inside the file; a URL is not followed by this tool.");
        Add("esds.es_descriptor.ocr_stream_flag", "1 when the ID of a clock reference stream follows.");
        Add("esds.es_descriptor.stream_priority", "Priority of the stream among the others, 0 to 31; normally 0.");
        Add("esds.es_descriptor.depends_on_es_id", "ID of the stream this stream depends on.");
        Add("esds.es_descriptor.url_length", "Length of the URL in bytes.");
        Add("esds.es_descriptor.url", "The URL of the stream.");
        Add("esds.es_descriptor.ocr_es_id", "ID of the stream that provides the clock reference.");

        foreach (var parent in new[] { "esds.es_descriptor", "esds" })
            Descriptors(Add, parent);

        Add("aac_sample", "One AAC access unit: the coded audio for one frame (normally 1024 samples per channel).",
            "Every sample of an AAC track should be a whole frame. The first bytes show which kind of element the frame starts with.");
        Add("aac_sample.size", "Size of the sample in bytes.", "A sample of one byte or less holds no audio. A sample far above 768 bytes per channel is more than a frame can normally hold.");
        Add("aac_sample.first_element", "First element of the frame: 0 single channel, 1 pair, 2 coupling, 3 LFE, 4 data, 5 program config, 6 fill, 7 end.",
            "A frame normally starts with a channel element (0 or 1) or a data or fill element. 7 as the first element means an empty frame.");
        Add("aac_sample.fill_count", "Size of the fill element, in bytes; 15 means an extra byte holds the rest of the size.");
        Add("aac_sample.element_instance_tag", "Tag that identifies the first element among elements of the same kind in the frame.");

        return list;
    }

    private static void Descriptors(AddHelp add, string parent)
    {
        add(parent + ".descriptor", "Other descriptor: a descriptor this tool does not interpret, shown as bytes.", "Readers skip descriptors they do not know, using the length.");
        add(parent + ".descriptor.tag", TagSummary, null);
        add(parent + ".descriptor.length", LengthSummary, LengthDetail);
        add(parent + ".descriptor.data", "The bytes of the descriptor body.", null);

        var config = parent + ".decoder_config";
        add(config, "Decoder configuration: the object type, stream type, buffer size and bit rates, followed by the decoder specific info.",
            "Players read it first to decide which decoder to start. A configuration that is missing or cut short makes the track unplayable.");
        add(config + ".tag", TagSummary, null);
        add(config + ".length", LengthSummary, LengthDetail);
        add(config + ".object_type_indication", "Codec of the stream: 0x40 is MPEG-4 audio (AAC), 0x66 to 0x68 MPEG-2 AAC, 0x69 and 0x6B MP3 family audio.",
            "For an mp4a sample entry it should be 0x40. A different value means another decoder is needed; MP3 in mp4a is reported but not analysed.");
        add(config + ".stream_type", "Stream type: 5 means an audio stream.", "Any other value in an audio track is a sign of a wrong or damaged configuration.");
        add(config + ".up_stream", "Direction of the stream: 0 is the normal downstream direction, 1 is upstream.", null);
        add(config + ".reserved", "Reserved bit; the standard sets it to 1.", null);
        add(config + ".buffer_size_db", "Size in bytes of the decoder buffer the stream needs; 0 means not stated.",
            "A value smaller than the biggest sample is reported as a finding, because a strict decoder could run out of buffer.");
        add(config + ".max_bitrate", "Largest bit rate over any one-second window, in bits per second; 0 means not stated.", null);
        add(config + ".avg_bitrate", "Average bit rate of the stream, in bits per second; 0 means not stated.",
            "A value far from the real size of the samples divided by the duration is reported as a finding.");
        add(config + ".descriptor", "Other descriptor: a descriptor this tool does not interpret, shown as bytes.", "Readers skip descriptors they do not know, using the length.");
        add(config + ".descriptor.tag", TagSummary, null);
        add(config + ".descriptor.length", LengthSummary, LengthDetail);
        add(config + ".descriptor.data", "The bytes of the descriptor body.", null);

        var dsi = config + ".decoder_specific_info";
        add(dsi, "Decoder specific info: for AAC this is the AudioSpecificConfig, the few bytes every AAC decoder starts from.",
            "It names the AAC profile, the sampling rate and the channel layout. A wrong value makes the decoder produce silence, noise or the wrong speed.");
        add(dsi + ".tag", TagSummary, null);
        add(dsi + ".length", LengthSummary, LengthDetail);
        add(dsi + ".data", "The configuration bytes of a stream that is not audio, shown as bytes.", null);
        AudioSpecificConfig(add, dsi);

        var sl = parent + ".sl_config";
        add(sl, "Sync layer configuration: how access units are packaged in the stream; MP4 files use the predefined value 2.",
            "Readers ignore it in MP4 files; the standard asks for the predefined configuration 2.");
        add(sl + ".tag", TagSummary, null);
        add(sl + ".length", LengthSummary, LengthDetail);
        add(sl + ".predefined", "Predefined configuration: 0 custom (fields follow), 1 null SL packet header, 2 the configuration for MP4 files.", null);
        add(sl + ".data", "The remaining bytes of the sync layer configuration.", null);
    }

    private static void AudioSpecificConfig(AddHelp add, string dsi)
    {
        add(dsi + ".audio_object_type", "Audio object type: the AAC profile or coding tool of the stream (2 is AAC-LC, 5 is SBR, 29 is PS).",
            "Most files use 2 (AAC-LC). 5 and 29 signal HE-AAC and HE-AAC v2 explicitly. A decoder that does not support the type cannot play the stream. Values from 32 up are written with an escape (31 plus 6 more bits).");
        add(dsi + ".sampling_frequency_index", "Sampling frequency index: 0 to 12 stand for a rate (3 is 48 kHz, 4 is 44.1 kHz); 15 means a 24-bit rate follows.",
            "Indexes 13 and 14 are reserved and make the configuration invalid. With explicit SBR signalling this is the rate of the core coder, which is half of the output rate.");
        add(dsi + ".sampling_frequency", "Explicit sampling frequency in Hz, written when the index is 15.");
        add(dsi + ".channel_configuration", "Channel configuration: how many channels there are and where they go (1 mono, 2 stereo, 6 is 5.1, 7 is 7.1).",
            "0 means a program config element defines the layout. 8 to 10 and 15 are reserved. A wrong value gives the wrong speaker layout, or none at all.");
        add(dsi + ".extension_sampling_frequency_index", "Sampling frequency index of the extension: the output rate when SBR doubles the core rate.", null);
        add(dsi + ".extension_sampling_frequency", "Explicit sampling frequency of the extension in Hz, written when its index is 15.", null);
        add(dsi + ".base_audio_object_type", "Audio object type of the core coder that sits below an explicit SBR or PS signal.", null);
        add(dsi + ".extension_channel_configuration", "Channel configuration of the extension (only for the scalable object type 22).", null);

        add(dsi + ".eld_specific_config", "ELD specific config: the settings of the Enhanced Low Delay AAC coder.", "This tool reads only its frame length flag.");
        add(dsi + ".eld_specific_config.frame_length_flag", "Frame length flag of ELD: 0 means 512 samples per frame, 1 means 480.", null);

        var ga = dsi + ".ga_specific_config";
        add(ga, "General audio specific config: the settings shared by the AAC family of object types.", "It follows the sampling rate and channel configuration.");
        add(ga + ".frame_length_flag", "Frame length flag: 0 means 1024 samples per frame (the normal AAC frame), 1 means 960.",
            "960-sample frames are used by a few low-delay and broadcast systems. The sample durations in the file should match the frame length.");
        add(ga + ".depends_on_core_coder", "1 when this layer depends on a core coder and a core coder delay follows (scalable AAC).", null);
        add(ga + ".core_coder_delay", "Delay of the core coder, in samples.", null);
        add(ga + ".extension_flag", "Extension flag: 1 when more fields follow for error resilient or scalable object types.", null);
        add(ga + ".layer_nr", "Layer number of a scalable stream.", null);
        add(ga + ".num_of_sub_frame", "Number of sub frames (error resilient BSAC).", null);
        add(ga + ".layer_length", "Length of the layer (error resilient BSAC).", null);
        add(ga + ".aac_section_data_resilience_flag", "1 when the section data is coded in a way that resists errors.", null);
        add(ga + ".aac_scalefactor_data_resilience_flag", "1 when the scale factor data is coded in a way that resists errors.", null);
        add(ga + ".aac_spectral_data_resilience_flag", "1 when the spectral data is coded in a way that resists errors.", null);
        add(ga + ".extension_flag3", "Extension flag 3: reserved for future use; it should be 0.", null);

        var pce = ga + ".program_config_element";
        add(pce, "Program config element: an explicit list of the channel elements, used when the channel configuration is 0.",
            "It lets a stream use a layout the numbered configurations do not have. Players that do not read it may play a wrong layout.");
        add(pce + ".element_instance_tag", "Tag that identifies this program config element.", null);
        add(pce + ".object_type", "Profile of the program: 0 AAC Main, 1 AAC-LC, 2 AAC SSR, 3 AAC LTP.", null);
        add(pce + ".sampling_frequency_index", "Sampling frequency index of the program.", null);
        add(pce + ".num_front_channel_elements", "Number of front channel elements.", null);
        add(pce + ".num_side_channel_elements", "Number of side channel elements.", null);
        add(pce + ".num_back_channel_elements", "Number of back channel elements.", null);
        add(pce + ".num_lfe_channel_elements", "Number of LFE (low-frequency effects) channel elements.", null);
        add(pce + ".num_assoc_data_elements", "Number of associated data elements.", null);
        add(pce + ".num_valid_cc_elements", "Number of coupling channel elements.", null);
        add(pce + ".mono_mixdown_present", "1 when a mono mixdown element is named.", null);
        add(pce + ".mono_mixdown_element_number", "Number of the element that carries the mono mixdown.", null);
        add(pce + ".stereo_mixdown_present", "1 when a stereo mixdown element is named.", null);
        add(pce + ".stereo_mixdown_element_number", "Number of the element that carries the stereo mixdown.", null);
        add(pce + ".matrix_mixdown_idx_present", "1 when matrix mixdown coefficients are given.", null);
        add(pce + ".matrix_mixdown_idx", "Which matrix mixdown coefficients to use for the stereo downmix of a 5-channel stream.", null);
        add(pce + ".pseudo_surround_enable", "1 when the stereo mixdown is a pseudo surround (matrix encoded) signal.", null);
        add(pce + ".front_channel_elements", "The front channel elements: single channel elements (SCE) and channel pairs (CPE) with their tags.", null);
        add(pce + ".side_channel_elements", "The side channel elements: single channel elements (SCE) and channel pairs (CPE) with their tags.", null);
        add(pce + ".back_channel_elements", "The back channel elements: single channel elements (SCE) and channel pairs (CPE) with their tags.", null);
        add(pce + ".lfe_channel_elements", "The LFE channel element tags.", null);
        add(pce + ".assoc_data_elements", "The associated data element tags.", null);
        add(pce + ".cc_elements", "The coupling channel elements.", null);
        add(pce + ".comment_field_bytes", "Length of the comment text in bytes.", null);
        add(pce + ".comment_field_data", "The comment text.", null);

        add(dsi + ".ep_config", "Error protection configuration: 0 means none; 2 and 3 mean error protection specific config follows (not read).", null);

        var sync = dsi + ".sync_extension";
        add(sync, "Backward-compatible extension: explicit signalling that SBR (and PS) are used on top of the core AAC.",
            "Old decoders ignore it and play the core at its own rate; new ones double the rate. A file without it may still use SBR implicitly, which only a decoder can find out.");
        add(sync + ".sync_extension_type", "Marker 0x2B7 that introduces the extension.", null);
        add(sync + ".extension_audio_object_type", "Audio object type of the extension: 5 means SBR.", null);
        add(sync + ".sbr_present_flag", "1 when SBR (spectral band replication) is present, 0 when it is explicitly absent.", null);
        add(sync + ".extension_sampling_frequency_index", "Sampling frequency index of the output after SBR.", null);
        add(sync + ".extension_sampling_frequency", "Explicit sampling frequency of the output after SBR, in Hz.", null);
        add(sync + ".sync_extension_type_ps", "Marker 0x548 that introduces the parametric stereo flag.", null);
        add(sync + ".ps_present_flag", "1 when parametric stereo (PS) is present.", null);

        add(dsi + ".unread_bits", "The bits after the part this tool reads: the rest of the configuration of an object type it does not parse.", null);
        add(dsi + ".unused_bits", "The bits after the configuration: normally zero padding up to the byte boundary.", null);
    }
}
