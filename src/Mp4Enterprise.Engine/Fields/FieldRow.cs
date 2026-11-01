using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine.Fields;

/// <summary>
/// One displayed line of a details view. <see cref="Path"/> is a stable, index-free dotted identifier
/// (for example <c>mvhd.timescale</c>) that also keys the explanation in the help catalog and lets a finding
/// point at the field it concerns. <see cref="Offset"/>/<see cref="Length"/> give the exact file bytes the value
/// was read from (-1/0 when the value is derived); bit-packed fields add <see cref="BitStart"/>/<see cref="BitLength"/>
/// measured from the most significant bit of the byte at <see cref="Offset"/>.
/// Rows are produced on demand by re-reading the source and are never stored for a whole file.
/// </summary>
internal sealed record FieldRow(int Depth, string Path, string Name, string Raw, string? Meaning, long Offset, int Length)
{
    public int BitStart { get; init; } = -1;
    public int BitLength { get; init; }
    /// <summary>A heading row that groups the rows after it (a box, a structure or a table entry).</summary>
    public bool IsGroup { get; init; }
    /// <summary>Worst severity of the findings that point at this row (by field path or by byte range); null when none does. Set by the details builder, never by a parser.</summary>
    public Severity? Mark { get; init; }
}

/// <summary>A titled run of rows. For paged tables <see cref="TotalRows"/> is the number of entries in the whole table and <see cref="FirstRow"/> the first entry this window holds.</summary>
internal sealed class FieldSection(string title)
{
    public string Title { get; } = title;
    public List<FieldRow> Rows { get; } = [];
    public long TotalRows { get; internal set; } = -1;
    public long FirstRow { get; internal set; }
}

internal sealed class FieldDocument(string title, IReadOnlyList<FieldSection> sections, bool truncated)
{
    public string Title { get; } = title;
    public IReadOnlyList<FieldSection> Sections { get; } = sections;
    /// <summary>True when the recorder's row cap cut the listing short.</summary>
    public bool Truncated { get; } = truncated;
    public IEnumerable<FieldRow> Rows => Sections.SelectMany(s => s.Rows);
}

/// <summary>Explanation shown for a box, field or finding. <see cref="Id"/> is a box id (<c>box.stco</c>) or a field <see cref="FieldRow.Path"/>.</summary>
internal sealed record HelpEntry(string Id, string Summary, string? Detail = null, string? Source = null);
