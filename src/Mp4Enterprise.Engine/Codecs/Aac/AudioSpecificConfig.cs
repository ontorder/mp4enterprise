using Mp4Enterprise.Engine.Bits;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Codecs.Aac;

internal enum AscStatus : byte
{
    Ok = 0,
    /// <summary>Only the optional extension (SBR/PS signalling) is cut short; the core configuration is complete.</summary>
    ExtensionCut,
    /// <summary>The mandatory syntax needs more bits than the configuration holds.</summary>
    Truncated,
    /// <summary>A value that the standard forbids: Null object type, reserved sampling frequency index, zero explicit rate, reserved channel configuration.</summary>
    Invalid,
    /// <summary>A valid object type whose specific configuration this reader does not parse (CELP, ALS, USAC...). The header fields are still read.</summary>
    Unsupported
}

internal enum AacExtensionSignalling : byte
{
    /// <summary>The configuration says nothing about SBR or PS (they may still be present implicitly).</summary>
    None = 0,
    /// <summary>A sync extension (0x2B7) after the core configuration; decoders that do not know it ignore it.</summary>
    BackwardCompatible,
    /// <summary>The object type itself is 5 (SBR) or 29 (PS) and wraps the core object type.</summary>
    Hierarchical
}

/// <summary>
/// The decoder configuration of an MPEG-4 audio stream (ISO/IEC 14496-3 1.6.2.1), read as far as the container-level
/// analysis needs: object type, rates, channels, frame length and the SBR/PS signalling. Immutable; the parse never throws.
/// </summary>
internal sealed record AudioSpecificConfig
{
    public AscStatus Status { get; init; }
    /// <summary>Plain-language description of what is wrong or not read; null when <see cref="Status"/> is Ok.</summary>
    public string? Problem { get; init; }
    /// <summary>The first object type signalled; 5 or 29 for explicit hierarchical signalling.</summary>
    public int AudioObjectType { get; init; }
    /// <summary>The object type of the core coder (equal to <see cref="AudioObjectType"/> unless the signalling is hierarchical).</summary>
    public int BaseObjectType { get; init; }
    public int SamplingFrequencyIndex { get; init; } = -1;
    /// <summary>Sampling rate of the core coder in Hz; 0 when it could not be read or is invalid.</summary>
    public int SamplingFrequency { get; init; }
    public int ChannelConfiguration { get; init; } = -1;
    /// <summary>Channels of the core coder; 0 when unknown (reserved configuration or an unreadable program config element).</summary>
    public int ChannelCount { get; init; }
    public AacExtensionSignalling Signalling { get; init; }
    /// <summary>True/false when the configuration says explicitly that SBR is present/absent; null when it says nothing.</summary>
    public bool? SbrPresent { get; init; }
    public bool? PsPresent { get; init; }
    public int ExtensionObjectType { get; init; }
    /// <summary>Output rate when SBR is signalled; 0 otherwise.</summary>
    public int ExtensionSamplingFrequency { get; init; }
    /// <summary>Samples per frame of the core coder (1024/960, or 512/480 for the low-delay types); 0 when not known.</summary>
    public int FrameLength { get; init; }
    public bool DependsOnCoreCoder { get; init; }
    public bool HasProgramConfig { get; init; }
    public int EpConfig { get; init; } = -1;
    public int BitsRead { get; init; }

    /// <summary>True when the core object type, rate and channel configuration were read and are valid.</summary>
    public bool HasCoreParameters => Status is not (AscStatus.Truncated or AscStatus.Invalid) && BaseObjectType != 0 && SamplingFrequency > 0;

    public int OutputSamplingFrequency => SbrPresent == true && ExtensionSamplingFrequency > 0 ? ExtensionSamplingFrequency : SamplingFrequency;
    public int OutputChannelCount => PsPresent == true && ChannelCount == 1 ? 2 : ChannelCount;

    /// <summary>"AAC-LC", "HE-AAC", "HE-AACv2" or the plain object type name.</summary>
    public string ShortName
    {
        get
        {
            var core = AacTables.ObjectTypeName(BaseObjectType);
            if (BaseObjectType == 2 && SbrPresent == true) return PsPresent == true ? "HE-AACv2" : "HE-AAC";
            return SbrPresent == true ? core + "+SBR" : core;
        }
    }

