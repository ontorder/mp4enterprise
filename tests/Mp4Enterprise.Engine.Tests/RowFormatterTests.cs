using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.Navigation;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

public sealed class RowFormatterTests
{
    private static SampleKind KindOf(int sample) => (sample % 5) switch { 0 => SampleKind.Idr, 2 => SampleKind.P, _ => SampleKind.B };

    private static readonly AnalyzerRegistry Fake = new([new FakeAnalyzer(KindOf)]);

    /// <summary>Twenty-five video samples of ten bytes, a tenth of a second each, a sync sample every five.</summary>
    private static byte[] Healthy() => MovieSpec.Of(Snapshots.Video(25, 100, 5)).Build();

    private static byte[] WithEmptySample()
    {
        var sizes = Enumerable.Repeat(10u, 25).ToArray();
        sizes[7] = 0;
        return MovieSpec.Of(Snapshots.Video(25, 100, 5).Table(Mp4Bytes.Stsz(sizes))).Build();
    }

    public static TheoryData<string> Fixtures() => MovieParserTests.Fixtures();

    // ---- one row of each kind ---------------------------------------------------------------------------------------

    [Fact]
    public void The_file_row_names_the_file_and_summarises_the_movie()
    {
        var data = Healthy();
        var cells = new RowFormatter(Snapshots.Open(data)).Cells(EntityKey.File);

        Assert.Equal("memory", cells.Label);
        Assert.Equal("0:00:02.500", cells.Time);
        Assert.Equal(CellText.Bytes(data.Length), cells.Size);
        Assert.Equal("brand isom, 1 track", cells.Info);
        Assert.Null(cells.Mark);
    }

    [Fact]
    public void The_file_row_of_a_file_without_a_movie_says_so()
    {
        var cells = new RowFormatter(Snapshots.Open(TestFiles.Join(TestFiles.Ftyp(), TestFiles.Box("mdat", new byte[100])))).Cells(EntityKey.File);

        Assert.Equal("brand isom, no movie box", cells.Info);
        Assert.Equal("", cells.Time);
    }

    [Fact]
    public void A_track_row_says_what_the_track_is_how_long_it_runs_and_how_much_it_carries()
    {
        var formatter = new RowFormatter(Snapshots.Open(MovieSpec.Of(Snapshots.Video(25, 100, 5), Snapshots.Audio(25, 100)).Build()));

        var video = formatter.Cells(EntityKey.Track(1));
        Assert.Equal("Track 1: Video", video.Label);
        Assert.Equal("0:00:02.500", video.Time);
        Assert.Equal("250", video.Size);
        Assert.Equal("avc1 96x64, 10 fps, 800 b/s", video.Info);

        var audio = formatter.Cells(EntityKey.Track(2));
        Assert.Equal("Track 2: Audio", audio.Label);
        Assert.Equal("mp4a 2 ch 44100 Hz, 800 b/s", audio.Info);
    }

    [Fact]
    public void A_track_row_shows_the_track_id_only_when_it_differs_from_the_position()
    {
        var formatter = new RowFormatter(Snapshots.Open(MovieSpec.Of(Snapshots.Video(10, 100, 5) with { TrackId = 7 }).Build()));

        Assert.Equal("Track 1: Video (ID 7)", formatter.Cells(EntityKey.Track(1)).Label);
    }

    [Fact]
    public void A_track_without_samples_says_so_instead_of_showing_zeros()
    {
        var formatter = new RowFormatter(Snapshots.Open(MovieSpec.Of(TrackSpec.Video() with { Tables = [] }).Build()));

        var cells = formatter.Cells(EntityKey.Track(1));
        Assert.Equal("", cells.Time);
        Assert.Equal("", cells.Size);
        Assert.Equal("avc1 96x64, no samples", cells.Info);
    }

