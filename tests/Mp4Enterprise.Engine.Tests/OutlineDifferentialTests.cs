using System.Collections.Concurrent;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Navigation;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>One random world: a source, the limits of the tree and generators of keys to throw at it (known ones and ones nobody has heard of).</summary>
internal sealed record OutlineScenario(string Name, IOutlineSource Source, OutlineOptions Options, Func<Random, EntityKey> RandomNode, Func<Random, EntityKey> RandomUnknown);

/// <summary>Thread-safe tallies of what the random scenarios really exercised, so that a degenerate generator cannot pass silently.</summary>
internal sealed class OutlineRunStats
{
    public readonly long[] Outcomes = new long[Enum.GetValues<OutlineOutcome>().Length];
    public long Operations;
    public long Scenarios;
    public long MultiLevelReveals;
    public long MultiNodeCollapses;

    public void Add(OutlineOutcome outcome) => Interlocked.Increment(ref Outcomes[(int)outcome]);
    public long Of(OutlineOutcome outcome) => Interlocked.Read(ref Outcomes[(int)outcome]);
}

internal static class OutlineScenarios
{
    /// <summary>Small and medium trees of very different shapes; deterministic in <paramref name="seed"/>.</summary>
    public static OutlineScenario Create(int seed)
    {
        var rng = new Random(seed);
        var options = new OutlineOptions(
            MaxExpandedNodes: rng.Next(10) switch { < 7 => 100_000, 7 => rng.Next(1, 4), _ => rng.Next(4, 30) },
            MaxPage: rng.Next(2) == 0 ? 2048 : rng.Next(1, 40),
            MaxDepth: rng.Next(2) == 0 ? 64 : rng.Next(1, 7));

        switch (seed % 12)
        {
            case 6 or 7 or 11:
            {
                var fan = rng.Next(2, 7);
                var heap = new HeapOutlineSource(fan, rng.Next(2, seed % 12 == 11 ? 8 : 6), rng.Next(1, fan + 1), rng.Next(0, 45), (ulong)seed);
                return new OutlineScenario("heap", heap, options, heap.RandomNode, heap.RandomUnknown);
            }
            case 8:
            {
                var fan = rng.Next(40, 300);
                var wide = new HeapOutlineSource(fan, 2, rng.Next(5, 80), rng.Next(10, 60), (ulong)seed);
                return new OutlineScenario("wide", wide, options, wide.RandomNode, wide.RandomUnknown);
            }
            case 9:
            {
                var procedural = new ProceduralOutlineSource(rng.Next(1, 4), rng.Next(1, 26), rng.Next(1, 26));
                return new OutlineScenario("procedural", procedural, options, procedural.RandomNode, procedural.RandomUnknown);
            }
            default:
            {
                var shape = seed % 12 % 4;
                var explicitSource = ExplicitOutlineSource.Random(rng, rng.Next(1, 160), shape, seed % 12 == 10 ? 20 : rng.Next(1, 6));
                return new OutlineScenario($"explicit{shape}", explicitSource, options, r => explicitSource.Nodes[r.Next(explicitSource.Nodes.Count)], r => EntityKey.Box(1_000_000 + r.Next(100)));
            }
        }
    }

    /// <summary>Procedural trees with up to 10^14 nodes and nodes with up to 10^7 children.</summary>
    public static OutlineScenario CreateHuge(int seed)
    {
        var rng = new Random(seed);
        long[] seconds = [1_000_000, 3_000_000, 10_000_000, 12_345_678];
        long[] samples = [1, 7, 1_000_000, 10_000_000];
        var source = new ProceduralOutlineSource(rng.Next(1, 4), seconds[rng.Next(seconds.Length)], samples[rng.Next(samples.Length)]);
        var options = new OutlineOptions(MaxExpandedNodes: rng.Next(3) == 0 ? rng.Next(2, 20) : 100_000, MaxPage: rng.Next(2) == 0 ? 2048 : rng.Next(1, 100), MaxDepth: rng.Next(3) == 0 ? rng.Next(1, 4) : 64);
        return new OutlineScenario("huge", source, options, source.RandomNode, source.RandomUnknown);
    }
}

