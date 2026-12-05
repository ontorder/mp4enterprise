using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;

namespace Mp4Enterprise.Engine.Codecs.Aac;

/// <summary>Rules of the AAC analyzer. The thresholds are constants here so that the rule text, its parameters and the analyzer cannot drift apart.</summary>
internal static class AacRules
{
    /// <summary>AAC encoders keep one frame below 6144 bits per channel (FFmpeg's encoder enforces exactly this).</summary>
    public const int MaxFrameBytesPerChannel = 768;
    /// <summary>A frame needs at least an element header and an end marker.</summary>
    public const int MinFrameBytes = 2;
    public const int BitrateFactor = 3;
    public const int BitrateMinSamples = 10;
    public const int DurationToleranceTicks = 1;

    public static readonly RuleInfo EsdsMissing = new("aac.esds-missing", Severity.Error, FindingBasis.Spec,
        "AAC track has no decoder configuration",
        "An mp4a sample entry carries an esds box that holds the AudioSpecificConfig: a few bytes that tell the decoder the profile, sampling rate and channel layout. Without them a player cannot start its AAC decoder, so the track is silent or the file is rejected.",
        "Re-mux the file with a tool that writes the esds box (FFmpeg, MP4Box and Bento4 do) and check whether the audio was copied from a stream that lacked its configuration.");

    public static readonly RuleInfo EsdsInvalid = new("aac.esds-invalid", Severity.Error, FindingBasis.Spec,
        "AAC descriptor chain is damaged",
        "The esds box wraps the decoder configuration in nested descriptors, each with a tag and a length. Here a tag or a length is wrong, for example a descriptor that is cut short or runs past the one that holds it. A strict reader cannot find the configuration; a tolerant one may guess it. Lengths written in the padded form 80 80 80 25 are normal and are not reported.",
        "Re-mux the file with another tool. If only a warning is shown, the configuration was still readable and most players will cope.")
    { MinSeverity = Severity.Warning };

    public static readonly RuleInfo AscInvalid = new("aac.asc-invalid", Severity.Error, FindingBasis.Spec,
        "AAC audio configuration is invalid",
        "The AudioSpecificConfig inside the esds box holds a value that the AAC standard reserves or ends too early: an unknown audio object type, a sampling-rate index of 13 or 14, a reserved channel layout or a program configuration that is cut short. Decoders reject such a stream or play it with the wrong rate or channels.",
        "Compare with the encoder settings and re-mux. The channel count and sample rate in the stsd entry hint at what the configuration should say.");

    public static readonly RuleInfo AscUnsupported = new("aac.asc-unsupported", Severity.Info, FindingBasis.Limitation,
        "AAC variant is read but not analysed in depth",
        "The configuration names an audio object type (for example USAC/xHE-AAC, ER AAC ELD, CELP or ALS) whose frames this tool does not inspect. Only the container-level checks (sample sizes, timing) ran; the audio frames themselves were not examined.",
        "Use a decoder or analyzer made for this audio format if the stream itself needs to be verified.");

    public static readonly RuleInfo ObjectTypeMp3 = new("aac.object-type-mp3", Severity.Info, FindingBasis.Limitation,
        "MPEG-1/2 audio stored in an mp4a entry",
        "The esds box says the stream is MPEG-1 or MPEG-2 audio (MP3, object type 0x69 or 0x6B), not AAC. Many players handle it, but the AAC checks do not apply and the frames were not examined.",
        "Nothing to fix. Use a tool that understands MPEG audio frames for a full check.");

    public static readonly RuleInfo EntryMismatch = new("aac.entry-mismatch", Severity.Warning, FindingBasis.Interop,
        "Sample entry disagrees with the AAC configuration",
        "The channel count or sampling rate in the stsd sample entry differs from the AudioSpecificConfig. Players trust different copies (FFmpeg follows the configuration, others the sample entry), so the audio may play with the wrong channels or speed. A difference that is the normal result of implicit HE-AAC signalling (SBR doubles the rate, parametric stereo doubles the channels) is shown as information only.",
        "Re-mux with a tool that writes both consistently; for HE-AAC prefer explicit signalling in the configuration.")
    { MinSeverity = Severity.Info };

