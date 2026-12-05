using System.Globalization;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Codecs.Aac;

/// <summary>The observations of one track that the facts panel quotes: the sample bytes and ticks of the primary entry.</summary>
internal readonly record struct AacMeasure(long Samples, long Bytes, long Ticks);

/// <summary>Builds the facts shown for an AAC track. Pure: the same epochs and measurements always give the same list.</summary>
internal static class AacFacts
{
    public const string AacGroup = "AAC";
    public const string AudioGroup = "Audio";

    public static IReadOnlyList<AnalysisFact> Build(IReadOnlyList<AacEpoch> epochs, uint timeScale, AacMeasure measure, long? firstEditMediaTime)
    {
        var facts = new List<AnalysisFact>();
        if (epochs.Count == 0) return facts;
        var primary = Primary(epochs);
        var config = primary.Config;
        var info = primary.Esds;
        var group = config is not null || info is { IsAudioConfig: true } ? AacGroup : AudioGroup;

        var readable = config is not null && config.Status is not (AscStatus.Invalid or AscStatus.Truncated);

        if (readable) AddConfiguration(facts, group, primary, config!, timeScale, firstEditMediaTime);
        else facts.Add(new AnalysisFact(group, "Audio configuration", UnreadableText(primary, config), ReasonText(primary.SkipReason)));
        if (info is not null) AddDescriptors(facts, group, primary, info, timeScale, measure);
        if (epochs.Count > 1)
        {
            var names = epochs.Select(e => e.Description.Length > 0 ? e.Description : "not analysed");
            facts.Add(new AnalysisFact(group, "Sample entries", epochs.Count.ToString(CultureInfo.InvariantCulture) + " mp4a entries", string.Join(" / ", names)));
        }
        return facts;
    }

    public static AacEpoch Primary(IReadOnlyList<AacEpoch> epochs)
    {
        foreach (var epoch in epochs)
            if (epoch.Analysed) return epoch;
        foreach (var epoch in epochs)
            if (epoch.Config is not null) return epoch;
        foreach (var epoch in epochs)
            if (epoch.Esds is not null) return epoch;
        return epochs[0];
    }

    private static string UnreadableText(AacEpoch epoch, AudioSpecificConfig? config)
    {
        if (epoch.Note.Length > 0) return epoch.Note;
        return config is { Problem: { Length: > 0 } problem } ? "invalid: " + problem : "missing or unreadable";
    }

    public static string ReasonText(string? reason) => reason switch
    {
        "no-decoder-config" => "the sample entry has no usable esds box",
        "invalid-decoder-config" => "the AudioSpecificConfig is invalid",
        "unsupported-codec" => "the esds names a codec other than AAC",
        "unsupported-esds-version" => "the esds box has a version this tool does not read",
        _ => ""
    };

