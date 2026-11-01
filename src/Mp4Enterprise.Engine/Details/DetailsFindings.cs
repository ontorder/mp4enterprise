using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Details;

/// <summary>The findings that concern one page: what to list next to it, and the underlying findings that put marks on its rows.</summary>
internal sealed record RelatedFindings(IReadOnlyList<RelatedFinding> Items, long Omitted, IReadOnlyList<Finding> Findings)
{
    public static RelatedFindings None { get; } = new([], 0, []);
}

/// <summary>Picks the findings that belong on a page and marks the rows they point at.</summary>
internal static class DetailsFindings
{
    /// <summary>Most findings listed on one page; the rest are only counted, because the findings view lists them all.</summary>
    public const int MaxListed = 100;

    /// <summary>Walks the snapshot's ordered findings (worst first), so the list on a page reads the same way as the findings view and every key is that view's key.</summary>
    public static RelatedFindings Collect(MediaSnapshot snapshot, Func<Finding, bool> concerns)
    {
        List<RelatedFinding> items = [];
        List<Finding> findings = [];
        long omitted = 0;
        var listed = snapshot.Listed;
        for (var i = 0; i < listed.Count; i++)
        {
            var finding = listed[i];
            if (!concerns(finding)) continue;
            if (items.Count >= MaxListed)
            {
                omitted++;
                continue;
            }
            items.Add(new RelatedFinding(EntityKey.FindingRow(i), finding.Severity, finding.Basis, finding.RuleId, finding.Message, finding.Count));
            findings.Add(finding);
        }
        return new RelatedFindings(items, omitted, findings);
    }

    /// <summary>
    /// Puts the worst severity of the findings on each row they point at. A finding that names a field path marks the rows of
    /// that field and of everything inside it; one that only has a file offset marks the rows whose bytes contain it.
    /// </summary>
    public static void Mark(FieldDocument document, IReadOnlyList<Finding> findings)
    {
        if (findings.Count == 0) return;
        foreach (var section in document.Sections)
        {
            for (var i = 0; i < section.Rows.Count; i++)
            {
                var row = section.Rows[i];
                Severity? worst = null;
                foreach (var finding in findings)
                    if (Points(finding, row) && (worst is null || finding.Severity > worst)) worst = finding.Severity;
                if (worst is not null) section.Rows[i] = row with { Mark = worst };
            }
        }
    }

    private static bool Points(Finding finding, FieldRow row)
    {
        if (finding.FieldPath is { Length: > 0 } path)
            return row.Path.Length > 0 && (row.Path == path || row.Path.StartsWith(path + ".", StringComparison.Ordinal));
        return finding.Offset is { } offset && row.Offset >= 0 && row.Length > 0 && offset >= row.Offset && offset < row.Offset + row.Length;
    }
}
