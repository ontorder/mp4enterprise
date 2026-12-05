using System.Globalization;
using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine.Codecs.Aac;

/// <summary>
/// The comparisons between an AudioSpecificConfig and what the container says around it (sample entry, media timescale,
/// frame durations). Pure functions, so every tolerance can be tested without building a track.
/// </summary>
internal static class AacConsistency
{
    /// <summary>The first child of a QuickTime sound description version 2 starts this many bytes after the entry (8 header + 28 + 36 extra).</summary>
    public const int QuickTimeV2ChildDistance = 72;

    public readonly record struct Verdict(Severity Severity, string Message);

    /// <summary>
    /// Compares the channel count and sampling rate of a sample entry with the configuration. Differences that implicit
    /// HE-AAC signalling explains (SBR doubles the rate, parametric stereo turns mono into stereo) are returned as Info.
    /// The 16.16 rate field cannot hold 65536 Hz or more, so such rates are compared modulo 65536.
    /// </summary>
    public static Verdict? CompareEntry(int entryChannels, uint entryRate, AudioSpecificConfig config)
    {
        var tolerated = true;
        string? channels = null;
        string? rate = null;

        var configured = config.ChannelCount;
        if (entryChannels > 0 && configured > 0 && entryChannels != configured && entryChannels != config.OutputChannelCount)
        {
            channels = $"{entryChannels} channel(s) in the sample entry, {configured} in the configuration";
            if (!(configured == 1 && entryChannels == 2 && config.BaseObjectType == 2 && config.SbrPresent != false && config.PsPresent != false))
                tolerated = false;
        }

        long core = config.SamplingFrequency;
        long output = config.OutputSamplingFrequency;
        if (entryRate > 0 && core > 0 && !RateMatches(entryRate, core) && !RateMatches(entryRate, output))
        {
            rate = $"{entryRate} Hz in the sample entry, {core} Hz in the configuration" +
                   (output != core ? $" ({output} Hz after SBR)" : "");
            if (!(config.BaseObjectType == 2 && config.SbrPresent != false && RateMatches(entryRate, core * 2)))
                tolerated = false;
        }

        if (channels is null && rate is null) return null;
        var text = channels is not null && rate is not null ? channels + "; " + rate : channels ?? rate!;
        return tolerated
            ? new Verdict(Severity.Info, text + " (the usual result of implicit HE-AAC signalling)")
            : new Verdict(Severity.Warning, text);
    }

    private static bool RateMatches(long entryRate, long configured) =>
        entryRate == configured || (configured >= 65536 && entryRate == (configured & 0xFFFF));

    /// <summary>True when the media timescale is a rate the configuration (or the sample entry) names, so that frame durations come out as whole ticks.</summary>
    public static bool TimescaleRelated(uint timeScale, uint entryRate, AudioSpecificConfig config)
    {
        if (timeScale == 0) return true;
        long core = config.SamplingFrequency;
        if (timeScale == core || timeScale == config.OutputSamplingFrequency || timeScale == entryRate) return true;
        return config.BaseObjectType == 2 && config.SbrPresent != false && timeScale == core * 2;
    }

    /// <summary>
    /// The expected duration of one frame in media ticks as the exact fraction <c>FrameLength * timeScale / coreRate</c>.
    /// Holds for HE-AAC too, where the frame still carries FrameLength samples of the core rate. False when the check does not apply.
    /// </summary>
    public static bool TryExpectedDuration(AudioSpecificConfig config, uint timeScale, out long numerator, out long denominator)
    {
        numerator = 0;
        denominator = 0;
        if (timeScale == 0 || config.FrameLength == 0 || config.SamplingFrequency <= 0) return false;
        if (config.Status == AscStatus.Unsupported || config.BaseObjectType == 39) return false;
        if (config.SbrPresent == true && config.ExtensionSamplingFrequency > 0 && config.ExtensionSamplingFrequency <= config.SamplingFrequency) return false;
        numerator = (long)config.FrameLength * timeScale;
        denominator = config.SamplingFrequency;
        return true;
    }

    /// <summary>True when the duration is within <see cref="AacRules.DurationToleranceTicks"/> of <c>numerator / denominator</c>.</summary>
    public static bool IsRegularDuration(long ticks, long numerator, long denominator) =>
        Math.Abs(ticks * denominator - numerator) <= denominator * AacRules.DurationToleranceTicks;

    public static string DurationText(long numerator, long denominator) =>
        numerator % denominator == 0
            ? (numerator / denominator).ToString(CultureInfo.InvariantCulture)
            : ((double)numerator / denominator).ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>True when the stsd channel count and rate are the fixed placeholders of a QuickTime sound description version 2 and say nothing.</summary>
    public static bool HasPlaceholderAudioFields(Mp4Enterprise.Engine.Formats.IsoBmff.SampleEntryInfo entry)
    {
        long nearest = long.MaxValue;
        foreach (var child in entry.Children)
            nearest = Math.Min(nearest, child.Offset - entry.Offset);
        return nearest >= QuickTimeV2ChildDistance && nearest != long.MaxValue;
    }

    /// <summary>The share of the bit rate the measured data has relative to the stated one, as a factor of at least 1.</summary>
    public static double RateFactor(double measured, double stated)
    {
        if (measured <= 0 || stated <= 0) return double.PositiveInfinity;
        return measured > stated ? measured / stated : stated / measured;
    }
}