    private static void AddConfiguration(List<AnalysisFact> facts, string group, AacEpoch epoch, AudioSpecificConfig config, uint timeScale, long? firstEditMediaTime)
    {
        var core = config.SamplingFrequency;
        var output = config.OutputSamplingFrequency;

        string profileMeaning;
        if (epoch.ConfigFromObjectType) profileMeaning = "taken from the esds object type; the esds holds no AudioSpecificConfig";
        else if (config.AudioObjectType != config.BaseObjectType) profileMeaning = $"audio object type {config.AudioObjectType} wrapping core type {config.BaseObjectType} ({AacTables.ObjectTypeName(config.BaseObjectType)})";
        else profileMeaning = $"audio object type {config.AudioObjectType}";
        facts.Add(new AnalysisFact(group, "Profile", config.ProfileName, profileMeaning));

        if (output > 0)
            facts.Add(new AnalysisFact(group, "Sampling rate", AacTables.RateText(output),
                output != core ? $"the core coder runs at {AacTables.RateText(core)}; SBR doubles the output to {AacTables.RateText(output)}" : null));

        var layout = AacTables.ChannelLayoutName(config.ChannelConfiguration);
        string? channelMeaning = config.HasProgramConfig ? "the layout comes from a program config element" : layout.Length > 0 ? layout : null;
        if (config.PsPresent == true && config.ChannelCount == 1) channelMeaning = "a mono core with parametric stereo";
        facts.Add(new AnalysisFact(group, "Channels", AacTables.ChannelsText(config.OutputChannelCount), channelMeaning));

        if (config.FrameLength > 0 && core > 0)
        {
            var milliseconds = config.FrameLength * 1000.0 / core;
            facts.Add(new AnalysisFact(group, "Frame length", $"{config.FrameLength} samples", milliseconds.ToString("0.##", CultureInfo.InvariantCulture) + " ms at " + AacTables.RateText(core)));
        }

        if (AacTables.HasGaSpecificConfig(config.BaseObjectType) || config.Signalling != AacExtensionSignalling.None)
            facts.Add(new AnalysisFact(group, "SBR / PS signalling", config.SignallingText));

        if (timeScale > 0 && core > 0)
            facts.Add(new AnalysisFact(group, "Media timescale", timeScale.ToString(CultureInfo.InvariantCulture), TimescaleMeaning(timeScale, epoch, config)));

        if (firstEditMediaTime is > 0 && timeScale > 0 && output > 0)
        {
            var samples = Math.Round((double)firstEditMediaTime.Value * output / timeScale);
            var milliseconds = firstEditMediaTime.Value * 1000.0 / timeScale;
            facts.Add(new AnalysisFact(group, "Encoder delay", samples.ToString("0", CultureInfo.InvariantCulture) + " samples (" + milliseconds.ToString("0.#", CultureInfo.InvariantCulture) + " ms)",
                "from the media_time of the first edit; players skip this many samples at the start (encoder priming)"));
        }
    }

    private static string TimescaleMeaning(uint timeScale, AacEpoch epoch, AudioSpecificConfig config)
    {
        if (timeScale == config.SamplingFrequency) return "equals the sampling rate, so one frame lasts " + config.FrameLength + " ticks";
        if (timeScale == config.OutputSamplingFrequency) return "equals the SBR output rate";
        if (AacConsistency.TimescaleRelated(timeScale, epoch.EntryRate, config)) return "related to the sampling rate of the sample entry or to twice the core rate";
        return "not a sampling rate of this stream";
    }

    private static void AddDescriptors(List<AnalysisFact> facts, string group, AacEpoch epoch, AacEsdsInfo info, uint timeScale, AacMeasure measure)
    {
        if (epoch.Location.Length > 0)
            facts.Add(new AnalysisFact(group, "Decoder configuration", epoch.Location,
                epoch.Location == AacConfigLocator.WaveLocation ? "inside the QuickTime wave atom of the sample entry" : "a direct child of the sample entry"));
        if (info.ObjectTypeIndication >= 0)
            facts.Add(new AnalysisFact(group, "Object type indication", "0x" + info.ObjectTypeIndication.ToString("X2", CultureInfo.InvariantCulture),
                AacTables.ObjectTypeIndicationName((byte)info.ObjectTypeIndication)));
        if (!info.IsAudioConfig) return;

        if (info.AvgBitrate > 0 || info.MaxBitrate > 0)
            facts.Add(new AnalysisFact(group, "Bit rate (esds)", info.AvgBitrate > 0 ? AacTables.BitRateText(info.AvgBitrate) : "average not stated",
                info.MaxBitrate > 0 ? "maximum " + AacTables.BitRateText(info.MaxBitrate) : null));
        else
            facts.Add(new AnalysisFact(group, "Bit rate (esds)", "not stated", "average and maximum bit rate are 0"));

        if (measure.Samples > 0 && measure.Ticks > 0 && timeScale > 0)
            facts.Add(new AnalysisFact(group, "Bit rate (measured)", AacTables.BitRateText(measure.Bytes * 8.0 * timeScale / measure.Ticks), "from the sample sizes and durations"));

        facts.Add(new AnalysisFact(group, "Buffer size (esds)", info.BufferSizeDb > 0 ? info.BufferSizeDb.ToString(CultureInfo.InvariantCulture) + " bytes" : "not stated",
            info.BufferSizeDb > 0 ? null : "bufferSizeDB is 0"));

        if (info.DecoderSpecificInfo.Length > 0)
            facts.Add(new AnalysisFact(group, "AudioSpecificConfig", Fmt.Bytes(info.DecoderSpecificInfo, 16), info.DecoderSpecificInfoLength + " bytes"));
    }
}
