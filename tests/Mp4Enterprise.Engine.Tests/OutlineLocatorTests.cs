using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Navigation;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

public sealed class OutlineLocatorTests
{
    private static readonly OutlineView[] Views = [OutlineView.Media, OutlineView.Gop, OutlineView.Boxes, OutlineView.Findings];

    private static byte[] Healthy() => MovieSpec.Of(Snapshots.Video(25, 100, 5)).Build();

    private static MediaSnapshot Open(byte[]? data = null) => Snapshots.Open(data ?? Healthy());

    private static OutlineTarget Resolve(MediaSnapshot snapshot, OutlineView view, EntityKey key) =>
        OutlineLocator.Resolve(snapshot, view, key) ?? throw new Xunit.Sdk.XunitException($"{key} has no place in {view}.");

    private static EntityKey BoxOf(MediaSnapshot snapshot, string type) => EntityKey.Box(snapshot.Tree.Nodes.First(n => n.Type == type).Index);

    /// <summary>The key can be shown in the view: a tree over the view opens everything above it and finds it in the row it reports.</summary>
    private static void AssertReachable(MediaSnapshot snapshot, OutlineView view, EntityKey key, string context)
    {
        var tree = new OutlineTree(OutlineViews.Create(snapshot, view));
        var change = tree.Reveal(key, out var row);
        if (change.Outcome is not (OutlineOutcome.Changed or OutlineOutcome.NoChange)) Assert.Fail($"{context}: {key} cannot be revealed in {view}: {change.Outcome}.");
        if (!tree.TryRowAt(row, out var found) || found.Key != key) Assert.Fail($"{context}: the row {row} of {view} is not {key}.");
    }

    // ---- timeline views ---------------------------------------------------------------------------------------------

    [Fact]
    public void In_the_media_view_what_has_a_row_is_found_exactly_and_the_rest_by_its_first_sample()
    {
        var snapshot = Open();

        Assert.Equal(new OutlineTarget(EntityKey.File, true), Resolve(snapshot, OutlineView.Media, EntityKey.File));
        Assert.Equal(new OutlineTarget(EntityKey.Track(1), true), Resolve(snapshot, OutlineView.Media, EntityKey.Track(1)));
        Assert.Equal(new OutlineTarget(EntityKey.Second(1, 1), true), Resolve(snapshot, OutlineView.Media, EntityKey.Second(1, 1)));
        Assert.Equal(new OutlineTarget(EntityKey.Sample(1, 12), true), Resolve(snapshot, OutlineView.Media, EntityKey.Sample(1, 12)));
        Assert.Equal(new OutlineTarget(EntityKey.Sample(1, 11), false), Resolve(snapshot, OutlineView.Media, EntityKey.Gop(1, 3)));
        Assert.Equal(new OutlineTarget(EntityKey.Sample(1, 1), false), Resolve(snapshot, OutlineView.Media, EntityKey.Chunk(1, 1)));
    }

    [Fact]
    public void In_the_gop_view_a_second_is_found_by_its_first_sample()
    {
        var snapshot = Open();

        Assert.Equal(new OutlineTarget(EntityKey.Gop(1, 2), true), Resolve(snapshot, OutlineView.Gop, EntityKey.Gop(1, 2)));
        Assert.Equal(new OutlineTarget(EntityKey.Sample(1, 11), false), Resolve(snapshot, OutlineView.Gop, EntityKey.Second(1, 1)));
    }

    [Fact]
    public void Things_the_timeline_does_not_hold_are_shown_at_the_track_or_file_they_belong_to()
    {
        var snapshot = Open();

        Assert.Equal(new OutlineTarget(EntityKey.Track(1), false), Resolve(snapshot, OutlineView.Media, BoxOf(snapshot, "stco")));
        Assert.Equal(new OutlineTarget(EntityKey.File, false), Resolve(snapshot, OutlineView.Media, BoxOf(snapshot, "ftyp")));
        Assert.Equal(new OutlineTarget(EntityKey.File, false), Resolve(snapshot, OutlineView.Media, BoxOf(snapshot, "moov")));
        Assert.Equal(new OutlineTarget(EntityKey.File, false), Resolve(snapshot, OutlineView.Gop, EntityKey.Gap(100)));
    }