    /// <summary>The profile in words, with how the SBR/PS signalling reads.</summary>
    public string ProfileName
    {
        get
        {
            var core = AacTables.ObjectTypeName(BaseObjectType);
            if (SbrPresent == true && PsPresent == true) return BaseObjectType == 2 ? "HE-AAC v2 (AAC-LC + SBR + PS)" : core + " + SBR + PS";
            if (SbrPresent == true) return BaseObjectType == 2 ? "HE-AAC (AAC-LC + SBR)" : core + " + SBR";
            if (SbrPresent == false && Signalling == AacExtensionSignalling.BackwardCompatible) return core + " (extension signalled, SBR absent)";
            return core;
        }
    }

    public string SignallingText
    {
        get
        {
            if (Signalling == AacExtensionSignalling.None) return "not signalled (SBR or PS may still be present implicitly)";
            var kind = Signalling == AacExtensionSignalling.Hierarchical ? "explicit hierarchical" : "backward-compatible extension";
            if (SbrPresent == false) return kind + ": SBR absent";
            var ps = PsPresent == true ? " and PS" : "";
            return SbrPresent == true ? $"{kind}: SBR{ps} present, output {AacTables.RateText(OutputSamplingFrequency)}" : kind + ": extension type " + ExtensionObjectType;
        }
    }

    public static AudioSpecificConfig Parse(ReadOnlySpan<byte> data, long baseOffset = 0, FieldRecorder? recorder = null)
    {
        var builder = new Builder();
        var r = new AscReader(data, baseOffset, recorder);
        ParseCore(ref r, builder);
        builder.BitsRead = (int)Math.Min(r.Position, int.MaxValue);
        r.RecordUnused(builder);
        return builder.ToConfig();
    }

