using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine.Fields;

/// <summary>
/// Collects the rows of a details view while a parser runs. Parsers take an optional recorder: when null they
/// only extract values (cheap, used during a scan); when present the same code path also records every field it
/// reads, so there is never a second "describer" walk that could disagree with the parser.
/// The recorder composes each row's <see cref="FieldRow.Path"/> from the groups entered so far and caps the
/// number of rows so that a hostile or huge structure cannot exhaust memory.
/// </summary>
internal sealed class FieldRecorder
{
    private readonly string title;
    private readonly int maxRows;
    private readonly List<FieldSection> sections = [];
    private readonly List<string> path = [];
    private FieldSection? current;
    private int rows;

    public FieldRecorder(string title, int maxRows = 5_000)
    {
        this.title = title;
        this.maxRows = maxRows;
    }

    public bool IsFull { get; private set; }
    public int Depth => path.Count;

    public void Section(string sectionTitle)
    {
        current = new FieldSection(sectionTitle);
        sections.Add(current);
        path.Clear();
    }

    /// <summary>Marks the current section as a window onto a larger table.</summary>
    public void Table(long totalRows, long firstRow)
    {
        var section = Current();
        section.TotalRows = totalRows;
        section.FirstRow = firstRow;
    }

    public void Enter(string id, string name, long offset = -1, int length = 0, string raw = "", string? meaning = null)
    {
        Add(id, name, raw, meaning, offset, length, -1, 0, isGroup: true);
        path.Add(id);
    }

    public void Leave()
    {
        if (path.Count > 0) path.RemoveAt(path.Count - 1);
    }

    public void Field(string id, string name, string raw, string? meaning = null, long offset = -1, int length = 0,
        int bitStart = -1, int bitLength = 0) =>
        Add(id, name, raw, meaning, offset, length, bitStart, bitLength, isGroup: false);

    public void Number(string id, string name, ulong value, long offset, int length, string? meaning = null) =>
        Add(id, name, Fmt.Dec(value), meaning, offset, length, -1, 0, isGroup: false);

    public void Signed(string id, string name, long value, long offset, int length, string? meaning = null) =>
        Add(id, name, Fmt.Dec(value), meaning, offset, length, -1, 0, isGroup: false);

    /// <summary>A bit-packed field. <paramref name="offset"/> is the byte holding the first bit.</summary>
    public void Bits(string id, string name, ulong value, long offset, int bitStart, int bitLength, string? meaning = null) =>
        Add(id, name, Fmt.Dec(value), meaning, offset, (bitStart + bitLength + 7) / 8, bitStart, bitLength, isGroup: false);

    /// <summary>A free-text line without a field behind it (for example "entries after 200 are not shown").</summary>
    public void Note(string text) => Add("", text, "", null, -1, 0, -1, 0, isGroup: false);

    /// <summary>Puts a severity mark on the row added last; when it already has one, the worse of the two stays.</summary>
    public void Mark(Severity severity)
    {
        if (current is null || current.Rows.Count == 0) return;
        var last = current.Rows.Count - 1;
        var row = current.Rows[last];
        if (row.Mark is { } existing && existing >= severity) return;
        current.Rows[last] = row with { Mark = severity };
    }

    public FieldDocument Complete()
    {
        if (current is null && sections.Count == 0) Section(title);
        return new FieldDocument(title, sections, IsFull);
    }

    private FieldSection Current()
    {
        if (current is null) Section(title);
        return current!;
    }

    private void Add(string id, string name, string raw, string? meaning, long offset, int length, int bitStart, int bitLength, bool isGroup)
    {
        if (IsFull) return;
        if (rows >= maxRows)
        {
            IsFull = true;
            Current().Rows.Add(new FieldRow(path.Count, "", "(further rows not shown: row limit reached)", "", null, -1, 0));
            return;
        }
        var fullPath = id.Length == 0 ? "" : path.Count == 0 ? id : string.Join('.', path) + "." + id;
        Current().Rows.Add(new FieldRow(path.Count, fullPath, name, raw, meaning, offset, length)
        {
            BitStart = bitStart,
            BitLength = bitLength,
            IsGroup = isGroup
        });
        rows++;
    }
}
