using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;

namespace Mp4Enterprise.Engine.Features.ExternalTools;

/// <summary>
/// Rules that rest on what an external tool reported. They say what one named build did with the file; none of them says
/// what the file "is". There is deliberately no rule for a run that reported nothing.
/// </summary>
internal static class ExternalRules
{
    /// <summary>Shown wherever a decode run is presented, and carried in every report that holds one.</summary>
    public const string DecodeCaveat =
        "A decoder run that reports no errors is not proof that the file is undamaged. Decoders conceal some damage, accept other damage " +
        "without a message, and what is recorded here is the behaviour of one build with one set of options. Whether damage was concealed " +
        "is unknown unless the decoder said so.";

    private const string Tool = "FFmpeg tools (observed behaviour of the recorded build)";

    public static readonly RuleInfo ProbeFailed = new("probe.tool-failed", Severity.Warning, FindingBasis.Interop,
        "FFprobe did not finish reading the file",
        "The recorded FFprobe build exited with an error, crashed or stopped making progress while reading this file. A widely used demuxer that cannot read a file is a strong hint that players built on it cannot either. It is not, by itself, a statement about which bytes are wrong.",
        "Read the tool's messages kept with the run, then compare with the structure findings: a missing or cut moov, or damaged sample tables, usually explain it.")
    { Source = new(Tool, "process exit status and stderr") };

    public static readonly RuleInfo ProbeMessages = new("probe.error-messages", Severity.Warning, FindingBasis.Interop,
        "FFprobe reported errors while reading the file",
        "FFprobe ran to the end but logged error-level messages about the container. The messages are the tool's own wording and reflect how this build reads the file.",
        "Read the messages, and look for structure findings at the same place. A message alone does not locate the damage.")
    { Source = new(Tool, "stderr at error level") };

    public static readonly RuleInfo StreamUnassociated = new("probe.stream-unassociated", Severity.Info, FindingBasis.Limitation,
        "An FFprobe stream and a track could not be matched",
        "Streams are matched to tracks by track ID only, and only when exactly one stream and one track carry that ID. Where that fails, the tool's observations for the stream are kept but are not compared with the track, and the track is not decoded.",
        "Check the track IDs (duplicates, zero) in the track headers. The unmatched stream or track is named in the message.");

    public static readonly RuleInfo PacketCount = new("probe.packet-count-mismatch", Severity.Info, FindingBasis.Heuristic,
        "FFprobe delivers a different number of packets than the track has samples",
        "With edit lists ignored, FFprobe normally delivers one packet per sample. A different count means the two readers resolve the sample tables differently, or that FFmpeg regrouped or skipped samples (it packs constant-size audio such as PCM into larger packets). It is a lead, not a defect.",
        "Compare the two counts with the codec: for PCM-like audio a lower packet count is expected. Otherwise look at the sample table and fragment findings of the track.")
    { Source = new(Tool, "ffprobe -show_packets with -ignore_editlist 1") };

    public static readonly RuleInfo PacketLayout = new("probe.packet-layout-mismatch", Severity.Warning, FindingBasis.Interop,
        "FFprobe places packets at other offsets or sizes than the sample tables say",
        "The track has as many samples as FFprobe delivers packets, but at least one packet starts at another offset or has another size than the sample with the same number. Players built on FFmpeg will then read other bytes than the sample tables, as resolved here, describe.",
        "Go to the first differing sample and compare its chunk and size entries. A difference can also come from an ambiguity both readers resolve in their own way; the finding names both values.")
    { Source = new(Tool, "ffprobe packet pos and size") };

    public static readonly RuleInfo DecodeFailed = new("decode.tool-failed", Severity.Warning, FindingBasis.Interop,
        "FFmpeg did not finish decoding",
        "The recorded FFmpeg build exited with an error, crashed or stopped making progress while decoding this track. What it decoded before that point is still reported; everything after it was not decoded.",
        "Read the messages kept with the run. A crash or a stall on a particular file is worth reproducing with the same build and arguments, which the report records.")
    { Source = new(Tool, "process exit status and stderr") };

    public static readonly RuleInfo DecodeErrors = new("decode.error-messages", Severity.Error, FindingBasis.Interop,
        "FFmpeg reported errors while decoding",
        "The decoder logged error-level messages for this track: data it could not decode as coded. The frames it output for that data may be missing, concealed or wrong. In a sampled window that starts inside the stream the messages can also stem from starting there, which is why they are reported as warnings in that case.",
        "The messages are grouped by wording with their counts. Decode the whole track if only windows were sampled, and compare with the bitstream findings of the track to locate the samples.")
    { MinSeverity = Severity.Warning, Source = new(Tool, "stderr at error level, input side") };

    public static readonly RuleInfo DecodeWarnings = new("decode.warning-messages", Severity.Warning, FindingBasis.Interop,
        "FFmpeg reported warnings while decoding",
        "The decoder logged warning-level messages for this track. Warnings range from harmless notes about unusual streams to signs of damage; the wording decides.",
        "Read the grouped messages. Treat them as leads to examine, not as a list of defects.")
    { Source = new(Tool, "stderr at warning level, input side") };

    public static readonly RuleInfo Concealment = new("decode.concealment-reported", Severity.Warning, FindingBasis.Interop,
        "FFmpeg said it concealed damage or output corrupt frames",
        "The decoder reported that it hid damaged picture areas or marked decoded frames as corrupt. The output looks complete but part of it is invented by the decoder. Decoders do not always say when they conceal, so the absence of this finding does not mean nothing was concealed.",
        "Use the message counts as a lower bound of the affected pictures. The affected pictures are not identified by this check.")
    { Source = new(Tool, "decoder log (error concealment, corrupt frame flag)") };

    public static IReadOnlyList<RuleInfo> All { get; } =
        [ProbeFailed, ProbeMessages, StreamUnassociated, PacketCount, PacketLayout, DecodeFailed, DecodeErrors, DecodeWarnings, Concealment];
}