    private static void ParseCore(ref AscReader r, Builder b)
    {
        var audioObjectType = r.ReadObjectType("audio_object_type", "Audio object type", AacExtensionSignalling.Hierarchical);
        if (r.Failed) { b.Cut(AscStatus.Truncated, "the configuration ends inside the audio object type"); return; }
        b.AudioObjectType = b.BaseObjectType = audioObjectType;
        if (audioObjectType == 0) { b.Cut(AscStatus.Invalid, "audio object type 0 (Null) is not allowed"); return; }

        var rateIndex = (int)r.Read(4, "sampling_frequency_index", "Sampling frequency index", static v =>
            v < 13 ? AacTables.RateText(AacTables.SamplingRateOfIndex((int)v)) : v == 15 ? "an explicit 24-bit rate follows" : "reserved");
        var rate = AacTables.SamplingRateOfIndex(rateIndex);
        if (rateIndex == AacTables.ExplicitRateIndex)
            rate = (int)r.Read(24, "sampling_frequency", "Sampling frequency (Hz)", static v => AacTables.RateText((int)v));
        var channelConfig = (int)r.Read(4, "channel_configuration", "Channel configuration", ChannelMeaning);
        if (r.Failed) { b.Cut(AscStatus.Truncated, "the configuration ends inside the sampling frequency or channel configuration"); return; }
        b.SamplingFrequencyIndex = rateIndex;
        b.SamplingFrequency = rate;
        b.ChannelConfiguration = channelConfig;
        b.ChannelCount = AacTables.ChannelsOfConfig(channelConfig);

        if (rateIndex is 13 or 14) { b.SamplingFrequency = 0; b.Cut(AscStatus.Invalid, $"sampling frequency index {rateIndex} is reserved"); return; }
        if (rate <= 0) { b.Cut(AscStatus.Invalid, "the explicit sampling frequency is 0"); return; }
        var familyUsesChannelConfig = AacTables.HasGaSpecificConfig(audioObjectType) || audioObjectType is 5 or 29;
        if (familyUsesChannelConfig && AacTables.IsReservedChannelConfig(channelConfig))
        {
            b.ChannelCount = 0;
            b.Cut(AscStatus.Invalid, $"channel configuration {channelConfig} is reserved");
            return;
        }

        var baseType = audioObjectType;
        if (audioObjectType == 29 && r.LooksLikeMp3OnMp4Draft())
        {
            b.Cut(AscStatus.Unsupported, "audio object type 29 in the layout of the MP3-on-MP4 draft is not read");
            return;
        }
        if (audioObjectType is 5 or 29)
        {
            b.Signalling = AacExtensionSignalling.Hierarchical;
            b.ExtensionObjectType = 5;
            b.SbrPresent = true;
            if (audioObjectType == 29) b.PsPresent = true;
            var extIndex = (int)r.Read(4, "extension_sampling_frequency_index", "Extension sampling frequency index", static v =>
                v < 13 ? AacTables.RateText(AacTables.SamplingRateOfIndex((int)v)) : v == 15 ? "an explicit 24-bit rate follows" : "reserved");
            var extRate = AacTables.SamplingRateOfIndex(extIndex);
            if (extIndex == AacTables.ExplicitRateIndex)
                extRate = (int)r.Read(24, "extension_sampling_frequency", "Extension sampling frequency (Hz)", static v => AacTables.RateText((int)v));
            baseType = r.ReadObjectType("base_audio_object_type", "Audio object type of the core coder");
            if (r.Failed) { b.Cut(AscStatus.Truncated, "the configuration ends inside the hierarchical SBR/PS signalling"); return; }
            b.BaseObjectType = baseType;
            if (extRate <= 0) { b.Cut(AscStatus.Invalid, "the extension sampling frequency is reserved or 0"); return; }
            b.ExtensionSamplingFrequency = extRate;
            if (baseType == 22) r.Read(4, "extension_channel_configuration", "Extension channel configuration");
            if (baseType == 0) { b.Cut(AscStatus.Invalid, "the core audio object type is 0 (Null)"); return; }
            if (baseType is 5 or 29) { b.Cut(AscStatus.Unsupported, "the core audio object type is itself an SBR/PS signal"); return; }
        }

        if (AacTables.HasGaSpecificConfig(baseType)) ParseGa(ref r, b, baseType, channelConfig);
        else if (baseType == 39)
        {
            r.Enter("eld_specific_config", "ELD specific config");
            var shortFrame = r.Read(1, "frame_length_flag", "Frame length flag", static v => v == 0 ? "512 samples per frame" : "480 samples per frame") != 0;
            r.Leave();
            b.FrameLength = shortFrame ? 480 : 512;
            b.Cut(AscStatus.Unsupported, $"audio object type 39 ({AacTables.ObjectTypeName(39)}) is only read as far as its frame length");
            return;
        }
        else
        {
            b.Cut(AscStatus.Unsupported, $"audio object type {baseType} ({AacTables.ObjectTypeName(baseType)}) has a specific configuration that is not read");
            return;
        }
        if (b.Status is AscStatus.Truncated or AscStatus.Invalid) return;

        if (baseType is 17 or 19 or 20 or 21 or 22 or 23)
        {
            b.EpConfig = (int)r.Read(2, "ep_config", "Error protection configuration", static v => v == 0 ? "no error protection" : v >= 2 ? "error protection specific config follows (not read)" : null);
            if (r.Failed) { b.Cut(AscStatus.Truncated, "the configuration ends inside the error protection configuration"); return; }
        }
        if (b.Signalling == AacExtensionSignalling.Hierarchical || b.EpConfig >= 2) return;
        ParseSyncExtension(ref r, b);
    }

    private static string? ChannelMeaning(uint config)
    {
        if (config == 0) return "defined by a program config element";
        var channels = AacTables.ChannelsOfConfig((int)config);
        if (channels == 0) return "reserved";
        var layout = AacTables.ChannelLayoutName((int)config);
        return layout.Length == 0 ? $"{channels} channels" : $"{AacTables.ChannelsText(channels)}: {layout}";
    }

    private static void ParseGa(ref AscReader r, Builder b, int objectType, int channelConfig)
    {
        r.Enter("ga_specific_config", "General audio specific config");
        var lowDelay = objectType == 23;
        var shortFrame = r.Read(1, "frame_length_flag", "Frame length flag", lowDelay
            ? static v => v == 0 ? "512 samples per frame" : "480 samples per frame"
            : static v => v == 0 ? "1024 samples per frame" : "960 samples per frame") != 0;
        if (objectType is 1 or 2 or 3 or 4 or 17) b.FrameLength = shortFrame ? 960 : 1024;
        else if (lowDelay) b.FrameLength = shortFrame ? 480 : 512;

        var dependsOnCore = r.Read(1, "depends_on_core_coder", "Depends on core coder", static v => v == 0 ? "no" : "yes, a core coder delay follows") != 0;
        b.DependsOnCoreCoder = dependsOnCore;
        if (dependsOnCore) r.Read(14, "core_coder_delay", "Core coder delay");
        var extensionFlag = r.Read(1, "extension_flag", "Extension flag") != 0;
        if (channelConfig == 0) ParseProgramConfig(ref r, b);
        if (objectType is 6 or 20) r.Read(3, "layer_nr", "Layer number");
        if (extensionFlag)
        {
            if (objectType == 22)
            {
                r.Read(5, "num_of_sub_frame", "Number of sub frames");
                r.Read(11, "layer_length", "Layer length");
            }
            if (objectType is 17 or 19 or 20 or 23)
            {
                r.Read(1, "aac_section_data_resilience_flag", "Section data resilience");
                r.Read(1, "aac_scalefactor_data_resilience_flag", "Scale factor data resilience");
                r.Read(1, "aac_spectral_data_resilience_flag", "Spectral data resilience");
            }
            r.Read(1, "extension_flag3", "Extension flag 3");
        }
        r.Leave();
        if (r.Failed)
            b.Cut(AscStatus.Truncated, b.HasProgramConfig && !b.HasProgramConfigRead
                ? "the configuration ends inside the program config element"
                : "the configuration ends inside the general audio specific config");
    }