    [Fact]
    public void A_second_row_counts_its_samples_and_bytes_and_the_bitrate_they_make()
    {
        var snapshot = Snapshots.Open(Healthy());
        var formatter = new RowFormatter(snapshot);

        var first = formatter.Cells(EntityKey.Second(1, 0));
        Assert.Equal("0:00:00", first.Label);
        Assert.Equal("", first.Time);
        Assert.Equal(Fmt.Dec(snapshot.IndexOf(1)!.Offset(0)), first.Offset);
        Assert.Equal("100", first.Size);
        Assert.Equal("10 samples, 2 sync samples, 800 b/s", first.Info);

        // The last second is only half there; its bitrate is over the half, not over a full second.
        var last = formatter.Cells(EntityKey.Second(1, 2));
        Assert.Equal("0:00:02", last.Label);
        Assert.Equal(Fmt.Dec(snapshot.IndexOf(1)!.Offset(20)), last.Offset);
        Assert.Equal("5 samples, 1 sync sample, 800 b/s", last.Info);
    }

    [Fact]
    public void A_group_row_shows_where_it_starts_what_it_holds_and_with_an_analysis_its_picture_pattern()
    {
        var plain = new RowFormatter(Snapshots.Open(Healthy())).Cells(EntityKey.Gop(1, 2));
        Assert.Equal("GOP 2", plain.Label);
        Assert.Equal("0:00:00.500", plain.Time);
        Assert.Equal("50", plain.Size);
        Assert.Equal("5 samples, 0.5 s", plain.Info);

        var analysed = new RowFormatter(Snapshots.Open(Healthy(), registry: Fake)).Cells(EntityKey.Gop(1, 2));
        Assert.Equal("5 samples, 0.5 s, IBPBB", analysed.Info);
    }

    [Fact]
    public void The_pattern_of_a_group_is_left_out_unless_every_sample_in_it_was_examined()
    {
        var registry = new AnalyzerRegistry([new FakeAnalyzer(KindOf, examined: i => i != 7)]);
        var formatter = new RowFormatter(Snapshots.Open(Healthy(), registry: registry));

        Assert.Equal("5 samples, 0.5 s, IBPBB", formatter.Cells(EntityKey.Gop(1, 1)).Info);
        Assert.Equal("5 samples, 0.5 s", formatter.Cells(EntityKey.Gop(1, 2)).Info);
    }

    [Fact]
    public void A_group_of_samples_before_the_first_sync_sample_is_called_leading_samples()
    {
        var track = Snapshots.Video(12, 100, 1).Table(Mp4Bytes.Stss(3, 8));
        var formatter = new RowFormatter(Snapshots.Open(MovieSpec.Of(track).Build()));

        var leading = formatter.Cells(EntityKey.Gop(1, 0));
        Assert.Equal("Leading samples", leading.Label);
        Assert.Equal("2 samples, 0.2 s", leading.Info);
        Assert.Equal("GOP 1", formatter.Cells(EntityKey.Gop(1, 1)).Label);
    }

    [Fact]
    public void A_sample_row_shows_its_kind_time_position_and_size()
    {
        var snapshot = Snapshots.Open(Healthy(), registry: Fake);
        var index = snapshot.IndexOf(1)!;
        var formatter = new RowFormatter(snapshot);

        var idr = formatter.Cells(EntityKey.Sample(1, 1));
        Assert.Equal("IDR 1", idr.Label);
        Assert.Equal("0:00:00.000", idr.Time);
        Assert.Equal(Fmt.Dec(index.Offset(0)), idr.Offset);
        Assert.Equal("10", idr.Size);
        Assert.Equal("sync, fake 0", idr.Info);
        Assert.Equal("idr", idr.Tag);

        var b = formatter.Cells(EntityKey.Sample(1, 2));
        Assert.Equal("B 2", b.Label);
        Assert.Equal("0:00:00.100", b.Time);
        Assert.Equal(Fmt.Dec(index.Offset(1)), b.Offset);
        Assert.Equal("fake 1", b.Info);
        Assert.Equal("b", b.Tag);

        Assert.Equal(("P 3", "p"), (formatter.Cells(EntityKey.Sample(1, 3)).Label, formatter.Cells(EntityKey.Sample(1, 3)).Tag));
    }

    [Fact]
    public void A_sample_nobody_examined_is_just_a_sample()
    {
        var plain = new RowFormatter(Snapshots.Open(Healthy())).Cells(EntityKey.Sample(1, 2));
        Assert.Equal("Sample 2", plain.Label);
        Assert.Equal("", plain.Info);
        Assert.Equal("", plain.Tag);

        var registry = new AnalyzerRegistry([new FakeAnalyzer(KindOf, examined: i => i < 10)]);
        var partial = new RowFormatter(Snapshots.Open(Healthy(), registry: registry));
        Assert.Equal("B 2", partial.Cells(EntityKey.Sample(1, 2)).Label);
        Assert.Equal("Sample 11", partial.Cells(EntityKey.Sample(1, 11)).Label);
        Assert.Equal("", partial.Cells(EntityKey.Sample(1, 11)).Tag);
    }

