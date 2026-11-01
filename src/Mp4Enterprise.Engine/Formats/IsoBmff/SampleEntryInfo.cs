using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff;

/// <summary>
/// What a box parser needs to know about where it is: the absolute file offset of the first payload byte,
/// the entity the parsed box represents (so findings attach to the right place) and the optional outputs.
/// <see cref="Findings"/> is null when a box is only being re-read to display it (so nothing is counted twice);
/// <see cref="Fields"/> is null during a normal scan.
/// </summary>
internal readonly record struct BoxContext(long PayloadOffset, EntityKey Subject, FindingSink? Findings, FieldRecorder? Fields)
{
    /// <summary>Reports a syntax finding against this box (no-op while re-reading for display).</summary>
    public void Report(RuleInfo rule, string message, long? offset = null, string? fieldPath = null)
    {
        Findings?.Report(rule, Subject, message, offset, fieldPath: fieldPath);
    }
}

/// <summary>A child box found inside a sample entry (avcC, colr, esds, pasp...). Small payloads are copied so codec analyzers need no further I/O.</summary>
internal sealed record ChildBoxInfo(string Type, long Offset, long PayloadOffset, long PayloadLength, byte[]? Payload);

/// <summary>
/// A decoded stsd entry. Width/height apply to visual entries, channel/sample-size/rate to audio entries;
/// <see cref="SampleRate"/> is the integer part of the 16.16 field. <see cref="DescriptionIndex"/> is 1-based as in stsc.
/// </summary>
internal sealed record SampleEntryInfo(int DescriptionIndex, string Type, long Offset, long Size,
    int Width, int Height, int ChannelCount, int SampleSize, uint SampleRate, IReadOnlyList<ChildBoxInfo> Children)
{
    public ChildBoxInfo? Child(string type)
    {
        foreach (var child in Children)
            if (child.Type == type) return child;
        return null;
    }
}