    private static void ParseProgramConfig(ref AscReader r, Builder b)
    {
        b.HasProgramConfig = true;
        r.Enter("program_config_element", "Program config element");
        r.Read(4, "element_instance_tag", "Element instance tag");
        r.Read(2, "object_type", "Object type", static v => v switch { 0 => "AAC Main", 1 => "AAC-LC", 2 => "AAC SSR", _ => "AAC LTP" });
        r.Read(4, "sampling_frequency_index", "Sampling frequency index", static v => v < 13 ? AacTables.RateText(AacTables.SamplingRateOfIndex((int)v)) : "reserved");
        var front = (int)r.Read(4, "num_front_channel_elements", "Front channel elements");
        var side = (int)r.Read(4, "num_side_channel_elements", "Side channel elements");
        var back = (int)r.Read(4, "num_back_channel_elements", "Back channel elements");
        var lfe = (int)r.Read(2, "num_lfe_channel_elements", "LFE channel elements");
        var assoc = (int)r.Read(3, "num_assoc_data_elements", "Associated data elements");
        var coupling = (int)r.Read(4, "num_valid_cc_elements", "Coupling channel elements");
        if (r.Read(1, "mono_mixdown_present", "Mono mixdown present") != 0) r.Read(4, "mono_mixdown_element_number", "Mono mixdown element number");
        if (r.Read(1, "stereo_mixdown_present", "Stereo mixdown present") != 0) r.Read(4, "stereo_mixdown_element_number", "Stereo mixdown element number");
        if (r.Read(1, "matrix_mixdown_idx_present", "Matrix mixdown present") != 0)
        {
            r.Read(2, "matrix_mixdown_idx", "Matrix mixdown index");
            r.Read(1, "pseudo_surround_enable", "Pseudo surround enable");
        }

        var channels = r.ReadElements("front_channel_elements", "Front channel elements", front, withPairFlag: true);
        channels += r.ReadElements("side_channel_elements", "Side channel elements", side, withPairFlag: true);
        channels += r.ReadElements("back_channel_elements", "Back channel elements", back, withPairFlag: true);
        r.ReadElements("lfe_channel_elements", "LFE channel elements", lfe, withPairFlag: false);
        channels += lfe;
        r.ReadElements("assoc_data_elements", "Associated data elements", assoc, withPairFlag: false);
        r.ReadCouplingElements(coupling);
        r.AlignToByte();
        var comment = (int)r.Read(8, "comment_field_bytes", "Comment length (bytes)");
        r.SkipBytes(comment, "comment_field_data", "Comment");
        r.Leave();
        b.HasProgramConfigRead = !r.Failed;
        b.ChannelCount = r.Failed ? 0 : channels;
    }

