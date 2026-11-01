using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Details;

/// <summary>The page of one finding: what was found and where, the evidence behind it, and what the rule that raised it means and how to check it by hand.</summary>
internal static class FindingPage
{
    public static DetailsPage Build(DetailsContext context, long position)
    {
        var snapshot = context.Snapshot;
        var listed = snapshot.Listed;
        if (position < 0 || position >= listed.Count)
            return DetailsBuilder.Unknown(EntityKey.FindingRow(position), "This finding is not in the analysed file.");

        var finding = listed[(int)position];
        var rule = context.Rules.Find(finding.RuleId);
        var recorder = context.NewRecorder(finding.RuleId);

        recorder.Section("Finding");
        recorder.Field("finding.message", "Message", PageText.Safe(finding.Message));
        recorder.Mark(finding.Severity);
        recorder.Field("finding.severity", "Severity", finding.Severity.ToString(), SeverityMeaning(finding.Severity));
        recorder.Field("finding.basis", "Basis", finding.Basis.ToString(), BasisMeaning(finding.Basis));
        recorder.Field("finding.rule", "Rule", finding.RuleId, rule?.Title);
        recorder.Field("finding.subject", "About", SubjectText(snapshot, finding.Subject));
        if (finding.Offset is { } offset)
            recorder.Field("finding.offset", "File offset", Fmt.Dec(offset), Fmt.Hex((ulong)Math.Max(0, offset)));
        if (finding.FieldPath is { Length: > 0 } path) recorder.Field("finding.field", "Field", PageText.Safe(path), "the field the details of the box or sample show with this mark");
        recorder.Field("finding.count", "Occurrences", Fmt.Dec(finding.Count), finding.Count > 1
            ? "this entry summarises the occurrences that were not kept one by one; their number is exact"
            : "this occurrence was kept on its own");

        if (finding.Evidence is { Count: > 0 } evidence)
        {
            recorder.Section("Evidence");
            foreach (var item in evidence) recorder.Field("finding.evidence", PageText.Safe(item.Name), PageText.Safe(item.Value));
        }

        RecordRule(recorder, finding, rule);
        return new DetailsPage(EntityKey.FindingRow(position), PageText.Safe(finding.Message), $"{finding.RuleId} - {finding.Severity}", recorder.Complete())
        {
            Subject = finding.Subject
        };
    }

    private static void RecordRule(FieldRecorder recorder, Finding finding, RuleInfo? rule)
    {
        recorder.Section("About this rule");
        if (rule is null)
        {
            recorder.Note($"The rule '{PageText.Safe(finding.RuleId)}' is not in the rule catalog of this version, so no explanation is available.");
            return;
        }

        recorder.Field("rule.explanation", "What it means", "", rule.Explanation);
        recorder.Field("rule.check", "What to check", "", rule.WhatToCheck);
        if (rule.Source is { } source) recorder.Field("rule.source", "Source", source.Standard, source.Where);
        recorder.Field("rule.severity", "Severity", rule.LowestSeverity == rule.HighestSeverity ? rule.DefaultSeverity.ToString()
            : $"{rule.DefaultSeverity} (from {rule.LowestSeverity} to {rule.HighestSeverity})",
            "the rule can lower or raise its severity with the evidence, within this range");
        foreach (var parameter in rule.Parameters) recorder.Field("rule.parameter", parameter.Name, parameter.Value, parameter.Meaning);
        recorder.Field("rule.revision", "Revision", Fmt.Dec(rule.Revision), "changes when the wording or the logic of the rule changes, so a saved report can be tied to the rule as it was");
    }

    internal static string SeverityMeaning(Severity severity) => severity switch
    {
        Severity.Error => "the file breaks a requirement, or a player is likely to fail on it",
        Severity.Warning => "unusual or inconsistent; players may cope, but the file is worth a look",
        _ => "worth knowing; nothing is wrong by itself"
    };

    internal static string BasisMeaning(FindingBasis basis) => basis switch
    {
        FindingBasis.Spec => "a requirement of the specification",
        FindingBasis.Interop => "players or demuxers are known to reject or mishandle this",
        FindingBasis.Heuristic => "an experience-based suspicion; never proof of corruption",
        _ => "something the tool could not look at; a statement about coverage, not a defect in the file"
    };

    /// <summary>Says in words what a subject key points at.</summary>
    internal static string SubjectText(MediaSnapshot snapshot, EntityKey subject)
    {
        var track = subject.TrackOrdinal;
        return subject.Kind switch
        {
            EntityKind.File => "the file",
            EntityKind.Box => subject.A >= 0 && subject.A < snapshot.Tree.Count
                ? $"the {PageText.Safe(snapshot.Tree[(int)subject.A].Type)} box at offset {Fmt.Dec(snapshot.Tree[(int)subject.A].Offset)}"
                : "a box",
            EntityKind.Track => $"track {Fmt.Dec(track)}",
            EntityKind.Second => $"track {Fmt.Dec(track)}, second {Fmt.Dec(subject.B)}",
            EntityKind.Gop => $"track {Fmt.Dec(track)}, group of pictures {Fmt.Dec(subject.B)}",
            EntityKind.Chunk => $"track {Fmt.Dec(track)}, chunk {Fmt.Dec(subject.B)}",
            EntityKind.Sample => $"track {Fmt.Dec(track)}, sample {Fmt.Dec(subject.B)}",
            EntityKind.Gap => $"file offset {Fmt.Dec(subject.A)}",
            _ => "a finding"
        };
    }
}
