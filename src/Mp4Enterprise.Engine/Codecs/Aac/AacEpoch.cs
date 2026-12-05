using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Codecs.Aac;

/// <summary>
/// What one mp4a sample entry says about its audio: where its esds is, what the descriptor chain and the AudioSpecificConfig hold,
/// and the limits derived from them. <see cref="SkipReason"/> is set when the entry cannot be analysed (a stable kebab-case code).
/// </summary>
internal sealed record AacEpoch
{
    public int Index { get; init; }
    public int DescriptionIndex { get; init; }
    /// <summary>"esds" or "wave/esds"; empty when the entry has none.</summary>
    public string Location { get; init; } = "";
    public long EsdsOffset { get; init; } = -1;
    public byte[] EsdsPayload { get; init; } = [];
    public AacEsdsInfo? Esds { get; init; }
    public AudioSpecificConfig? Config { get; init; }
    /// <summary>True when there is no AudioSpecificConfig and the configuration was derived from the MPEG-2 AAC object type and the sample entry.</summary>
    public bool ConfigFromObjectType { get; init; }
    public int EntryChannels { get; init; }
    public uint EntryRate { get; init; }
    public bool EntryFieldsArePlaceholders { get; init; }
    public string? SkipReason { get; init; }
    /// <summary>Plain-language remark shown with the facts when the entry is not analysed (for example the codec behind an unknown object type).</summary>
    public string Note { get; init; } = "";
    /// <summary>"AAC-LC 44.1 kHz mono".</summary>
    public string Description { get; init; } = "";
    /// <summary>Largest plausible frame size in bytes; 0 when the size check does not apply.</summary>
    public long MaxFrameBytes { get; init; }
    public long ExpectedNumerator { get; init; }
    public long ExpectedDenominator { get; init; }

    public bool Analysed => SkipReason is null && Config is not null;
    /// <summary>True when the first bytes of each frame can be read as a classic AAC raw_data_block (object types 1-4).</summary>
    public bool Peekable => Analysed && Config is { Status: not AscStatus.Unsupported } config && AacTables.HasRawDataBlock(config.BaseObjectType);
    public uint BufferSizeDb => Esds?.BufferSizeDb ?? 0;
}

/// <summary>Turns an mp4a sample entry into an <see cref="AacEpoch"/> and raises the findings that belong to the entry itself.</summary>
internal static class AacEpochReader
{
    private const string DecoderSpecificInfoPath = "esds.es_descriptor.decoder_config.decoder_specific_info";

    public static AacEpoch Read(SampleEntryInfo entry, int index, uint timeScale, IMediaSource source, FindingSink sink, EntityKey subject)
    {
        var epoch = new AacEpoch
        {
            Index = index,
            DescriptionIndex = entry.DescriptionIndex,
            EntryChannels = entry.ChannelCount,
            EntryRate = entry.SampleRate,
            EntryFieldsArePlaceholders = AacConsistency.HasPlaceholderAudioFields(entry)
        };

        var location = AacConfigLocator.Find(entry, source);
        if (location is null)
        {
            sink.Report(AacRules.EsdsMissing, subject, $"Sample entry {entry.DescriptionIndex} (mp4a) has no esds box, so the decoder configuration is missing.", entry.Offset);
            return epoch with { SkipReason = "no-decoder-config" };
        }

        var info = location.Info;
        epoch = epoch with { Location = location.Location, EsdsOffset = location.PayloadOffset, EsdsPayload = location.Payload, Esds = info };
        switch (info.Status)
        {
            case EsdsStatus.UnsupportedVersion:
                return epoch with { SkipReason = "unsupported-esds-version", Note = "The esds box has a version this tool does not read." };
            case EsdsStatus.TooShort:
                sink.Report(AacRules.EsdsInvalid, subject, $"The esds box of sample entry {entry.DescriptionIndex} is {location.Payload.Length} bytes, too short to hold a descriptor.", location.PayloadOffset);
                return epoch with { SkipReason = "no-decoder-config" };
        }

        foreach (var problem in info.Problems)
            sink.Report(AacRules.EsdsInvalid, subject, $"esds of sample entry {entry.DescriptionIndex}: {problem.Message}.", problem.Offset,
                problem.Severe ? Severity.Error : Severity.Warning, problem.FieldPath);
        if (info.HasSevereProblem) return epoch with { SkipReason = "no-decoder-config" };

        var indication = info.ObjectTypeIndication;
        if (indication is AacTables.ObjectTypeMpeg2Audio or AacTables.ObjectTypeMpeg1Audio)
        {
            sink.Report(AacRules.ObjectTypeMp3, subject,
                $"Sample entry {entry.DescriptionIndex} holds MPEG audio (object type 0x{indication:X2}), not AAC; it was not analysed.", location.PayloadOffset);
            return epoch with { SkipReason = "unsupported-codec", Note = $"MPEG-1/2 audio (object type 0x{indication:X2}) is stored in an mp4a entry" };
        }
        if (!info.IsAudioConfig)
        {
            return epoch with
            {
                SkipReason = "unsupported-codec",
                Note = $"The esds names object type 0x{indication:X2} ({AacTables.ObjectTypeIndicationName((byte)Math.Max(0, indication))})"
            };
        }

        var config = info.Config;
        if (!info.HasUsableConfig || config is null)
        {
            if (indication == AacTables.ObjectTypeMpeg4Audio)
            {
                sink.Report(AacRules.EsdsMissing, subject,
                    $"The esds box of sample entry {entry.DescriptionIndex} has no DecoderSpecificInfo, so the AudioSpecificConfig is missing.", location.PayloadOffset);
                return epoch with { SkipReason = "no-decoder-config" };
            }
            config = FromObjectType(indication, entry);
            epoch = epoch with { ConfigFromObjectType = true };
        }
        else
        {
            switch (config.Status)
            {
                case AscStatus.Invalid:
                    sink.Report(AacRules.AscInvalid, subject, $"AudioSpecificConfig of sample entry {entry.DescriptionIndex}: {config.Problem}.", info.DecoderSpecificInfoOffset, fieldPath: DecoderSpecificInfoPath);
                    return epoch with { Config = config, SkipReason = "invalid-decoder-config" };
                case AscStatus.Truncated:
                    if (info.DecoderSpecificInfoComplete)
                        sink.Report(AacRules.AscInvalid, subject, $"AudioSpecificConfig of sample entry {entry.DescriptionIndex}: {config.Problem}.", info.DecoderSpecificInfoOffset, fieldPath: DecoderSpecificInfoPath);
                    return epoch with { Config = config, SkipReason = "invalid-decoder-config" };
                case AscStatus.Unsupported:
                    sink.Report(AacRules.AscUnsupported, subject,
                        $"Sample entry {entry.DescriptionIndex}: {config.Problem}. Only the container-level checks ran.", info.DecoderSpecificInfoOffset, fieldPath: DecoderSpecificInfoPath);
                    break;
                default:
                    if (!AacTables.HasRawDataBlock(config.BaseObjectType))
                        sink.Report(AacRules.AscUnsupported, subject,
                            $"Sample entry {entry.DescriptionIndex}: {AacTables.ObjectTypeName(config.BaseObjectType)} frames are not inspected. Only the container-level checks ran.",
                            info.DecoderSpecificInfoOffset, fieldPath: DecoderSpecificInfoPath);
                    break;
            }
        }

        epoch = epoch with { Config = config };
        if (config.Status != AscStatus.Unsupported) epoch = Judge(epoch, config, entry, timeScale, sink, subject);
        return epoch with { Description = Describe(config) };
    }