    private static void ParseSyncExtension(ref AscReader r, Builder b)
    {
        if (r.Remaining < 16 || r.Peek(11) != 0x2B7) return;
        r.Enter("sync_extension", "Backward-compatible extension");
        r.Read(11, "sync_extension_type", "Sync extension type", static v => v == 0x2B7 ? "0x2B7, extension follows" : null);
        var extensionType = r.ReadObjectType("extension_audio_object_type", "Extension audio object type", AacExtensionSignalling.BackwardCompatible);
        b.Signalling = AacExtensionSignalling.BackwardCompatible;
        b.ExtensionObjectType = extensionType;
        if (extensionType == 5)
        {
            var sbr = r.Read(1, "sbr_present_flag", "SBR present flag", static v => v == 0 ? "no SBR" : "SBR present") != 0;
            b.SbrPresent = sbr;
            if (sbr)
            {
                var index = (int)r.Read(4, "extension_sampling_frequency_index", "Extension sampling frequency index", static v =>
                    v < 13 ? AacTables.RateText(AacTables.SamplingRateOfIndex((int)v)) : v == 15 ? "an explicit 24-bit rate follows" : "reserved");
                var extRate = AacTables.SamplingRateOfIndex(index);
                if (index == AacTables.ExplicitRateIndex)
                    extRate = (int)r.Read(24, "extension_sampling_frequency", "Extension sampling frequency (Hz)", static v => AacTables.RateText((int)v));
                b.ExtensionSamplingFrequency = extRate;
            }
            if (r.Remaining >= 12 && r.Peek(11) == 0x548)
            {
                r.Read(11, "sync_extension_type_ps", "Sync extension type (PS)", static _ => "0x548, PS signalling follows");
                var ps = r.Read(1, "ps_present_flag", "PS present flag", static v => v == 0 ? "no PS" : "PS present") != 0;
                b.PsPresent = sbr && ps;
            }
        }
        r.Leave();
        if (r.Failed) b.Cut(AscStatus.ExtensionCut, "the configuration ends inside the SBR/PS signalling");
    }

    private sealed class Builder
    {
        public AscStatus Status;
        public string? Problem;
        public int AudioObjectType;
        public int BaseObjectType;
        public int SamplingFrequencyIndex = -1;
        public int SamplingFrequency;
        public int ChannelConfiguration = -1;
        public int ChannelCount;
        public AacExtensionSignalling Signalling;
        public bool? SbrPresent;
        public bool? PsPresent;
        public int ExtensionObjectType;
        public int ExtensionSamplingFrequency;
        public int FrameLength;
        public bool DependsOnCoreCoder;
        public bool HasProgramConfig;
        public bool HasProgramConfigRead;
        public int EpConfig = -1;
        public int BitsRead;

        public void Cut(AscStatus status, string problem)
        {
            if (Status is AscStatus.Truncated or AscStatus.Invalid) return;
            Status = status;
            Problem = problem;
        }

        public AudioSpecificConfig ToConfig() => new()
        {
            Status = Status,
            Problem = Problem,
            AudioObjectType = AudioObjectType,
            BaseObjectType = BaseObjectType,
            SamplingFrequencyIndex = SamplingFrequencyIndex,
            SamplingFrequency = SamplingFrequency,
            ChannelConfiguration = ChannelConfiguration,
            ChannelCount = ChannelCount,
            Signalling = Signalling,
            SbrPresent = SbrPresent,
            PsPresent = PsPresent,
            ExtensionObjectType = ExtensionObjectType,
            ExtensionSamplingFrequency = ExtensionSamplingFrequency,
            FrameLength = FrameLength,
            DependsOnCoreCoder = DependsOnCoreCoder,
            HasProgramConfig = HasProgramConfig,
            EpConfig = EpConfig,
            BitsRead = BitsRead
        };
    }

