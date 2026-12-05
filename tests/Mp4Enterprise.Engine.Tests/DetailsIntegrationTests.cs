using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Details;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

public sealed class DetailsIntegrationTests
{
    public static TheoryData<string> Fixtures() => MovieParserTests.Fixtures();

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Real_codec_results_and_all_box_fields_can_be_inspected_without_changing_findings(string fixture)
    {
        using var opened = Snapshots.Keep(TestFiles.FixtureBytes(fixture),
            new AnalysisOptions { Bitstream = BitstreamMode.Full }, AnalyzerRegistry.Default);
        var snapshot = opened.Snapshot;
        Assert.DoesNotContain(snapshot.Coverage, c => c.State == CoverageState.Failed);
        var findings = snapshot.Listed.ToArray();
        var details = new DetailsBuilder(snapshot, opened.Source);
        Check(details.Build(new(EntityKey.File)));
        foreach (var box in snapshot.Tree.Nodes) Check(details.Build(new(box.Key)));
        foreach (var track in snapshot.Movie.Tracks)
        {
            Check(details.Build(new(EntityKey.Track(track.Ordinal))));
            var index = snapshot.IndexOf(track.Ordinal)!;
            if (index.Count == 0) continue;
            Check(details.Build(new(EntityKey.Sample(track.Ordinal, 1))));
            Check(details.Build(new(EntityKey.Sample(track.Ordinal, index.Count))));
            Check(details.Build(new(EntityKey.Chunk(track.Ordinal, 1))));
            Check(details.Build(new(EntityKey.Second(track.Ordinal, 0))));
        }
        for (var i = 0; i < findings.Length; i++) Check(details.Build(new(EntityKey.FindingRow(i))));
        Assert.Equal(findings, snapshot.Listed);
    }

    private static void Check(DetailsPage page)
    {
        Assert.Equal(DetailsStatus.Ok, page.Status);
        Assert.NotEmpty(page.Title);
        Assert.NotEmpty(page.Document.Rows);
        foreach (var row in page.Document.Rows.Where(r => !r.IsGroup && r.Path.Length > 0))
        {
            var help = EngineHelp.Catalog.Resolve(row.Path);
            Assert.True(help is not null && !help.Id.StartsWith("box.", StringComparison.Ordinal),
                $"No field explanation for {page.Key}: {row.Path}");
        }
    }

    [Fact]
    public void Hostile_and_stale_keys_do_not_alias_existing_tracks_or_throw()
    {
        using var opened = Snapshots.Keep(new MovieSpec().Build());
        var builder = new DetailsBuilder(opened.Snapshot, opened.Source);
        EntityKey[] invalid =
        [
            EntityKey.Box(-1), EntityKey.Box(long.MaxValue), EntityKey.Track(int.MaxValue),
            new(EntityKind.Sample, 0x100000001, 1), new(EntityKind.Chunk, long.MaxValue, 1),
            EntityKey.Sample(1, long.MaxValue), EntityKey.Second(1, long.MaxValue),
            EntityKey.Gop(1, long.MaxValue), EntityKey.FindingRow(long.MaxValue)
        ];
        foreach (var key in invalid)
            Assert.Equal(DetailsStatus.UnknownEntity, builder.Build(new(key)).Status);
    }

    [Fact]
    public void Changed_source_keeps_indexed_sample_facts_but_does_not_reread_payload()
    {
        using var opened = Snapshots.Keep(TestFiles.FixtureBytes("avc_aac_bframes.mp4"),
            registry: AnalyzerRegistry.Default);
        var builder = new DetailsBuilder(opened.Snapshot, opened.Source, () => "source-changed");
        var page = builder.Build(new(EntityKey.Sample(1, 1)));
        Assert.Equal(DetailsStatus.SourceChanged, page.Status);
        Assert.Contains(page.Document.Rows, r => r.Path == "sample.size");
        Assert.DoesNotContain(page.Document.Rows, r => r.Path.StartsWith("nal.", StringComparison.Ordinal));
        Assert.Equal(DetailsStatus.Ok, builder.Build(new(EntityKey.Track(1))).Status);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Equal(DetailsStatus.Interrupted, builder.Build(new(EntityKey.File), cancelled.Token).Status);
    }

    [Fact]
    public void Container_color_conflicts_are_found_without_opening_a_details_page()
    {
        var file = TestFiles.FixtureBytes("avc_10bit_hdr10.mp4");
        using (var original = Snapshots.Keep(file))
        {
            var colr = original.Snapshot.Tree.Nodes.First(b => b.Type == "colr");
            file[colr.PayloadOffset + 10] ^= 0x80;
        }
        using var opened = Snapshots.Keep(file, new AnalysisOptions { Bitstream = BitstreamMode.Full }, AnalyzerRegistry.Default);
        var finding = Assert.Single(opened.Snapshot.Listed, f =>
            f.RuleId == ColorRules.MetadataConflict.Id && f.FieldPath == "colr.full_range_flag");
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Contains("decoded pixel", finding.Message);
        Assert.Contains(opened.Snapshot.NotChecked, c => c.Scope == "decoded-pixels");
    }

    [Fact]
    public void Unreadable_trex_does_not_imply_a_missing_trex()
    {
        var file = TestFiles.FixtureBytes("avc_fragmented.mp4");
        using (var original = Snapshots.Keep(file))
        {
            var trex = original.Snapshot.Tree.Nodes.First(b => b.Type == "trex");
            file[trex.PayloadOffset] = 255;
        }
        using var opened = Snapshots.Keep(file);
        Assert.DoesNotContain(opened.Snapshot.Listed, f => f.RuleId == "movie.trex-missing");
        Assert.Contains(opened.Snapshot.Listed, f => f.Subject == opened.Snapshot.Tree.Nodes.First(b => b.Type == "trex").Key);
    }

    [Fact]
    public void Generic_box_rules_run_during_analysis_and_details_do_not_count_them_again()
    {
        var file = TestFiles.FixtureBytes("avc_10bit_hdr10.mp4");
        using (var original = Snapshots.Keep(file))
        {
            var colr = original.Snapshot.Tree.Nodes.First(b => b.Type == "colr");
            file[colr.PayloadOffset + 10] |= 1;
        }
        using var opened = Snapshots.Keep(file);
        var finding = Assert.Single(opened.Snapshot.Listed, f => f.RuleId == "color.colr-invalid");
        var builder = new DetailsBuilder(opened.Snapshot, opened.Source);
        var page = builder.Build(new(finding.Subject));
        Assert.Contains(page.Document.Rows, row => row.Path == "colr.reserved" && row.Mark == Severity.Warning);
        Assert.Single(opened.Snapshot.Listed, f => f.RuleId == "color.colr-invalid");
    }
}
