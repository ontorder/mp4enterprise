using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Navigation;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

public sealed class OutlineViewsTests
{
    private static readonly OutlineView[] Views = [OutlineView.Media, OutlineView.Gop, OutlineView.Boxes, OutlineView.Findings];

    public static TheoryData<string> Fixtures() => MovieParserTests.Fixtures();

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Every_view_of_every_fixture_obeys_the_source_contract(string fixture)
    {
        var snapshot = Snapshots.Open(TestFiles.FixtureBytes(fixture));
        foreach (var view in Views)
            Assert.Null(OutlineSourceContract.Verify(OutlineViews.Create(snapshot, view), maxNodes: 200_000));
    }

    [Fact]
    public void The_media_view_groups_a_track_into_seconds_of_decode_time()
    {
        var snapshot = Snapshots.Open(MovieSpec.Of(Snapshots.Video(25, 100, 5)).Build());
        var source = OutlineViews.Create(snapshot, OutlineView.Media);

        Assert.Equal(1, source.RootCount);
        Assert.Equal(EntityKey.File, source.RootAt(0));
        Assert.Equal(EntityKey.Track(1), source.ChildAt(EntityKey.File, 0));
        Assert.Equal(3, source.ChildCount(EntityKey.Track(1)));
        Assert.Equal(EntityKey.Second(1, 2), source.ChildAt(EntityKey.Track(1), 2));
        Assert.Equal(new long[] { 10, 10, 5 }, new[] { source.ChildCount(EntityKey.Second(1, 0)), source.ChildCount(EntityKey.Second(1, 1)), source.ChildCount(EntityKey.Second(1, 2)) });
        Assert.Equal(EntityKey.Sample(1, 25), source.ChildAt(EntityKey.Second(1, 2), 4));

        Assert.True(source.TryGetParent(EntityKey.Sample(1, 12), out var parent, out var position));
        Assert.Equal(EntityKey.Second(1, 1), parent);
        Assert.Equal(1, position);
        Assert.Equal(0, source.ChildCount(EntityKey.Gop(1, 1)));
    }

    [Fact]
    public void The_gop_view_groups_a_track_into_runs_that_start_at_a_sync_sample()
    {
        var snapshot = Snapshots.Open(MovieSpec.Of(Snapshots.Video(25, 100, 5)).Build());
        var source = OutlineViews.Create(snapshot, OutlineView.Gop);

        Assert.Equal(5, source.ChildCount(EntityKey.Track(1)));
        Assert.Equal(EntityKey.Gop(1, 3), source.ChildAt(EntityKey.Track(1), 2));
        Assert.Equal(5, source.ChildCount(EntityKey.Gop(1, 3)));
        Assert.Equal(EntityKey.Sample(1, 11), source.ChildAt(EntityKey.Gop(1, 3), 0));
        Assert.Equal(0, source.ChildCount(EntityKey.Second(1, 0)));
    }

    [Fact]
    public void Samples_before_the_first_sync_sample_form_a_leading_run_numbered_zero()
    {
        var track = Snapshots.Video(12, 100, 1).Table(Mp4Bytes.Stss(3, 8));
        var snapshot = Snapshots.Open(MovieSpec.Of(track).Build());
        var source = OutlineViews.Create(snapshot, OutlineView.Gop);

        Assert.Equal(3, source.ChildCount(EntityKey.Track(1)));
        Assert.Equal(EntityKey.Gop(1, 0), source.ChildAt(EntityKey.Track(1), 0));
        Assert.Equal(new long[] { 2, 5, 5 }, new[] { source.ChildCount(EntityKey.Gop(1, 0)), source.ChildCount(EntityKey.Gop(1, 1)), source.ChildCount(EntityKey.Gop(1, 2)) });
        Assert.True(source.TryGetParent(EntityKey.Sample(1, 2), out var parent, out _));
        Assert.Equal(EntityKey.Gop(1, 0), parent);
        Assert.True(source.TryGetParent(EntityKey.Sample(1, 3), out parent, out _));
        Assert.Equal(EntityKey.Gop(1, 1), parent);
    }

    [Fact]
    public void A_track_without_groups_of_pictures_lists_its_samples_directly_in_the_gop_view()
    {
        var snapshot = Snapshots.Open(MovieSpec.Of(Snapshots.Video(10, 100, 5), Snapshots.Audio(10, 100)).Build());
        var source = OutlineViews.Create(snapshot, OutlineView.Gop);

        Assert.Equal(10, source.ChildCount(EntityKey.Track(2)));
        Assert.Equal(EntityKey.Sample(2, 4), source.ChildAt(EntityKey.Track(2), 3));
        Assert.True(source.TryGetParent(EntityKey.Sample(2, 4), out var parent, out var position));
        Assert.Equal(EntityKey.Track(2), parent);
        Assert.Equal(3, position);
    }

    [Fact]
    public void A_track_without_samples_has_no_children_in_any_timeline_view()
    {
        var snapshot = Snapshots.Open(MovieSpec.Of(TrackSpec.Video() with { Tables = [] }).Build());

        foreach (var view in new[] { OutlineView.Media, OutlineView.Gop })
        {
            var source = OutlineViews.Create(snapshot, view);
            Assert.Equal(1, source.ChildCount(EntityKey.File));
            Assert.Equal(0, source.ChildCount(EntityKey.Track(1)));
            Assert.Null(OutlineSourceContract.Verify(source));
        }
    }

