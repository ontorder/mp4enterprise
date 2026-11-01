using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Navigation;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>Forwards to another source and counts every call, so tests can prove that the engine never enumerates children.</summary>
internal sealed class CountingOutlineSource(IOutlineSource inner) : IOutlineSource
{
    public long RootCountReads { get; private set; }
    public long RootAtCalls { get; private set; }
    public long ChildCountCalls { get; private set; }
    public long ChildAtCalls { get; private set; }
    public long TryGetParentCalls { get; private set; }
    public long TryGetRootIndexCalls { get; private set; }

    public long Total => RootCountReads + RootAtCalls + ChildCountCalls + ChildAtCalls + TryGetParentCalls + TryGetRootIndexCalls;

    public void Reset()
    {
        RootCountReads = RootAtCalls = ChildCountCalls = ChildAtCalls = TryGetParentCalls = TryGetRootIndexCalls = 0;
    }

    public long RootCount
    {
        get
        {
            RootCountReads++;
            return inner.RootCount;
        }
    }

    public EntityKey RootAt(long index)
    {
        RootAtCalls++;
        return inner.RootAt(index);
    }

    public long ChildCount(EntityKey node)
    {
        ChildCountCalls++;
        return inner.ChildCount(node);
    }

    public EntityKey ChildAt(EntityKey parent, long index)
    {
        ChildAtCalls++;
        return inner.ChildAt(parent, index);
    }

    public bool TryGetParent(EntityKey node, out EntityKey parent, out long indexInParent)
    {
        TryGetParentCalls++;
        return inner.TryGetParent(node, out parent, out indexInParent);
    }

    public bool TryGetRootIndex(EntityKey node, out long index)
    {
        TryGetRootIndexCalls++;
        return inner.TryGetRootIndex(node, out index);
    }
}

/// <summary>
/// A source that forwards to another one unless a hook overrides the answer: tests use it to lie, to report absurd counts
/// and to throw from the middle of an operation.
/// </summary>
internal sealed class TamperedOutlineSource(IOutlineSource inner) : IOutlineSource
{
    public long? Roots { get; set; }
    public Func<long, EntityKey?>? Root { get; set; }
    public Func<EntityKey, long?>? Count { get; set; }
    public Func<EntityKey, long, EntityKey?>? Child { get; set; }
    public Func<EntityKey, (bool Found, EntityKey Parent, long Index)?>? Parent { get; set; }
    public Func<EntityKey, (bool Found, long Index)?>? RootIndex { get; set; }
    /// <summary>Called with the member name before every call; throw from it to fail an operation half way.</summary>
    public Action<string>? Spy { get; set; }

    public long RootCount
    {
        get
        {
            Spy?.Invoke(nameof(RootCount));
            return Roots ?? inner.RootCount;
        }
    }

    public EntityKey RootAt(long index)
    {
        Spy?.Invoke(nameof(RootAt));
        return Root?.Invoke(index) ?? inner.RootAt(index);
    }

    public long ChildCount(EntityKey node)
    {
        Spy?.Invoke(nameof(ChildCount));
        return Count?.Invoke(node) ?? inner.ChildCount(node);
    }

    public EntityKey ChildAt(EntityKey parent, long index)
    {
        Spy?.Invoke(nameof(ChildAt));
        return Child?.Invoke(parent, index) ?? inner.ChildAt(parent, index);
    }

    public bool TryGetParent(EntityKey node, out EntityKey parent, out long indexInParent)
    {
        Spy?.Invoke(nameof(TryGetParent));
        if (Parent?.Invoke(node) is { } forced)
        {
            parent = forced.Parent;
            indexInParent = forced.Index;
            return forced.Found;
        }
        return inner.TryGetParent(node, out parent, out indexInParent);
    }

    public bool TryGetRootIndex(EntityKey node, out long index)
    {
        Spy?.Invoke(nameof(TryGetRootIndex));
        if (RootIndex?.Invoke(node) is { } forced)
        {
            index = forced.Index;
            return forced.Found;
        }
        return inner.TryGetRootIndex(node, out index);
    }
}

