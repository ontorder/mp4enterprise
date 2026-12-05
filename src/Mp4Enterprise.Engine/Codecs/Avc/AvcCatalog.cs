namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>One distinct usable SPS of the track and where it came from.</summary>
internal sealed record AvcCatalogItem(AvcSps Sps, int Entry, int FirstSample)
{
    /// <summary>The SPS arrived inside the stream rather than in the sample entry.</summary>
    public bool InBand => FirstSample >= 0;

    /// <summary>Field path prefix of the SPS syntax elements as the field viewer shows them.</summary>
    public string PathPrefix => InBand ? "nal.sps." : "avcC.sps.";

    public string Origin => InBand ? $"in-band SPS first seen in sample {FirstSample + 1}" : $"SPS in the avcC of sample entry {Entry}";
}

/// <summary>The distinct usable SPS of a track: those of the sample entries' avcC records, then those that arrived in the stream.</summary>
internal sealed class AvcCatalog
{
    public const int MaxItems = 256;

    private readonly List<AvcCatalogItem> items = [];
    private readonly Dictionary<ulong, int> byHash = [];

    public IReadOnlyList<AvcCatalogItem> Items => items;
    public bool Truncated { get; private set; }
    public AvcSps? First => items.Count > 0 ? items[0].Sps : null;

    public static AvcCatalog Build(IReadOnlyList<AvcEntryState> entries, AvcEpochTable epochs)
    {
        var catalog = new AvcCatalog();
        foreach (var entry in entries)
        {
            if (entry.Config is not { } config) continue;
            foreach (var item in config.SpsList)
                if (item.Sps is { IsUsable: true } sps) catalog.Add(sps, entry.Info.DescriptionIndex, -1);
        }
        for (var i = 0; i < epochs.Count; i++)
        {
            var epoch = epochs[i];
            foreach (var set in epoch.Added)
                if (set.Sps is { IsUsable: true } sps) catalog.Add(sps, epoch.Entry, Math.Max(epoch.FirstSample, 0));
        }
        return catalog;
    }

    private void Add(AvcSps sps, int entry, int firstSample)
    {
        var raw = sps.Raw ?? [];
        var hash = 14695981039346656037UL;
        foreach (var b in raw) hash = (hash ^ b) * 1099511628211UL;
        if (byHash.TryGetValue(hash, out var found) && items[found].Sps.Raw.AsSpan().SequenceEqual(raw)) return;
        if (items.Count >= MaxItems)
        {
            Truncated = true;
            return;
        }
        byHash[hash] = items.Count;
        items.Add(new AvcCatalogItem(sps, entry, firstSample));
    }
}