    [Fact]
    public void The_box_view_mirrors_the_box_tree()
    {
        var snapshot = Snapshots.Open(MovieSpec.Of(Snapshots.Video(10, 100, 5)).Build());
        var tree = snapshot.Tree;
        var source = OutlineViews.Create(snapshot, OutlineView.Boxes);

        Assert.Equal(tree.TopLevel().Count(), source.ChildCount(EntityKey.File));
        Assert.Equal(tree.TopLevel().Select(i => EntityKey.Box(i)).ToList(), Enumerable.Range(0, (int)source.ChildCount(EntityKey.File)).Select(i => source.ChildAt(EntityKey.File, i)).ToList());
        for (var box = 0; box < tree.Count; box++)
        {
            var expected = tree.Children(box).Select(i => EntityKey.Box(i)).ToList();
            Assert.Equal(expected.Count, source.ChildCount(EntityKey.Box(box)));
            for (var child = 0; child < expected.Count; child++) Assert.Equal(expected[child], source.ChildAt(EntityKey.Box(box), child));
        }
    }

    [Fact]
    public void The_finding_view_lists_every_finding_as_a_root_in_the_snapshots_order()
    {
        var snapshot = Snapshots.Open(MovieSpec.Of(Snapshots.Video(10, 100, 5).Chunks(50_000)).Build());
        Assert.NotEmpty(snapshot.Listed);
        var source = OutlineViews.Create(snapshot, OutlineView.Findings);

        Assert.Equal(snapshot.Listed.Count, source.RootCount);
        Assert.Equal(EntityKey.FindingRow(0), source.RootAt(0));
        Assert.Equal(0, source.ChildCount(EntityKey.FindingRow(0)));
        Assert.False(source.TryGetParent(EntityKey.FindingRow(0), out _, out _));
        Assert.True(source.TryGetRootIndex(EntityKey.FindingRow(snapshot.Listed.Count - 1), out var last));
        Assert.Equal(snapshot.Listed.Count - 1, last);
        Assert.False(source.TryGetRootIndex(EntityKey.FindingRow(snapshot.Listed.Count), out _));
        Assert.Null(OutlineSourceContract.Verify(source));
    }

    [Fact]
    public void Keys_a_view_does_not_know_are_tolerated_as_the_contract_demands()
    {
        var snapshot = Snapshots.Open(MovieSpec.Of(Snapshots.Video(10, 100, 5)).Build());
        EntityKey[] strangers =
        [
            EntityKey.Track(0), EntityKey.Track(9), EntityKey.Track(-1), EntityKey.Sample(1, 0), EntityKey.Sample(1, 11), EntityKey.Sample(7, 1),
            EntityKey.Sample(1, long.MaxValue), EntityKey.Second(1, 99), EntityKey.Second(1, -1), EntityKey.Gop(1, 99), EntityKey.Gop(0, 1),
            EntityKey.Chunk(1, 1), EntityKey.Gap(10), EntityKey.Box(-1), EntityKey.Box(100_000), EntityKey.FindingRow(-1), EntityKey.FindingRow(100_000)
        ];

        foreach (var view in Views)
        {
            var source = OutlineViews.Create(snapshot, view);
            foreach (var stranger in strangers)
            {
                var context = $"{view}: {stranger}";
                if (!source.TryGetRootIndex(stranger, out _)) Assert.False(source.TryGetParent(stranger, out _, out _), context);
                Assert.True(source.ChildCount(stranger) == 0, context);
                Assert.ThrowsAny<ArgumentException>(() => source.ChildAt(stranger, 0));
            }
            Assert.Throws<ArgumentOutOfRangeException>(() => source.RootAt(source.RootCount));
            Assert.Throws<ArgumentOutOfRangeException>(() => source.RootAt(-1));
        }
    }

    [Fact]
    public void Asking_for_a_child_that_does_not_exist_is_an_error_not_a_guess()
    {
        var snapshot = Snapshots.Open(MovieSpec.Of(Snapshots.Video(25, 100, 5)).Build());
        var media = OutlineViews.Create(snapshot, OutlineView.Media);

        Assert.Throws<ArgumentOutOfRangeException>(() => media.ChildAt(EntityKey.Track(1), 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => media.ChildAt(EntityKey.Track(1), -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => media.ChildAt(EntityKey.Second(1, 2), 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => media.ChildAt(EntityKey.File, 1));
    }

    [Fact]
    public void An_outline_tree_over_the_media_view_expands_down_to_a_sample_and_back()
    {
        var snapshot = Snapshots.Open(MovieSpec.Of(Snapshots.Video(25, 100, 5)).Build());
        var tree = new OutlineTree(OutlineViews.Create(snapshot, OutlineView.Media));

        Assert.Equal(1, tree.RowCount);
        tree.Expand(EntityKey.File);
        tree.Expand(EntityKey.Track(1));
        tree.Expand(EntityKey.Second(1, 1));
        Assert.Equal(1 + 1 + 3 + 10, tree.RowCount);

        var change = tree.Reveal(EntityKey.Sample(1, 25), out var row);
        Assert.Equal(OutlineOutcome.Changed, change.Outcome);
        Assert.True(tree.TryRowAt(row, out var found));
        Assert.Equal(EntityKey.Sample(1, 25), found.Key);
        Assert.Equal(3, found.Depth);
        Assert.Null(tree.VerifySource());
    }
}