internal static class OutlineDriver
{
    public static void Run(OutlineScenario scenario, int seed, bool sparseOracle, int operations, OutlineRunStats stats)
    {
        var rng = new Random(seed * 31 + 7);
        var counting = new CountingOutlineSource(scenario.Source);
        var tree = new OutlineTree(counting, scenario.Options);
        OutlineOracle oracle = sparseOracle ? new SparseOutline(scenario.Source, tree.Options) : new NaiveOutline(scenario.Source, tree.Options);
        var step = 0;
        var op = "construct";
        try
        {
            Compare(tree, oracle, counting, rng, scenario, full: true);
            for (; step < operations; step++)
            {
                var kind = rng.Next(100);
                var key = PickKey(rng, oracle, scenario);
                if (kind is >= 35 and < 62 && rng.Next(10) < 7 && oracle.RandomExpanded(rng) is { } open) key = open;

                var expandedBefore = tree.ExpandedCount;
                var versionBefore = tree.Version;
                var callsBefore = counting.Total;
                OutlineChange actual, expected;
                long actualRow = -1, expectedRow = -1, budget;
                if (kind < 35)
                {
                    op = $"Expand({key})";
                    actual = tree.Expand(key);
                    budget = 4;
                    expected = oracle.Expand(key);
                }
                else if (kind < 50)
                {
                    op = $"Collapse({key})";
                    actual = tree.Collapse(key);
                    budget = 0;
                    expected = oracle.Collapse(key);
                }
                else if (kind < 62)
                {
                    op = $"Toggle({key})";
                    actual = tree.Toggle(key);
                    budget = 4;
                    expected = oracle.Toggle(key);
                }
                else
                {
                    op = $"Reveal({key})";
                    actual = tree.Reveal(key, out actualRow);
                    budget = 3 * (tree.Options.MaxDepth + 1) + 4;
                    expected = oracle.Reveal(key, out expectedRow);
                }
                var used = counting.Total - callsBefore;

                Assert.Equal(expected, actual);
                Assert.Equal(expectedRow, actualRow);
                Assert.True(used <= budget, $"{used} source calls, budget {budget}");
                Assert.Equal(versionBefore + (actual.Changed ? 1 : 0), tree.Version);
                stats.Add(actual.Outcome);
                if (kind >= 62 && tree.ExpandedCount - expandedBefore >= 2) Interlocked.Increment(ref stats.MultiLevelReveals);
                if (kind < 62 && expandedBefore - tree.ExpandedCount >= 2) Interlocked.Increment(ref stats.MultiNodeCollapses);

                Compare(tree, oracle, counting, rng, scenario, full: actual.Changed && tree.RowCount <= 250 || step % 16 == 15);
            }
            op = "final";
            Compare(tree, oracle, counting, rng, scenario, full: true);
            Interlocked.Add(ref stats.Operations, operations);
            Interlocked.Increment(ref stats.Scenarios);
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"{scenario.Name} seed {seed}, step {step}, {op}: {exception.Message}", exception);
        }
    }

    private static EntityKey PickKey(Random rng, OutlineOracle oracle, OutlineScenario scenario)
    {
        var roll = rng.Next(10);
        if (roll < 5 && oracle.RowCount > 0) return oracle.RowAt(rng.NextInt64(oracle.RowCount)).Key;
        return roll < 9 ? scenario.RandomNode(rng) : scenario.RandomUnknown(rng);
    }

    private static void Compare(OutlineTree tree, OutlineOracle oracle, CountingOutlineSource counting, Random rng, OutlineScenario scenario, bool full)
    {
        var before = counting.Total;
        var count = tree.RowCount;
        var expandedCount = tree.ExpandedCount;
        Assert.Equal(oracle.Version, tree.Version);
        Assert.False(tree.IsExpanded(EntityKey.Gap(-1)));
        Assert.Equal(0, counting.Total - before);
        Assert.Equal(oracle.RowCount, count);
        Assert.Equal(oracle.ExpandedCount, expandedCount);
        var inspection = tree.Inspect();
        Assert.Null(inspection.Problem);
        Assert.Equal(expandedCount, inspection.ExpandedNodes);

        Assert.False(tree.TryRowAt(count, out _));
        Assert.False(tree.TryRowAt(-1, out _));
        Assert.Equal(0, tree.ReadRows(count, new OutlineRow[4]));
        if (count == 0) Assert.Throws<ArgumentOutOfRangeException>(() => tree.RowAt(0));
        else
        {
            foreach (var row in new[] { 0, count - 1, rng.NextInt64(count), rng.NextInt64(count), rng.NextInt64(count) })
            {
                before = counting.Total;
                var actual = tree.RowAt(row);
                Assert.True(counting.Total - before <= 2, "RowAt used more than two source calls");
                Assert.Equal(oracle.RowAt(row), actual);
            }
        }

        var first = rng.NextInt64(-2, count + 3);
        var buffer = new OutlineRow[rng.Next(0, 70)];
        before = counting.Total;
        var written = tree.ReadRows(first, buffer);
        Assert.True(counting.Total - before <= 2L * written, "ReadRows used more than two source calls per row");
        var expectedWritten = first < 0 || first >= count ? 0 : (int)Math.Min(Math.Min(buffer.Length, tree.Options.MaxPage), count - first);
        Assert.Equal(expectedWritten, written);
        for (var i = 0; i < written; i++) Assert.Equal(oracle.RowAt(first + i), buffer[i]);

        for (var i = 0; i < 4; i++)
        {
            var key = PickKey(rng, oracle, scenario);
            before = counting.Total;
            var found = tree.TryGetRow(key, out var row);
            Assert.True(counting.Total - before <= 3, "TryGetRow used more than three source calls");
            var expectedFound = oracle.TryGetRow(key, out var expectedRow);
            Assert.Equal(expectedFound, found);
            Assert.Equal(expectedRow, row);
            Assert.Equal(oracle.IsExpanded(key), tree.IsExpanded(key));
        }

        if (!full || count > 250) return;
        var page = new OutlineRow[tree.Options.MaxPage];
        for (var start = 0L; start < count;)
        {
            written = tree.ReadRows(start, page);
            Assert.True(written > 0, "ReadRows made no progress");
            for (var i = 0; i < written; i++)
            {
                var expectedRow = oracle.RowAt(start + i);
                Assert.Equal(expectedRow, page[i]);
                Assert.True(tree.TryGetRow(expectedRow.Key, out var row) && row == expectedRow.Index, $"TryGetRow({expectedRow.Key}) disagrees with the row list");
            }
            start += written;
        }
    }
}

