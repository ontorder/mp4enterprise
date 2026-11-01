using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;

namespace Mp4Enterprise.Engine.Tests;

public sealed class FindingSinkTests
{
    private static readonly RuleInfo Warn = new("test.warn", Severity.Warning, FindingBasis.Spec, "Warn rule", "explain", "check");
    private static readonly RuleInfo Ranged = new("test.ranged", Severity.Warning, FindingBasis.Interop, "Ranged rule", "explain", "check")
    { MinSeverity = Severity.Info, MaxSeverity = Severity.Error };
    private static readonly RuleInfo Hint = new("test.hint", Severity.Info, FindingBasis.Heuristic, "Heuristic rule", "explain", "check");
    private static readonly RuleInfo Limit = new("test.limit", Severity.Info, FindingBasis.Limitation, "Limit rule", "explain", "check");

    [Fact]
    public void KeepsBoundedExamplesButExactCountsRangesAndASummary()
    {
        var sink = new FindingSink(examplesPerRule: 3);
        for (var sample = 1; sample <= 10; sample++)
            sink.Report(Ranged, EntityKey.Sample(1, sample), $"sample {sample}", severity: sample == 10 ? Severity.Error : null);
        var frozen = sink.Freeze();

        Assert.Equal(4, frozen.Items.Count);
        var summary = frozen.Items[^1];
        Assert.Equal(10, summary.Count);
        Assert.Equal(Severity.Error, summary.Severity);
        Assert.Equal(EntityKey.Sample(1, 1), summary.Subject);
        Assert.Contains("first sample 1, last sample 10", summary.Message);
        Assert.Equal(Severity.Warning, frozen.WorstInRange(1, 3, 3));
        Assert.Equal(Severity.Error, frozen.WorstInRange(1, 9, 9));
        Assert.Null(frozen.WorstInRange(1, 50, 60));
        Assert.Null(frozen.WorstInRange(2, 0, 100));
        Assert.Equal(10, frozen.CountAtLeast(Severity.Warning));
        Assert.Equal(1, frozen.CountAtLeast(Severity.Error));
        Assert.Equal(Severity.Error, frozen.WorstForTrack(1));
    }

    [Fact]
    public void CoalescesAdjacentSamplesIntoRangesAndKeepsGaps()
    {
        var sink = new FindingSink();
        foreach (var sample in new[] { 1, 2, 3, 7, 8, 20 }) sink.Hit(Warn, EntityKey.Sample(1, sample));
        var hits = sink.Freeze().Hits.Single();
        Assert.Equal(6, hits.Total);
        Assert.Equal(3, hits.Ranges[(int)Severity.Warning].Length);
        Assert.Equal(new SampleRange(0, 2), hits.Ranges[(int)Severity.Warning][0]);
        Assert.Equal(new SampleRange(6, 7), hits.Ranges[(int)Severity.Warning][1]);
        Assert.Equal(new SampleRange(19, 19), hits.Ranges[(int)Severity.Warning][2]);
        Assert.Equal(1, hits.FirstSample);
        Assert.Equal(20, hits.LastSample);
    }

    [Fact]
    public void RangeBookkeepingIsBoundedAndSaysSoWhenItOverflows()
    {
        var sink = new FindingSink(maxRangesPerRule: 5);
        for (var sample = 1; sample <= 200; sample += 2) sink.Hit(Warn, EntityKey.Sample(1, sample));
        var hits = sink.Freeze().Hits.Single();
        Assert.Equal(100, hits.Total);
        Assert.Equal(5, hits.Ranges[(int)Severity.Warning].Length);
        Assert.True(hits.RangesTruncated);
    }

    [Fact]
    public void HitSaysWhenAnExampleIsStillWantedAndLowSeverityCannotShedSeriousFindings()
    {
        var sink = new FindingSink(examplesPerRule: 2, infoCap: 1);
        Assert.True(sink.Hit(Ranged, EntityKey.File, Severity.Info));
        sink.Example(Ranged, EntityKey.File, "first info", severity: Severity.Info);
        Assert.False(sink.Hit(Ranged, EntityKey.File, Severity.Info));
        Assert.True(sink.Hit(Ranged, EntityKey.File, Severity.Error));
        sink.Example(Ranged, EntityKey.File, "an error", severity: Severity.Error);
        var frozen = sink.Freeze();
        Assert.Contains(frozen.Items, f => f.Severity == Severity.Error && f.Message == "an error");
        Assert.Equal(3, frozen.CountAtLeast(Severity.Info));
        Assert.Equal(1, frozen.CountAtLeast(Severity.Error));
    }

    [Fact]
    public void RefusesSeveritiesOutsideTheRulesPermittedRange()
    {
        var sink = new FindingSink();
        Assert.Throws<ArgumentOutOfRangeException>(() => sink.Hit(Warn, EntityKey.File, Severity.Error));
        Assert.Throws<ArgumentOutOfRangeException>(() => sink.Hit(Warn, EntityKey.File, Severity.Info));
        sink.Hit(Ranged, EntityKey.File, Severity.Error);
    }

    [Fact]
    public void OnlySpecAndInteropFindingsCanGateAJob()
    {
        var sink = new FindingSink();
        sink.Report(Warn, EntityKey.File, "spec");
        sink.Report(Hint, EntityKey.File, "heuristic", severity: null);
        sink.Report(Limit, EntityKey.File, "coverage pointer");
        var frozen = sink.Freeze();
        Assert.Equal(3, frozen.CountAtLeast(Severity.Info));
        Assert.Equal(1, frozen.CountAtLeast(Severity.Info, decisiveOnly: true));
    }

    [Fact]
    public void ReportsPerTrackSeparatelyAndCombinesStages()
    {
        var first = new FindingSink();
        first.Report(Warn, EntityKey.Sample(1, 4), "track one");
        var second = new FindingSink();
        second.Report(Warn, EntityKey.Sample(2, 9), "track two");
        var combined = FrozenFindings.Combine([first.Freeze(), second.Freeze()]);
        Assert.Equal(2, combined.Items.Count);
        Assert.Equal(Severity.Warning, combined.WorstInRange(1, 3, 3));
        Assert.Null(combined.WorstInRange(1, 8, 8));
        Assert.Equal(Severity.Warning, combined.WorstInRange(2, 8, 8));
        Assert.Single(combined.CoveringSample(2, 8));
    }
}