    /// <summary>MPEG-2 AAC (object types 0x66-0x68) may omit the AudioSpecificConfig; the profile follows from the object type and the rest from the sample entry.</summary>
    private static AudioSpecificConfig FromObjectType(int indication, SampleEntryInfo entry)
    {
        var objectType = indication switch { AacTables.ObjectTypeMpeg2AacMain => 1, AacTables.ObjectTypeMpeg2AacSsr => 3, _ => 2 };
        var rate = (int)Math.Min(entry.SampleRate, int.MaxValue);
        var rateIndex = AacTables.SamplingRates.IndexOf(rate);
        return new AudioSpecificConfig
        {
            Status = AscStatus.Ok,
            AudioObjectType = objectType,
            BaseObjectType = objectType,
            SamplingFrequencyIndex = rateIndex,
            SamplingFrequency = rate,
            ChannelConfiguration = entry.ChannelCount is >= 1 and <= 7 ? entry.ChannelCount : -1,
            ChannelCount = entry.ChannelCount,
            FrameLength = 1024
        };
    }

    private static AacEpoch Judge(AacEpoch epoch, AudioSpecificConfig config, SampleEntryInfo entry, uint timeScale, FindingSink sink, EntityKey subject)
    {
        if (!epoch.EntryFieldsArePlaceholders && !epoch.ConfigFromObjectType)
        {
            if (AacConsistency.CompareEntry(entry.ChannelCount, entry.SampleRate, config) is { } verdict)
                sink.Report(AacRules.EntryMismatch, subject, $"Sample entry {entry.DescriptionIndex}: {verdict.Message}.", entry.Offset, verdict.Severity);
            if (!AacConsistency.TimescaleRelated(timeScale, entry.SampleRate, config))
                sink.Report(AacRules.TimescaleMismatch, subject,
                    $"The media timescale is {timeScale}, which is neither the core ({config.SamplingFrequency} Hz) nor the output ({config.OutputSamplingFrequency} Hz) sampling rate.", entry.Offset);
        }

        var channels = config.ChannelCount > 0 ? config.ChannelCount : epoch.EntryFieldsArePlaceholders ? 0 : entry.ChannelCount;
        var maxFrame = AacTables.HasRawDataBlock(config.BaseObjectType) && channels > 0 ? (long)channels * AacRules.MaxFrameBytesPerChannel : 0;
        epoch = epoch with { MaxFrameBytes = maxFrame };
        if (AacConsistency.TryExpectedDuration(config, timeScale, out var numerator, out var denominator))
            epoch = epoch with { ExpectedNumerator = numerator, ExpectedDenominator = denominator };
        return epoch;
    }

    private static string Describe(AudioSpecificConfig config)
    {
        var channels = config.OutputChannelCount;
        var text = config.ShortName + " " + AacTables.RateText(config.OutputSamplingFrequency);
        return channels > 0 ? text + " " + AacTables.ChannelsText(channels) : text;
    }
}