public sealed class OutlineDifferentialTests
{
    private const int Scenarios = 2400;

    private static void RunAll(int count, int firstSeed, bool sparse, Func<int, OutlineScenario> create, Func<int, int> operations, OutlineRunStats stats)
    {
        var failures = new ConcurrentBag<string>();
        Parallel.For(0, count, i =>
        {
            var seed = firstSeed + i;
            try
            {
                OutlineDriver.Run(create(seed), seed, sparse, operations(seed), stats);
            }
            catch (Exception exception)
            {
                failures.Add(exception.Message + (exception.InnerException is { } inner ? " <- " + inner.GetType().Name : ""));
            }
        });
        Assert.Empty(failures.OrderBy(f => f, StringComparer.Ordinal).Take(3));
        Assert.Equal(count, stats.Scenarios);
    }

    [Fact]
    public void TwentyFourHundredRandomScenariosAgreeWithTheNaiveModel()
    {
        var stats = new OutlineRunStats();
        RunAll(Scenarios, 0, sparse: false, OutlineScenarios.Create, seed => 100 + seed % 61, stats);

        Assert.True(stats.Operations >= Scenarios * 100L);
        foreach (var outcome in new[] { OutlineOutcome.Changed, OutlineOutcome.NoChange, OutlineOutcome.Leaf, OutlineOutcome.NotVisible, OutlineOutcome.Unknown, OutlineOutcome.TooDeep, OutlineOutcome.TooManyExpanded })
            Assert.True(stats.Of(outcome) >= 200, $"{outcome} was produced only {stats.Of(outcome)} times");
        Assert.True(stats.MultiLevelReveals >= 200, $"{stats.MultiLevelReveals} reveals opened several levels");
        Assert.True(stats.MultiNodeCollapses >= 200, $"{stats.MultiNodeCollapses} collapses dropped several nodes");
    }

    [Fact]
    public void TheLinearSparseModelAgreesToo()
    {
        var stats = new OutlineRunStats();
        RunAll(300, 50_000, sparse: true, OutlineScenarios.Create, seed => 100 + seed % 37, stats);
        Assert.True(stats.Of(OutlineOutcome.Changed) > 1000);
    }

    [Fact]
    public void HugeProceduralTreesAgreeWithTheSparseModel()
    {
        var stats = new OutlineRunStats();
        RunAll(60, 90_000, sparse: true, OutlineScenarios.CreateHuge, seed => 100 + seed % 41, stats);
        Assert.True(stats.Of(OutlineOutcome.Changed) > 500);
        Assert.True(stats.MultiLevelReveals >= 20);
    }

    [Fact]
    public void GeneratedSourcesHonourTheSourceContract()
    {
        for (var seed = 0; seed < 600; seed++)
        {
            var scenario = OutlineScenarios.Create(seed);
            Assert.True(OutlineSourceContract.Verify(scenario.Source) is null, $"{scenario.Name} seed {seed}: {OutlineSourceContract.Verify(scenario.Source)}");
        }
        Assert.Null(OutlineSourceContract.Verify(new ProceduralOutlineSource(3, 20, 15)));
    }
}
