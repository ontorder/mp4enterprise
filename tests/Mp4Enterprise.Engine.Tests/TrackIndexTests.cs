using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Formats.IsoBmff;

namespace Mp4Enterprise.Engine.Tests;

public sealed class TrackIndexTests
{
    private static TrackIndex Build(int count, AnalysisBudget? budget = null, Func<int, uint>? size = null, Func<int, bool>? sync = null)
    {
        var index = new TrackIndex(1000, count, budget);
        for (var i = 0; i < count; i++)
        {
            Assert.True(index.TryAppend(1000 + i * 10L, size?.Invoke(i) ?? 10u, i * 40L, i % 3, 40, sync?.Invoke(i) ?? i % 25 == 0, i / 7, (ushort)(1 + i % 2)));
            if (i % 7 == 0) Assert.True(index.AddChunk(1000 + i * 10L, i, Math.Min(7, count - i), 1));
        }
        return index;
    }

    [Fact]
    public void StoresEveryColumnAcrossBlockBoundaries()
    {
        const int count = TrackIndex.BlockSize * 2 + 5;
        var index = Build(count);
        Assert.Equal(count, index.Count);
        foreach (var i in new[] { 0, 1, TrackIndex.BlockSize - 1, TrackIndex.BlockSize, TrackIndex.BlockSize + 1, count - 1 })
        {
            Assert.Equal(1000 + i * 10L, index.Offset(i));
            Assert.Equal(10u, index.Size(i));
            Assert.Equal(i * 40L, index.Dts(i));
            Assert.Equal(i % 3, index.CompositionOffset(i));
            Assert.Equal(i * 40L + i % 3, index.Cts(i));
            Assert.Equal(40u, index.Duration(i));
            Assert.Equal(i % 25 == 0, index.IsSync(i));
            Assert.Equal(i / 7, index.ChunkOf(i));
            Assert.Equal((ushort)(1 + i % 2), index.DescriptionIndex(i));
        }
        Assert.Equal((count + 6) / 7, index.ChunkCount);
        Assert.Equal(new ChunkInfo(1000 + 14 * 10L, 14, 7, 1), index.Chunk(2));
    }

    [Fact]
    public void FindsTheLastSampleAtOrBeforeATime()
    {
        var index = Build(100);
        Assert.Equal(-1, index.FindByDts(-1));
        Assert.Equal(0, index.FindByDts(0));
        Assert.Equal(0, index.FindByDts(39));
        Assert.Equal(1, index.FindByDts(40));
        Assert.Equal(99, index.FindByDts(long.MaxValue));
        Assert.Equal(-1, new TrackIndex(1000, 0).FindByDts(5));
    }

    [Fact]
    public void RefusesToGrowWhenTheStateBudgetSaysNoInsteadOfThrowing()
    {
        var budget = new AnalysisBudget(TimeSpan.FromDays(1), long.MaxValue, TrackIndex.SampleBlockBytes + TrackIndex.ChunkBlockBytes, CancellationToken.None);
        var index = new TrackIndex(1000, 100_000, budget);
        var appended = 0;
        while (index.TryAppend(0, 1, appended, 0, 1, true, 0, 1)) appended++;
        Assert.Equal(TrackIndex.BlockSize, appended);
        Assert.Equal(TrackIndex.BlockSize, index.Count);
        Assert.Equal(TrackIndex.SampleBlockBytes, budget.StateBytes);
    }
}

public sealed class SamplePlanTests
{
    private static TrackIndex Build(int count, uint size, int gop)
    {
        var index = new TrackIndex(1000, count);
        for (var i = 0; i < count; i++) index.TryAppend(i * (long)size, size, i, 0, 1, i % gop == 0, 0, 1);
        return index;
    }

    [Fact]
    public void ScansEverythingAsOneWindowWhenItFitsTheBudget()
    {
        var plan = SamplePlan.Create(Build(1000, 100, 25), byteBudget: 1_000_000, full: true);
        Assert.Equal([new SampleWindow(0, 1000)], plan);
        Assert.Empty(SamplePlan.Create(new TrackIndex(1000, 0), 10, false));
    }

    [Fact]
    public void WithAShortBudgetStartsWithTheHeadAndTailThenSpreadsWindowsAcrossTheMiddle()
    {
        var index = Build(100_000, 1000, 50);
        var plan = SamplePlan.Create(index, byteBudget: 20 * 512 * 1000L, full: true);

        Assert.Equal(new SampleWindow(0, 512), plan[0]);
        Assert.Equal(new SampleWindow(100_000 - 512, 512), plan[1]);
        Assert.InRange(plan.Count, 10, 21);
        long total = 0;
        for (var i = 0; i < plan.Count; i++)
        {
            for (var s = plan[i].First; s < plan[i].End; s++) total += index.Size(s);
            Assert.True(plan[i].Count > 0);
            for (var j = 0; j < i; j++)
                Assert.True(plan[i].End <= plan[j].First || plan[j].End <= plan[i].First, "windows must not overlap");
        }
        Assert.True(total <= 20 * 512 * 1000L);
        foreach (var window in plan.Skip(2)) Assert.True(index.IsSync(window.First));
        var middle = plan.Skip(2).Select(w => w.First).ToArray();
        Assert.True(middle.Min() < 100_000 / 2 && middle.Max() > 100_000 / 2, "middle windows must span the track, not cluster at the start");
    }

    [Fact]
    public void LightModeChargesAtMostTheCapPerSample()
    {
        var plan = SamplePlan.Create(Build(2000, 4_000_000, 25), byteBudget: 2000L * SamplePlan.LightCostCap, full: false);
        Assert.Equal([new SampleWindow(0, 2000)], plan);
    }

    [Fact]
    public void AlwaysKeepsTheHeadWindowEvenWhenTheBudgetIsTiny()
    {
        var plan = SamplePlan.Create(Build(5000, 1_000_000, 25), byteBudget: 1, full: true);
        Assert.Equal([new SampleWindow(0, 512)], plan);
    }
}