    [Fact]
    public void A_sample_row_mentions_a_presentation_time_or_a_duration_only_when_they_are_unusual()
    {
        var track = Snapshots.Video(25, 100, 5).Table(Mp4Bytes.Ctts(0, (25, 200))).Timed((24, 100), (1, 150))
            .Table(Mp4Bytes.Stsz(Enumerable.Repeat(10u, 25).ToArray()));
        var formatter = new RowFormatter(Snapshots.Open(MovieSpec.Of(track).Build()));

        Assert.Equal("sync, pts 0:00:00.200", formatter.Cells(EntityKey.Sample(1, 1)).Info);
        Assert.Equal("pts 0:00:02.600, duration 150 ms", formatter.Cells(EntityKey.Sample(1, 25)).Info);
    }

    [Fact]
    public void An_all_sync_track_does_not_call_every_sample_a_sync_sample()
    {
        var formatter = new RowFormatter(Snapshots.Open(MovieSpec.Of(Snapshots.Audio(10, 100)).Build()));

        Assert.Equal("", formatter.Cells(EntityKey.Sample(1, 4)).Info);
        Assert.Equal("10 samples, 800 b/s", formatter.Cells(EntityKey.Second(1, 0)).Info);
    }

    [Fact]
    public void A_box_row_gives_its_type_place_size_and_what_the_parsers_understood_of_it()
    {
        var snapshot = Snapshots.Open(Healthy());
        var formatter = new RowFormatter(snapshot);
        OutlineCells Of(string type) => formatter.Cells(EntityKey.Box(snapshot.Tree.Nodes.First(n => n.Type == type).Index));

        var ftyp = Of("ftyp");
        Assert.Equal("ftyp", ftyp.Label);
        Assert.Equal("0", ftyp.Offset);
        Assert.Equal("brand isom", ftyp.Info);

        Assert.Equal("1 track", Of("moov").Info);
        Assert.Equal("timescale 1000, 2.5 s", Of("mvhd").Info);
        Assert.Equal("track ID 1, 96x64, enabled", Of("tkhd").Info);
        Assert.Equal("vide", Of("hdlr").Info);
        Assert.Equal("avc1", Of("stsd").Info);
        Assert.Equal("1 entry", Of("stts").Info);
        Assert.Equal("25 samples", Of("stsz").Info);
        Assert.Equal("1 chunk", Of("stco").Info);
        Assert.Equal("5 entries", Of("stss").Info);
        Assert.Equal("3 boxes", Of("mdia").Info);
        Assert.StartsWith("mdat", Of("mdat").Label);
    }

    [Fact]
    public void A_box_that_runs_past_the_end_of_the_file_says_how_far()
    {
        var data = Healthy();
        var cut = data[..^200];
        var snapshot = Snapshots.Open(cut);
        var mdat = snapshot.Tree.Nodes.First(n => n.Type == "mdat");
        Assert.True(mdat.IsCut);

        var cells = new RowFormatter(snapshot).Cells(EntityKey.Box(mdat.Index));
        Assert.StartsWith("cut: declares 1008 bytes, 808 present", cells.Info);
        Assert.Equal("808", cells.Size);
    }

    // ---- marks ------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_finding_about_a_sample_marks_the_sample_and_the_groups_around_it_but_not_their_neighbours()
    {
        var snapshot = Snapshots.Open(WithEmptySample());
        var formatter = new RowFormatter(snapshot);
        Assert.Contains(snapshot.Listed, f => f.RuleId == TableRules.SampleSizeZero.Id && f.Subject == EntityKey.Sample(1, 8));

        Assert.Equal(Severity.Warning, formatter.Cells(EntityKey.Sample(1, 8)).Mark);
        Assert.Null(formatter.Cells(EntityKey.Sample(1, 7)).Mark);
        Assert.Null(formatter.Cells(EntityKey.Sample(1, 9)).Mark);
        Assert.Equal(Severity.Warning, formatter.Cells(EntityKey.Second(1, 0)).Mark);
        Assert.Null(formatter.Cells(EntityKey.Second(1, 1)).Mark);
        Assert.Equal(Severity.Warning, formatter.Cells(EntityKey.Gop(1, 2)).Mark);
        Assert.Null(formatter.Cells(EntityKey.Gop(1, 1)).Mark);
        Assert.Null(formatter.Cells(EntityKey.Gop(1, 3)).Mark);
        Assert.Equal(Severity.Warning, formatter.Cells(EntityKey.Track(1)).Mark);
        Assert.Equal(Severity.Warning, formatter.Cells(EntityKey.File).Mark);
    }