    [Fact]
    public void A_finding_is_shown_where_its_subject_is_and_never_claims_to_be_the_row_itself()
    {
        var sizes = Enumerable.Repeat(10u, 25).ToArray();
        sizes[7] = 0;
        var snapshot = Open(MovieSpec.Of(Snapshots.Video(25, 100, 5).Table(Mp4Bytes.Stsz(sizes))).Build());
        var position = snapshot.Listed.ToList().FindIndex(f => f.Subject == EntityKey.Sample(1, 8));
        Assert.True(position >= 0);

        Assert.Equal(new OutlineTarget(EntityKey.Sample(1, 8), false), Resolve(snapshot, OutlineView.Media, EntityKey.FindingRow(position)));
        Assert.Equal(new OutlineTarget(EntityKey.Sample(1, 8), false), Resolve(snapshot, OutlineView.Gop, EntityKey.FindingRow(position)));
    }

    // ---- box view ---------------------------------------------------------------------------------------------------

    [Fact]
    public void In_the_box_view_a_box_is_itself_and_a_track_is_its_trak_box()
    {
        var snapshot = Open();
        var trak = BoxOf(snapshot, "trak");

        Assert.Equal(new OutlineTarget(trak, true), Resolve(snapshot, OutlineView.Boxes, trak));
        Assert.Equal(new OutlineTarget(trak, true), Resolve(snapshot, OutlineView.Boxes, EntityKey.Track(1)));
        Assert.Equal(new OutlineTarget(EntityKey.File, true), Resolve(snapshot, OutlineView.Boxes, EntityKey.File));
    }

    [Fact]
    public void In_the_box_view_media_data_is_shown_at_the_innermost_box_holding_its_first_byte()
    {
        var snapshot = Open();
        var mdat = BoxOf(snapshot, "mdat");

        foreach (var key in new[] { EntityKey.Sample(1, 1), EntityKey.Sample(1, 25), EntityKey.Chunk(1, 1), EntityKey.Second(1, 2), EntityKey.Gop(1, 3) })
            Assert.Equal(new OutlineTarget(mdat, false), Resolve(snapshot, OutlineView.Boxes, key));
    }

    [Fact]
    public void A_sample_stored_beyond_the_last_box_is_shown_at_the_box_before_it()
    {
        var snapshot = Open(MovieSpec.Of(Snapshots.Video(25, 100, 5).Chunks(50_000)).Build());
        var last = EntityKey.Box(snapshot.Tree.TopLevel().Last());

        Assert.Equal(new OutlineTarget(last, false), Resolve(snapshot, OutlineView.Boxes, EntityKey.Sample(1, 1)));
    }

    [Fact]
    public void A_gap_is_exact_only_when_a_box_really_contains_the_offset()
    {
        var data = Healthy();
        var snapshot = Open(data);
        var ftyp = BoxOf(snapshot, "ftyp");
        var last = EntityKey.Box(snapshot.Tree.TopLevel().Last());

        Assert.Equal(new OutlineTarget(ftyp, true), Resolve(snapshot, OutlineView.Boxes, EntityKey.Gap(5)));
        Assert.Equal(new OutlineTarget(last, false), Resolve(snapshot, OutlineView.Boxes, EntityKey.Gap(data.Length + 100)));
        Assert.Equal(new OutlineTarget(EntityKey.File, false), Resolve(snapshot, OutlineView.Boxes, EntityKey.Gap(-5)));
    }

    [Fact]
    public void In_the_box_view_a_finding_goes_to_its_subject_and_otherwise_to_the_place_it_names()
    {
        var snapshot = Open(MovieSpec.Of(Snapshots.Video(25, 100, 5) with { MdhdDuration = 9999 }).Build());
        var position = snapshot.Listed.ToList().FindIndex(f => f.Subject.Kind == EntityKind.Box && snapshot.Tree[(int)f.Subject.A].Type == "mdhd");
        Assert.True(position >= 0);

        Assert.Equal(new OutlineTarget(snapshot.Listed[position].Subject, false), Resolve(snapshot, OutlineView.Boxes, EntityKey.FindingRow(position)));
    }