    public static readonly RuleInfo TimescaleMismatch = new("aac.timescale-mismatch", Severity.Info, FindingBasis.Heuristic,
        "Audio timescale is unrelated to the sampling rate",
        "Audio tracks normally count time in units of 1/sampling-rate seconds, so one AAC frame lasts 1024 units. This track uses a media timescale that equals neither the core nor the output sampling rate. Players cope, but frame durations are then not whole numbers and editors may round them.",
        "Informational. Re-mux with the timescale set to the sampling rate if you need sample-accurate edits.");

    public static readonly RuleInfo FrameDurationUnexpected = new("aac.frame-duration-unexpected", Severity.Info, FindingBasis.Heuristic,
        "AAC frame duration is not the usual length",
        "Every AAC frame covers 1024 samples (960 in some variants), so its duration in the stts table is the same for all frames, apart from the last one, which encoders often shorten. A frame with another duration means a gap or overlap in the audio, or a wrong timescale.",
        "Check the stts table and the media timescale; irregular frame durations can cause audio drift or clicks.")
    {
        Parameters = [new RuleParameter("tolerance", $"{DurationToleranceTicks} tick", "A frame duration this close to the expected one counts as regular (rounding).")]
    };

    public static readonly RuleInfo SampleTooLarge = new("aac.sample-too-large", Severity.Info, FindingBasis.Heuristic,
        "AAC frame larger than encoders produce",
        "AAC encoders keep one frame below 6144 bits (768 bytes) per channel. A sample far above that usually means the sample size table (stsz) is wrong or the data is not AAC.",
        "Compare the sample sizes with their neighbours and with the audio bit rate, then re-mux the file.")
    {
        Parameters = [new RuleParameter("max-bytes-per-channel", $"{MaxFrameBytesPerChannel}", "Largest frame size per core channel that is not reported.")]
    };

    public static readonly RuleInfo SampleEmpty = new("aac.sample-empty", Severity.Info, FindingBasis.Heuristic,
        "AAC frame is empty",
        "A real AAC frame holds at least an element header and an end marker, a few bytes. A sample of 0 or 1 byte cannot carry audio; decoders skip it or raise an error, and some encoders write such placeholders for silence.",
        "Informational. If the audio has gaps or clicks, look at where these samples are.")
    {
        Parameters = [new RuleParameter("min-bytes", $"{MinFrameBytes}", "Samples smaller than this are reported.")]
    };

    public static readonly RuleInfo BufferSizeExceeded = new("aac.buffer-size-exceeded", Severity.Info, FindingBasis.Heuristic,
        "AAC frame is larger than the stated buffer size",
        "The esds box states the decoder buffer size (bufferSizeDB) the stream needs, and some samples are larger than that, so the figure is wrong. Hardware decoders and streaming servers use it to size their buffers; a value of 0 means 'not stated' and is never reported.",
        "Informational. Re-mux with a tool that derives bufferSizeDB from the largest frame, or ignore it when playback is fine.");

    public static readonly RuleInfo BitrateMismatch = new("aac.bitrate-mismatch", Severity.Info, FindingBasis.Heuristic,
        "Stated AAC bit rate does not match the data",
        "The esds box states an average (or maximum) bit rate, but the rate measured from the sample sizes and durations differs from it by more than a factor of three. Players and servers use the stated rate to plan bandwidth and buffers.",
        "Informational. Re-mux with a tool that writes the real bit rate, and check that the sample sizes and timing are right.")
    {
        Parameters =
        [
            new RuleParameter("factor", $"{BitrateFactor}x", "Reported when the stated and the measured rate differ by more than this factor."),
            new RuleParameter("min-samples", $"{BitrateMinSamples}", "Tracks with fewer samples are not judged.")
        ]
    };

    public static IReadOnlyList<RuleInfo> All { get; } =
    [
        EsdsMissing, EsdsInvalid, AscInvalid, AscUnsupported, ObjectTypeMp3, EntryMismatch, TimescaleMismatch,
        FrameDurationUnexpected, SampleTooLarge, SampleEmpty, BufferSizeExceeded, BitrateMismatch
    ];
}