    [Fact]
    public void A_finding_about_a_box_marks_the_box_and_everything_that_contains_it_but_nothing_beside_it()
    {
        var snapshot = Snapshots.Open(MovieSpec.Of(Snapshots.Video(25, 100, 5) with { MdhdDuration = 9999 }).Build());
        var formatter = new RowFormatter(snapshot);
        var tree = snapshot.Tree;
        var finding = snapshot.Listed.First(f => f.Subject.Kind == EntityKind.Box && tree[(int)f.Subject.A].Type == "mdhd");
        var mdhd = (int)finding.Subject.A;

        Assert.Equal(finding.Severity, formatter.Cells(EntityKey.Box(mdhd)).Mark);
        for (var up = tree[mdhd].ParentIndex; up >= 0; up = tree[up].ParentIndex)
            Assert.True(formatter.Cells(EntityKey.Box(up)).Mark >= finding.Severity, $"{tree[up].Type} does not show what is inside it.");
        Assert.Null(formatter.Cells(EntityKey.Box(tree.Nodes.First(n => n.Type == "hdlr").Index)).Mark);
        Assert.Null(formatter.Cells(EntityKey.Box(tree.Nodes.First(n => n.Type == "ftyp").Index)).Mark);
        Assert.True(formatter.Cells(EntityKey.Track(1)).Mark >= finding.Severity);
    }

    [Fact]
    public void A_healthy_movie_carries_no_marks_anywhere()
    {
        var snapshot = Snapshots.Open(Healthy());
        var formatter = new RowFormatter(snapshot);

        foreach (var view in new[] { OutlineView.Media, OutlineView.Gop, OutlineView.Boxes })
            foreach (var key in Walk(OutlineViews.Create(snapshot, view), 500))
                Assert.True(formatter.Cells(key).Mark is null, $"{view}: {key} is marked.");
    }

    [Fact]
    public void A_finding_row_shows_the_message_the_time_it_is_about_the_rule_and_its_kind_of_basis()
    {
        var snapshot = Snapshots.Open(WithEmptySample());
        var position = snapshot.Listed.ToList().FindIndex(f => f.RuleId == TableRules.SampleSizeZero.Id);
        var finding = snapshot.Listed[position];
        var cells = new RowFormatter(snapshot).Cells(EntityKey.FindingRow(position));

        Assert.Equal(finding.Message, cells.Label);
        Assert.Equal("0:00:00.700", cells.Time);
        Assert.Equal(Fmt.Dec(finding.Offset!.Value), cells.Offset);
        Assert.Equal(TableRules.SampleSizeZero.Id, cells.Info);
        Assert.Equal(finding.Severity, cells.Mark);
        Assert.Equal(finding.Basis.ToString().ToLowerInvariant(), cells.Tag);
    }

    // ---- bounds and hostile input -----------------------------------------------------------------------------------

    [Fact]
    public void A_run_too_long_to_add_up_leaves_its_size_blank_instead_of_costing_a_pass_over_all_of_it()
    {
        const int samples = 120_000;
        var track = Snapshots.Video(samples, 1, samples) with { TimeScale = 1_000_000 };
        var formatter = new RowFormatter(Snapshots.Open(MovieSpec.Of(track).Build()));

        var second = formatter.Cells(EntityKey.Second(1, 0));
        Assert.Equal("", second.Size);
        Assert.Equal("120000 samples", second.Info);

        var gop = formatter.Cells(EntityKey.Gop(1, 1));
        Assert.Equal("", gop.Size);
        Assert.Equal("120000 samples, 0.12 s", gop.Info);
    }