    // ---- finding view -----------------------------------------------------------------------------------------------

    [Fact]
    public void In_the_finding_view_a_finding_is_itself_and_anything_else_is_its_first_finding()
    {
        var sizes = Enumerable.Repeat(10u, 25).ToArray();
        sizes[7] = 0;
        var snapshot = Open(MovieSpec.Of(Snapshots.Video(25, 100, 5).Table(Mp4Bytes.Stsz(sizes))).Build());
        var position = snapshot.Listed.ToList().FindIndex(f => f.Subject == EntityKey.Sample(1, 8));

        Assert.Equal(new OutlineTarget(EntityKey.FindingRow(0), true), Resolve(snapshot, OutlineView.Findings, EntityKey.FindingRow(0)));
        Assert.Equal(new OutlineTarget(EntityKey.FindingRow(position), false), Resolve(snapshot, OutlineView.Findings, EntityKey.Sample(1, 8)));
        Assert.Null(OutlineLocator.Resolve(snapshot, OutlineView.Findings, EntityKey.Sample(1, 3)));
        Assert.Null(OutlineLocator.Resolve(snapshot, OutlineView.Findings, EntityKey.File));
    }

    [Fact]
    public void A_healthy_file_has_nothing_to_show_in_the_finding_view()
    {
        var snapshot = Open();

        Assert.Empty(snapshot.Listed);
        Assert.Null(OutlineLocator.Resolve(snapshot, OutlineView.Findings, EntityKey.Track(1)));
        Assert.Null(OutlineLocator.Resolve(snapshot, OutlineView.Findings, EntityKey.FindingRow(0)));
    }

    // ---- every answer can be shown ----------------------------------------------------------------------------------

    private static IEnumerable<(string Name, byte[] Data)> Damaged()
    {
        var sizes = Enumerable.Repeat(10u, 25).ToArray();
        sizes[7] = 0;
        yield return ("empty sample", MovieSpec.Of(Snapshots.Video(25, 100, 5).Table(Mp4Bytes.Stsz(sizes))).Build());
        yield return ("mdhd duration", MovieSpec.Of(Snapshots.Video(25, 100, 5) with { MdhdDuration = 9999 }).Build());
        yield return ("chunk beyond the file", MovieSpec.Of(Snapshots.Video(25, 100, 5).Chunks(50_000), Snapshots.Audio(25, 100)).Build());
        yield return ("cut file", Healthy()[..^200]);
        yield return ("no movie box", TestFiles.Join(TestFiles.Ftyp(), TestFiles.Box("mdat", new byte[100])));
        yield return ("empty file", []);
        yield return ("not a movie", new byte[300]);
        foreach (var fixture in new[] { "avc_aac_bframes.mp4", "avc_vfr_gaps.mp4" })
        {
            var original = TestFiles.FixtureBytes(fixture);
            var moov = Open(original).Tree.Nodes.First(n => n.Type == "moov");
            var random = new Random(fixture.Length);
            for (var round = 0; round < 12; round++)
            {
                var data = (byte[])original.Clone();
                for (var flips = random.Next(1, 6); flips > 0; flips--) data[random.Next((int)moov.PayloadOffset, (int)moov.End)] = (byte)random.Next(256);
                yield return ($"{fixture}, round {round}", data);
            }
        }
    }

    [Fact]
    public void Every_finding_can_be_followed_into_every_view_and_the_row_it_leads_to_exists()
    {
        var followed = 0;
        foreach (var (name, data) in Damaged())
        {
            var snapshot = Open(data);
            for (var i = 0; i < Math.Min(snapshot.Listed.Count, 60); i++)
            {
                foreach (var view in Views)
                {
                    var context = $"{name}, finding {i} ({snapshot.Listed[i].RuleId})";
                    var target = Resolve(snapshot, view, EntityKey.FindingRow(i));
                    if (view == OutlineView.Findings) Assert.Equal(new OutlineTarget(EntityKey.FindingRow(i), true), target);
                    else Assert.False(target.Exact, context);
                    AssertReachable(snapshot, view, target.Key, context);
                    followed++;
                }
            }
        }
        Assert.True(followed > 100, $"Only {followed} findings were followed.");
    }