/// <summary>
/// A small tree held in dictionaries, built from text such as <c>"a(b c(d e) f) g"</c> (two roots, a and g) or node by node.
/// Keys are <c>Box(id)</c> with ids starting at 1. Strict on purpose: an out-of-range <c>ChildAt</c> throws, so an engine
/// that asks for a position the source never announced fails loudly.
/// </summary>
internal sealed class ExplicitOutlineSource : IOutlineSource
{
    private readonly List<EntityKey> roots = [];
    private readonly List<EntityKey> all = [];
    private readonly Dictionary<EntityKey, List<EntityKey>> children = [];
    private readonly Dictionary<EntityKey, (EntityKey Parent, long Index)> parents = [];
    private readonly Dictionary<EntityKey, long> rootIndex = [];
    private readonly Dictionary<string, EntityKey> byName = [];
    private readonly Dictionary<EntityKey, string> names = [];
    private readonly Func<int, long> idOf;

    public ExplicitOutlineSource(Func<int, long>? idOf = null) => this.idOf = idOf ?? (n => n + 1);

    public IReadOnlyList<EntityKey> Nodes => all;

    public static ExplicitOutlineSource Parse(string text)
    {
        var source = new ExplicitOutlineSource();
        var position = 0;
        ParseSiblings(source, text, ref position, null);
        if (position != text.Length) throw new FormatException($"Unbalanced ')' at {position}.");
        return source;
    }

    /// <summary>A random forest: <paramref name="shape"/> 0 = uniform parents, 1 = deep chains, 2 = wide stars, 3 = a mix. Key ids are shuffled so key order says nothing about tree order.</summary>
    public static ExplicitOutlineSource Random(Random random, int nodeCount, int shape, int maxRoots)
    {
        var ids = Enumerable.Range(1, nodeCount).ToArray();
        random.Shuffle(ids);
        var source = new ExplicitOutlineSource(n => ids[n]);
        for (var i = 0; i < nodeCount; i++)
        {
            var name = "n" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (i == 0 || (source.roots.Count < maxRoots && random.Next(12) == 0))
            {
                source.Add(name, null);
                continue;
            }
            var pick = shape == 3 ? random.Next(3) : shape;
            var parent = pick switch
            {
                1 => Math.Max(0, i - 1 - random.Next(Math.Min(i, 3))),
                2 => random.Next(Math.Min(i, 4)),
                _ => random.Next(i)
            };
            source.Add(name, source.all[parent]);
        }
        return source;
    }

    public EntityKey Add(string name, EntityKey? parent)
    {
        var key = EntityKey.Box(idOf(all.Count));
        all.Add(key);
        children[key] = [];
        byName[name] = key;
        names[key] = name;
        if (parent is { } owner)
        {
            var list = children[owner];
            parents[key] = (owner, list.Count);
            list.Add(key);
        }
        else
        {
            rootIndex[key] = roots.Count;
            roots.Add(key);
        }
        return key;
    }

    public EntityKey Key(string name) => byName[name];

    public string Name(EntityKey key) => names.TryGetValue(key, out var name) ? name : key.ToString();

    public long RootCount => roots.Count;

    public EntityKey RootAt(long index) => roots[(int)index];

    public long ChildCount(EntityKey node) => children.TryGetValue(node, out var list) ? list.Count : 0;

    public EntityKey ChildAt(EntityKey parent, long index) => children[parent][(int)index];

    public bool TryGetParent(EntityKey node, out EntityKey parent, out long indexInParent)
    {
        if (parents.TryGetValue(node, out var found))
        {
            parent = found.Parent;
            indexInParent = found.Index;
            return true;
        }
        parent = default;
        indexInParent = 0;
        return false;
    }

    public bool TryGetRootIndex(EntityKey node, out long index) => rootIndex.TryGetValue(node, out index);

    private static void ParseSiblings(ExplicitOutlineSource source, string text, ref int position, EntityKey? parent)
    {
        while (position < text.Length)
        {
            var c = text[position];
            if (c == ' ')
            {
                position++;
                continue;
            }
            if (c == ')') return;
            var start = position;
            while (position < text.Length && (char.IsLetterOrDigit(text[position]) || text[position] == '_')) position++;
            if (position == start) throw new FormatException($"Unexpected '{c}' at {position}.");
            var key = source.Add(text[start..position], parent);
            if (position < text.Length && text[position] == '(')
            {
                position++;
                ParseSiblings(source, text, ref position, key);
                if (position >= text.Length) throw new FormatException("Missing ')'.");
                position++;
            }
        }
    }
}

