using Mp4Enterprise.Engine.Common;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>A parameter set NAL unit (header byte included) that arrived inside a sample, with the file offset of its header byte and, for an SPS, its parse.</summary>
internal sealed record AvcStoredSet(byte[] Raw, long Offset, AvcSps? Sps = null)
{
    public bool IsSps => Raw.Length > 0 && AvcNal.TypeOf(Raw[0]) == AvcNal.Sps;
}

/// <summary>
/// One generation of parameter sets: the sets of a sample entry's avcC (a root epoch, <see cref="Parent"/> = -1) or the sets of an
/// earlier epoch plus the ones that arrived in-band since. Samples refer to an epoch by number.
/// </summary>
internal sealed class AvcEpoch
{
    public int Parent { get; init; } = -1;
    /// <summary>1-based description index of the sample entry the chain starts from.</summary>
    public ushort Entry { get; init; }
    public List<AvcStoredSet> Added { get; } = [];
    /// <summary>The SPS in force first in this epoch (the one added here, else the one inherited).</summary>
    public AvcSps? Sps { get; set; }
    /// <summary>First sample (0-based) that used this epoch, or -1.</summary>
    public int FirstSample { get; set; } = -1;
}

/// <summary>
/// The parameter-set generations of one track. A generation that cannot be created is never replaced by an existing one: the
/// table says why it could not (<see cref="Full"/>, <see cref="Refused"/>) and the caller stops recording.
/// </summary>
/// <param name="budget">Charged for every generation that is kept.</param>
/// <param name="maxEpochs">How many generations the table holds; tests lower it to reach the limit with a few samples.</param>
internal sealed class AvcEpochTable(AnalysisBudget budget, int maxEpochs = AvcEpochTable.MaxEpochs)
{
    /// <summary>A sample refers to its generation with 16 bits.</summary>
    public const int MaxEpochs = ushort.MaxValue;
    /// <summary>Returned instead of a generation number: the table holds as many generations as it can.</summary>
    public const int Full = -1;
    /// <summary>Returned instead of a generation number: the state budget refused the memory for the generation.</summary>
    public const int Refused = -2;

    private readonly int limit = Math.Clamp(maxEpochs, 1, MaxEpochs);
    private readonly List<AvcEpoch> epochs = [];
    private readonly Dictionary<(int Parent, ulong Hash), int> derived = [];

    public int Count => epochs.Count;
    /// <summary>How many generations the table can hold.</summary>
    public int Limit => limit;
    public AvcEpoch this[int index] => epochs[index];

    /// <returns>The number of the new root generation, or <see cref="Full"/> or <see cref="Refused"/> (both negative) when none was created.</returns>
    public int AddRoot(ushort entry, AvcSps? sps)
    {
        if (epochs.Count >= limit) return Full;
        if (!budget.TryReserveState(256)) return Refused;
        epochs.Add(new AvcEpoch { Entry = entry, Sps = sps });
        return epochs.Count - 1;
    }

    /// <summary>The epoch that follows <paramref name="parent"/> once <paramref name="sets"/> have arrived; an equal earlier derivation is reused.</summary>
    /// <returns>The generation number, or <see cref="Full"/> or <see cref="Refused"/> (both negative) when a new one was needed and not created.</returns>
    public int Derive(int parent, IReadOnlyList<AvcStoredSet> sets, AvcSps? newSps)
    {
        var hash = Hash(sets);
        if (derived.TryGetValue((parent, hash), out var found) && Same(epochs[found].Added, sets)) return found;

        if (epochs.Count >= limit) return Full;
        var cost = Cost(sets);
        if (!budget.TryReserveState(cost)) return Refused;

        var epoch = new AvcEpoch { Parent = parent, Entry = epochs[parent].Entry, Sps = newSps ?? epochs[parent].Sps };
        epoch.Added.AddRange(sets);
        epochs.Add(epoch);
        derived[(parent, hash)] = epochs.Count - 1;
        return epochs.Count - 1;
    }

    /// <summary>
    /// Takes back the generation <see cref="Derive"/> created last, when the sample it was created for could not be recorded: no sample
    /// uses it, so its parameter sets must not stay behind as if the scan had seen them in force. Its state is given back.
    /// </summary>
    /// <returns>False when <paramref name="generation"/> is not the last derived generation; nothing is removed then.</returns>
    public bool Withdraw(int generation)
    {
        if (generation != epochs.Count - 1 || generation < 0) return false;
        var epoch = epochs[generation];
        if (epoch.Parent < 0 || epoch.FirstSample >= 0) return false;
        var key = (epoch.Parent, Hash(epoch.Added));
        if (derived.TryGetValue(key, out var found) && found == generation) derived.Remove(key);
        epochs.RemoveAt(generation);
        budget.ReleaseState(Cost(epoch.Added));
        return true;
    }

    private static long Cost(IReadOnlyList<AvcStoredSet> sets)
    {
        long cost = 256;
        foreach (var set in sets) cost += set.Raw.Length * 2L + 64;
        return cost;
    }

    /// <summary>The epochs from the root of the chain down to <paramref name="epoch"/>.</summary>
    public List<AvcEpoch> Chain(int epoch)
    {
        var chain = new List<AvcEpoch>();
        var guard = 0;
        for (var at = epoch; at >= 0 && at < epochs.Count && guard++ <= MaxEpochs; at = epochs[at].Parent)
            chain.Add(epochs[at]);
        chain.Reverse();
        return chain;
    }

    private static ulong Hash(IReadOnlyList<AvcStoredSet> sets)
    {
        var hash = 14695981039346656037UL;
        foreach (var set in sets)
        {
            foreach (var b in set.Raw) hash = (hash ^ b) * 1099511628211UL;
            hash = (hash ^ 0xFF) * 1099511628211UL;
        }
        return hash;
    }

    private static bool Same(List<AvcStoredSet> a, IReadOnlyList<AvcStoredSet> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!a[i].Raw.AsSpan().SequenceEqual(b[i].Raw)) return false;
        return true;
    }
}