    [Fact]
    public void Every_track_box_and_sample_can_be_followed_into_every_view_where_it_has_a_place()
    {
        var snapshot = Open(MovieSpec.Of(Snapshots.Video(25, 100, 5), Snapshots.Audio(25, 100)).Build());
        List<EntityKey> keys = [EntityKey.File, EntityKey.Track(1), EntityKey.Track(2), EntityKey.Second(1, 1), EntityKey.Gop(1, 2), EntityKey.Chunk(2, 1)];
        keys.AddRange(Enumerable.Range(0, snapshot.Tree.Count).Select(i => EntityKey.Box(i)));
        keys.AddRange([EntityKey.Sample(1, 1), EntityKey.Sample(1, 25), EntityKey.Sample(2, 13)]);

        foreach (var view in Views)
        {
            foreach (var key in keys)
            {
                var target = OutlineLocator.Resolve(snapshot, view, key);
                if (target is null) continue;
                AssertReachable(snapshot, view, target.Value.Key, $"{key} in {view}");
                if (!target.Value.Exact) continue;
                // A track has no row of its own in the box view: its trak box is its row.
                var expected = key.Kind == EntityKind.Track && view == OutlineView.Boxes ? EntityKey.Box(snapshot.TrackAt(key.TrackOrdinal)!.TrakBoxIndex) : key;
                Assert.Equal(expected, target.Value.Key);
            }
        }
    }

    [Fact]
    public void Keys_from_somewhere_else_have_no_place_and_never_throw()
    {
        var snapshot = Open();
        EntityKey[] strangers =
        [
            EntityKey.Track(0), EntityKey.Track(9), EntityKey.Track(-1), EntityKey.Sample(1, 0), EntityKey.Sample(1, 26), EntityKey.Sample(7, 1),
            EntityKey.Sample(1, long.MaxValue), EntityKey.Second(1, 99), EntityKey.Second(1, -1), EntityKey.Gop(1, 99), EntityKey.Gop(0, 1),
            EntityKey.Chunk(1, 2), EntityKey.Chunk(1, 0), EntityKey.Chunk(3, 1), EntityKey.Box(-1), EntityKey.Box(100_000),
            EntityKey.FindingRow(-1), EntityKey.FindingRow(100_000)
        ];

        foreach (var view in Views)
            foreach (var stranger in strangers)
                Assert.Null(OutlineLocator.Resolve(snapshot, view, stranger));
    }

    [Fact]
    public void An_unknown_view_has_no_places()
    {
        Assert.Null(OutlineLocator.Resolve(Open(), (OutlineView)99, EntityKey.File));
    }

    // ---- which view ---------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(EntityKind.Box, "Media", "Boxes")]
    [InlineData(EntityKind.Gap, "Gop", "Boxes")]
    [InlineData(EntityKind.Finding, "Media", "Findings")]
    [InlineData(EntityKind.Gop, "Media", "Gop")]
    [InlineData(EntityKind.Sample, "Gop", "Gop")]
    [InlineData(EntityKind.Sample, "Media", "Media")]
    [InlineData(EntityKind.Sample, "Boxes", "Media")]
    [InlineData(EntityKind.Second, "Findings", "Media")]
    [InlineData(EntityKind.Track, "Gop", "Gop")]
    [InlineData(EntityKind.File, "Boxes", "Boxes")]
    public void An_entity_is_shown_in_the_current_view_when_it_can_be_and_in_its_own_otherwise(EntityKind kind, string current, string expected)
    {
        var key = new EntityKey(kind, 0, 0);

        Assert.Equal(Enum.Parse<OutlineView>(expected), OutlineLocator.BestView(key, Enum.Parse<OutlineView>(current)));
    }
}