    /// <summary>MSB-first reader over the configuration bytes that records every field it reads as a bit row at its exact file position.</summary>
    private ref struct AscReader
    {
        private BitReader bits;
        private readonly ReadOnlySpan<byte> data;
        private readonly long baseOffset;
        private readonly FieldRecorder? recorder;

        public AscReader(ReadOnlySpan<byte> data, long baseOffset, FieldRecorder? recorder)
        {
            bits = new BitReader(data);
            this.data = data;
            this.baseOffset = baseOffset;
            this.recorder = recorder;
        }

        public readonly bool Failed => bits.Failed;
        public readonly long Position => bits.BitPosition;
        public readonly long Remaining => bits.BitsRemaining;

        public readonly uint Peek(int count)
        {
            var copy = bits;
            return copy.ReadBits(count);
        }

        /// <summary>The pattern FFmpeg uses to tell an AOT 29 configuration of the W6132 MP3-on-MP4 draft from real PS signalling.</summary>
        public readonly bool LooksLikeMp3OnMp4Draft() => Remaining >= 9 && (Peek(3) & 3) != 0 && (Peek(9) & 0x3F) == 0;

        public uint Read(int count, string id, string name, Func<uint, string?>? meaning = null)
        {
            var at = bits.BitPosition;
            var value = bits.ReadBits(count);
            if (!bits.Failed && recorder is not null)
                recorder.Bits(id, name, value, baseOffset + (at >> 3), (int)(at & 7), count, meaning?.Invoke(value));
            return value;
        }

        /// <param name="role">How the value is used, which decides how object types 5 and 29 are worded.</param>
        public int ReadObjectType(string id, string name, AacExtensionSignalling role = AacExtensionSignalling.None)
        {
            var at = bits.BitPosition;
            var value = (int)bits.ReadBits(5);
            var length = 5;
            if (value == AacTables.EscapeObjectType)
            {
                value = 32 + (int)bits.ReadBits(6);
                length = 11;
            }
            if (!bits.Failed && recorder is not null)
                recorder.Bits(id, name, (ulong)value, baseOffset + (at >> 3), (int)(at & 7), length, value switch
                {
                    5 when role == AacExtensionSignalling.Hierarchical => "SBR (explicit hierarchical signalling)",
                    5 when role == AacExtensionSignalling.BackwardCompatible => "SBR (explicit backward-compatible signalling)",
                    29 when role == AacExtensionSignalling.Hierarchical => "PS (explicit hierarchical signalling, implies SBR)",
                    _ => AacTables.ObjectTypeName(value)
                });
            return value;
        }

        public void Enter(string id, string name) => recorder?.Enter(id, name, baseOffset + (bits.BitPosition >> 3));
        public void Leave() => recorder?.Leave();
        public void AlignToByte() => bits.AlignToByte();

        public void SkipBytes(int count, string id, string name)
        {
            var at = bits.BitPosition;
            bits.Skip((long)count * 8);
            if (bits.Failed || recorder is null || count == 0) return;
            recorder.Field(id, name, Fmt.Bytes(data.Slice((int)(at >> 3), count), 16), null, baseOffset + (at >> 3), count);
        }

        /// <summary>Reads a list of program config elements and returns the channels they carry (a pair counts 2). One row summarises the list.</summary>
        public int ReadElements(string id, string name, int count, bool withPairFlag)
        {
            var at = bits.BitPosition;
            var channels = 0;
            var width = withPairFlag ? 5 : 4;
            System.Text.StringBuilder? text = recorder is null ? null : new();
            for (var i = 0; i < count && !bits.Failed; i++)
            {
                var pair = withPairFlag && bits.ReadBit();
                var tag = bits.ReadBits(4);
                if (withPairFlag) channels += pair ? 2 : 1;
                text?.Append(i == 0 ? "" : ", ").Append(withPairFlag ? (pair ? "CPE " : "SCE ") : "tag ").Append(tag);
            }
            if (count > 0 && !bits.Failed && recorder is not null)
                RecordRange(id, name, text!.ToString(), at, count * width, withPairFlag ? $"{channels} channels" : null);
            return channels;
        }

        public void ReadCouplingElements(int count)
        {
            var at = bits.BitPosition;
            bits.Skip(count * 5L);
            if (count > 0 && !bits.Failed) RecordRange("cc_elements", "Coupling channel elements", count + " elements", at, count * 5, null);
        }

        private readonly void RecordRange(string id, string name, string raw, long at, int bitCount, string? meaning) =>
            recorder?.Field(id, name, raw, meaning, baseOffset + (at >> 3), (int)(((at & 7) + bitCount + 7) / 8), (int)(at & 7), bitCount);

        /// <summary>Records the bits after the last field: padding up to the byte boundary, or bytes the configuration does not account for.</summary>
        public readonly void RecordUnused(Builder b)
        {
            if (recorder is null || bits.Failed || b.Status is not (AscStatus.Ok or AscStatus.Unsupported)) return;
            var at = bits.BitPosition;
            var left = (int)Math.Min(bits.BitsRemaining, int.MaxValue);
            if (left <= 0) return;
            if (b.Status == AscStatus.Unsupported)
            {
                RecordRange("unread_bits", "Remaining bits (not read)", $"{left} bits", at, left, "this reader does not parse the rest of the configuration of this object type");
                return;
            }
            var allZero = true;
            for (var i = (int)(at >> 3); i < data.Length && allZero; i++)
                allZero = (data[i] & (i == (int)(at >> 3) ? 0xFF >> (int)(at & 7) : 0xFF)) == 0;
            RecordRange("unused_bits", "Unused bits", $"{left} bits", at, left, allZero ? "all zero (padding)" : "not part of the configuration");
        }
    }
}
