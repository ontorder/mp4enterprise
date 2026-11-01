using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine.Assessment;

internal sealed record EvidenceItem(string Name, string Value);

/// <summary>
/// One observation about the media. <see cref="Subject"/> says what it is about (file, box, track, sample...);
/// <see cref="Count"/> is greater than one for an aggregated summary of many occurrences of one rule.
/// <see cref="FieldPath"/> optionally names the field concerned (the same index-free path the field rows use),
/// so a details view can highlight the field without the parser having to know about findings.
/// </summary>
internal sealed record Finding(string RuleId, Severity Severity, FindingBasis Basis, string Message, EntityKey Subject)
{
    public long? Offset { get; init; }
    public long Count { get; init; } = 1;
    public string? FieldPath { get; init; }
    public IReadOnlyList<EvidenceItem>? Evidence { get; init; }
}