    [Fact]
    public void Keys_from_somewhere_else_read_as_empty_rows_and_never_throw()
    {
        var formatter = new RowFormatter(Snapshots.Open(Healthy(), registry: Fake));
        EntityKey[] strangers =
        [
            EntityKey.Track(0), EntityKey.Track(9), EntityKey.Track(-1), EntityKey.Sample(1, 0), EntityKey.Sample(1, 26),
            EntityKey.Sample(7, 1), EntityKey.Sample(1, long.MaxValue), EntityKey.Second(1, 99), EntityKey.Second(1, -1), EntityKey.Second(5, 0),
            EntityKey.Gop(1, 99), EntityKey.Gop(0, 1), EntityKey.Box(-1), EntityKey.Box(100_000), EntityKey.Box(int.MaxValue),
            EntityKey.FindingRow(-1), EntityKey.FindingRow(100_000), EntityKey.Chunk(1, 1), EntityKey.Gap(10), EntityKey.Gap(-1)
        ];

        foreach (var stranger in strangers)
        {
            var cells = formatter.Cells(stranger);
            Assert.False(string.IsNullOrEmpty(cells.Label), stranger.ToString());
            Assert.Equal(("", "", "", "", null), (cells.Time, cells.Offset, cells.Size, cells.Info, cells.Mark));
        }
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Every_row_of_every_view_of_every_fixture_has_text_and_none_of_it_is_unsafe(string fixture)
    {
        var snapshot = Snapshots.Open(TestFiles.FixtureBytes(fixture), registry: Fake);
        AssertRowsAreSound(snapshot, fixture);
    }

    [Fact]
    public void Damaged_files_give_rows_that_are_just_as_sound()
    {
        var original = TestFiles.FixtureBytes("avc_aac_bframes.mp4");
        var moov = Snapshots.Open(original).Tree.Nodes.First(n => n.Type == "moov");
        var random = new Random(20260802);

        for (var round = 0; round < 40; round++)
        {
            var data = (byte[])original.Clone();
            for (var flips = random.Next(1, 6); flips > 0; flips--) data[random.Next((int)moov.PayloadOffset, (int)moov.End)] = (byte)random.Next(256);
            AssertRowsAreSound(Snapshots.Open(data, registry: Fake), $"round {round}");
        }
    }

    private static void AssertRowsAreSound(MediaSnapshot snapshot, string context)
    {
        var formatter = new RowFormatter(snapshot);
        foreach (var view in new[] { OutlineView.Media, OutlineView.Gop, OutlineView.Boxes, OutlineView.Findings })
        {
            foreach (var key in Walk(OutlineViews.Create(snapshot, view), 3000))
            {
                var cells = formatter.Cells(key);
                var where = $"{context}, {view}: {key}";
                Assert.False(string.IsNullOrWhiteSpace(cells.Label), where);
                foreach (var text in new[] { cells.Label, cells.Time, cells.Offset, cells.Size, cells.Info, cells.Tag })
                {
                    if (text.Any(char.IsControl)) Assert.Fail($"{where} has control characters in '{text}'.");
                    if (text.Length > 245) Assert.Fail($"{where} has a text of {text.Length} characters.");
                }
                // A row that a view lists has something to say besides its name.
                if (cells.Time.Length == 0 && cells.Offset.Length == 0 && cells.Size.Length == 0 && cells.Info.Length == 0 && cells.Mark is null)
                    Assert.Fail($"{where} is empty: '{cells.Label}'.");
            }
        }
    }

    /// <summary>Breadth first from the roots, the first rows and the last row of every list, so both ends of a long one are met.</summary>
    internal static IEnumerable<EntityKey> Walk(IOutlineSource source, int limit, int perNode = 30)
    {
        var queue = new Queue<EntityKey>();
        for (long i = 0; i < Math.Min(source.RootCount, perNode); i++) queue.Enqueue(source.RootAt(i));
        if (source.RootCount > perNode) queue.Enqueue(source.RootAt(source.RootCount - 1));

        for (var seen = 0; queue.Count > 0 && seen < limit; seen++)
        {
            var key = queue.Dequeue();
            yield return key;
            var count = source.ChildCount(key);
            for (long i = 0; i < Math.Min(count, perNode); i++) queue.Enqueue(source.ChildAt(key, i));
            if (count > perNode) queue.Enqueue(source.ChildAt(key, count - 1));
        }
    }
}
