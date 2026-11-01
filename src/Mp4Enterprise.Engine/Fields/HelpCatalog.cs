namespace Mp4Enterprise.Engine.Fields;

/// <summary>
/// Every explanation the tool can show next to a box or a field, found by a stable id: <c>box.&lt;type&gt;</c> for a box
/// and the dotted field path (<c>mvhd.timescale</c>) for a field. The wording lives here and nowhere else: a row carries only
/// its path, the details pane asks the catalog, and a report names the same ids.
/// </summary>
internal sealed class HelpCatalog
{
    private readonly Dictionary<string, HelpEntry> byId;

    public HelpCatalog(IEnumerable<HelpEntry> entries)
    {
        byId = new Dictionary<string, HelpEntry>(StringComparer.Ordinal);
        foreach (var entry in entries)
            if (!byId.TryAdd(entry.Id, entry)) throw new ArgumentException($"Help id '{entry.Id}' is declared twice.", nameof(entries));
    }

    public int Count => byId.Count;
    public IEnumerable<HelpEntry> All => byId.Values;

    public HelpEntry? Find(string id) => byId.GetValueOrDefault(id);

    public HelpEntry? ForBox(string type) => Find("box." + type);

    /// <summary>
    /// The explanation for a field row. The exact path wins; otherwise the nearest enclosing structure is used (so the nine
    /// elements of a matrix share one entry); otherwise the field name without its box prefix (<c>version</c>, <c>flags</c>),
    /// which many boxes share; as a last resort the explanation of the box the path starts in, which is what the row of a
    /// group (the header of a table, one entry of it) shows.
    /// </summary>
    public HelpEntry? Resolve(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (byId.TryGetValue(path, out var exact)) return exact;
        var segments = path.Split('.');
        for (var keep = segments.Length - 1; keep >= 1; keep--)
            if (byId.TryGetValue(string.Join('.', segments, 0, keep), out var outer)) return outer;
        for (var drop = 1; drop < segments.Length; drop++)
            if (byId.TryGetValue(string.Join('.', segments, drop, segments.Length - drop), out var generic)) return generic;
        return ForBox(segments[0]);
    }
}