/// <summary>
/// File -> tracks -> seconds -> samples, all arithmetic (no storage): ten million children of one node cost nothing.
/// Keys are File, Track(t), Second(t, s) and Sample(t, n) with t from 1, s from 0 and n from 1, as in production.
/// </summary>
internal sealed class ProceduralOutlineSource(int tracks, long seconds, long samplesPerSecond) : IOutlineSource
{
    public int Tracks => tracks;
    public long Seconds => seconds;
    public long SamplesPerSecond => samplesPerSecond;
    public long TotalSamples => tracks * seconds * samplesPerSecond;

    public long RootCount => 1;

    public EntityKey RootAt(long index) => index == 0 ? EntityKey.File : throw new ArgumentOutOfRangeException(nameof(index));

    public long ChildCount(EntityKey node)
    {
        if (node == EntityKey.File) return tracks;
        return node.Kind switch
        {
            EntityKind.Track when node.A >= 1 && node.A <= tracks && node.B == 0 => seconds,
            EntityKind.Second when node.A >= 1 && node.A <= tracks && node.B >= 0 && node.B < seconds => samplesPerSecond,
            _ => 0
        };
    }

    public EntityKey ChildAt(EntityKey parent, long index)
    {
        if (index < 0 || index >= ChildCount(parent)) throw new ArgumentOutOfRangeException(nameof(index), index, parent.ToString());
        return parent.Kind switch
        {
            EntityKind.File => EntityKey.Track((int)index + 1),
            EntityKind.Track => EntityKey.Second((int)parent.A, index),
            _ => EntityKey.Sample((int)parent.A, parent.B * samplesPerSecond + index + 1)
        };
    }

    public bool TryGetParent(EntityKey node, out EntityKey parent, out long indexInParent)
    {
        parent = default;
        indexInParent = 0;
        switch (node.Kind)
        {
            case EntityKind.Track when node.A >= 1 && node.A <= tracks && node.B == 0:
                indexInParent = node.A - 1;
                return true;
            case EntityKind.Second when node.A >= 1 && node.A <= tracks && node.B >= 0 && node.B < seconds:
                parent = EntityKey.Track((int)node.A);
                indexInParent = node.B;
                return true;
            case EntityKind.Sample when node.A >= 1 && node.A <= tracks && node.B >= 1 && node.B <= seconds * samplesPerSecond:
                parent = EntityKey.Second((int)node.A, (node.B - 1) / samplesPerSecond);
                indexInParent = (node.B - 1) % samplesPerSecond;
                return true;
            default:
                return false;
        }
    }

    public bool TryGetRootIndex(EntityKey node, out long index)
    {
        index = 0;
        return node == EntityKey.File;
    }

    public EntityKey RandomNode(Random random)
    {
        var track = random.Next(1, tracks + 1);
        return random.Next(4) switch
        {
            0 => EntityKey.File,
            1 => EntityKey.Track(track),
            2 => EntityKey.Second(track, random.NextInt64(seconds)),
            _ => EntityKey.Sample(track, random.NextInt64(seconds * samplesPerSecond) + 1)
        };
    }

    public EntityKey RandomUnknown(Random random) => random.Next(4) switch
    {
        0 => EntityKey.Track(tracks + 1),
        1 => EntityKey.Second(1, seconds + random.Next(3)),
        2 => EntityKey.Sample(1, seconds * samplesPerSecond + 1 + random.Next(3)),
        _ => EntityKey.Gap(random.Next(100))
    };
}

/// <summary>
/// A random tree with arithmetic addressing, like a heap: the children of node p are <c>p*fan + 1 + i</c> for i below its child count,
/// which a hash of the id decides (so shapes are irregular, nodes can be wide, and no memory is used). Keys are <c>Chunk(1, id)</c>, the root is id 0.
/// </summary>
internal sealed class HeapOutlineSource : IOutlineSource
{
    private readonly long fan;
    private readonly int levels;
    private readonly long cap;
    private readonly int leafPercent;
    private readonly ulong seed;

    /// <param name="fan">Id stride per parent; also the hard upper bound of a child count.</param>
    /// <param name="levels">Depth at which nodes become leaves (the root has depth 0).</param>
    /// <param name="cap">Largest child count (at most <paramref name="fan"/>).</param>
    /// <param name="leafPercent">Chance in percent that an inner node is a leaf.</param>
    public HeapOutlineSource(long fan, int levels, long cap, int leafPercent, ulong seed)
    {
        this.fan = fan;
        this.levels = levels;
        this.cap = Math.Min(cap, fan);
        this.leafPercent = leafPercent;
        this.seed = seed;
    }

    public long RootCount => 1;

    public EntityKey RootAt(long index) => index == 0 ? KeyOf(0) : throw new ArgumentOutOfRangeException(nameof(index));

    public long ChildCount(EntityKey node) => TryId(node, out var id) ? CountOf(id) : 0;

    public EntityKey ChildAt(EntityKey parent, long index)
    {
        if (!TryId(parent, out var id) || index < 0 || index >= CountOf(id)) throw new ArgumentOutOfRangeException(nameof(index), index, parent.ToString());
        return KeyOf(id * fan + 1 + index);
    }

    public bool TryGetParent(EntityKey node, out EntityKey parent, out long indexInParent)
    {
        if (TryId(node, out var id) && id > 0)
        {
            parent = KeyOf((id - 1) / fan);
            indexInParent = (id - 1) % fan;
            return true;
        }
        parent = default;
        indexInParent = 0;
        return false;
    }

    public bool TryGetRootIndex(EntityKey node, out long index)
    {
        index = 0;
        return node == KeyOf(0);
    }

    public EntityKey RandomNode(Random random)
    {
        var id = 0L;
        while (true)
        {
            var count = CountOf(id);
            if (count == 0 || random.Next(4) == 0) return KeyOf(id);
            id = id * fan + 1 + random.NextInt64(count);
        }
    }

    public EntityKey RandomUnknown(Random random)
    {
        while (true)
        {
            var key = random.Next(3) == 0 ? EntityKey.Chunk(2, random.NextInt64(50)) : KeyOf(random.NextInt64(1, fan * fan * fan * 4));
            if (!TryId(key, out _)) return key;
        }
    }

    private static EntityKey KeyOf(long id) => EntityKey.Chunk(1, id);

    private bool TryId(EntityKey key, out long id)
    {
        id = key.B;
        return key.Kind == EntityKind.Chunk && key.A == 1 && id >= 0 && Exists(id);
    }

    private bool Exists(long id)
    {
        while (id > 0)
        {
            var parent = (id - 1) / fan;
            if ((id - 1) % fan >= CountOf(parent)) return false;
            id = parent;
        }
        return true;
    }

    private long CountOf(long id)
    {
        var depth = 0;
        for (var walk = id; walk > 0; walk = (walk - 1) / fan) depth++;
        if (depth >= levels) return 0;
        var h = Mix((ulong)id ^ seed);
        if ((int)(h % 100) < leafPercent) return 0;
        return 1 + (long)((h >> 8) % (ulong)cap);
    }

    private static ulong Mix(ulong z)
    {
        unchecked
        {
            z += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }
}

/// <summary>Walks a whole (small) source and checks the contract of <see cref="IOutlineSource"/>; the differential tests are only meaningful on sources that pass.</summary>
internal static class OutlineSourceContract
{
    public static string? Verify(IOutlineSource source, int maxNodes = 20_000)
    {
        var seen = new HashSet<EntityKey>();
        var work = new Stack<(EntityKey Key, int Depth)>();
        for (var i = source.RootCount - 1; i >= 0; i--)
        {
            var root = source.RootAt(i);
            if (!source.TryGetRootIndex(root, out var rootIndex) || rootIndex != i) return $"{root}: TryGetRootIndex disagrees with RootAt({i})";
            if (source.TryGetParent(root, out _, out _)) return $"{root}: both a root and a child";
            work.Push((root, 0));
        }
        while (work.Count > 0)
        {
            var (key, depth) = work.Pop();
            if (!seen.Add(key)) return $"{key}: reached twice";
            if (seen.Count > maxNodes) return "tree is larger than the verifier allows";
            var count = source.ChildCount(key);
            if (count < 0) return $"{key}: negative child count";
            for (var i = count - 1; i >= 0; i--)
            {
                var child = source.ChildAt(key, i);
                if (!source.TryGetParent(child, out var parent, out var index) || parent != key || index != i) return $"{child}: TryGetParent disagrees with ChildAt({key}, {i})";
                if (source.TryGetRootIndex(child, out _)) return $"{child}: both a root and a child";
                work.Push((child, depth + 1));
            }
        }
        return null;
    }
}
