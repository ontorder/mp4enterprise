using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Features.OpenMedia;

namespace Mp4Enterprise.Engine.Tests;

public sealed class TrackStatisticsTests
{
    private static TrackStatistics StatsOf(byte[] movie, int track = 1)
    {
        var analyzed = TestPipeline.Run(movie);
        return TrackStatistics.Build(analyzed.Index.Tracks[track - 1]);
    }

    private static SampleGroups SecondsOf(byte[] movie)
    {
        var analyzed = TestPipeline.Run(movie);
        return SampleGroups.BySecond(analyzed.Index.Tracks[0].Index);
    }

    private static TrackSpec Samples(int count, uint delta, Func<int, uint> size, params uint[] sync) =>
        TrackSpec.Video()
            .Timed(((uint)count, delta))
            .Table(Mp4Bytes.Stsc((1, (uint)count, 1)))
            .Table(Mp4Bytes.Stsz(Enumerable.Range(0, count).Select(size).ToArray()))
            .Table(Mp4Bytes.Stss(sync));

    [Fact]
    public void A_regular_track_reports_exact_rate_bitrate_and_size()
    {
        var stats = StatsOf(new MovieSpec { Tracks = [TrackSpec.Video()] }.Build());

        Assert.Equal(10, stats.Samples);
        Assert.Equal(1000UL, stats.Bytes);
        Assert.Equal(1.0, stats.DurationSeconds);
        Assert.Equal(RateClass.Constant, stats.Rate);
        Assert.False(stats.RateRounded);
        Assert.Equal(100u, stats.ModalDelta);
        Assert.Equal(10.0, stats.ModalRate);
        Assert.Equal(8000.0, stats.AverageBitrate);
        Assert.Equal(8000.0, stats.PeakBitrate);
        Assert.Equal(100u, stats.SmallestSample);
        Assert.Equal(100u, stats.LargestSample);
        Assert.Equal(1, stats.SyncSamples);
        Assert.False(stats.HasReordering);
    }

    [Fact]
    public void The_peak_bitrate_is_the_busiest_whole_second_of_decode_time()
    {
        var spec = Samples(20, 100, i => i < 10 ? 100u : 300u, 1);
        var stats = StatsOf(new MovieSpec { Tracks = [spec], MdatSize = 4000 }.Build());

        Assert.Equal(24000.0, stats.PeakBitrate);
        Assert.Equal(1, stats.PeakSecond);
        Assert.Equal(16000.0, stats.AverageBitrate);
    }

    [Fact]
    public void Different_sample_durations_make_the_rate_variable()
    {
        var stats = StatsOf(new MovieSpec { Tracks = [TrackSpec.Video().Timed((5, 100), (5, 200))] }.Build());
        Assert.Equal(RateClass.Variable, stats.Rate);
    }

    [Fact]
    public void Durations_that_differ_by_one_tick_look_like_a_rounded_constant_rate()
    {
        var spec = TrackSpec.Video() with { TimeScale = 600 };
        var stats = StatsOf(new MovieSpec { Tracks = [spec.Timed((4, 20), (3, 21), (3, 20))] }.Build());

        Assert.Equal(RateClass.Constant, stats.Rate);
        Assert.True(stats.RateRounded);
        Assert.Equal(20u, stats.ModalDelta);
    }

    [Fact]
    public void A_composition_offset_that_puts_a_later_sample_first_is_a_reordering()
    {
        var spec = TrackSpec.Video().Table(Mp4Bytes.Ctts(0, (2, 200), (2, 0), (6, 0)));
        var stats = StatsOf(new MovieSpec { Tracks = [spec] }.Build());

        Assert.True(stats.HasReordering);
        Assert.Equal(0.1, stats.ReorderSeconds, 6);
    }

    [Fact]
    public void Group_statistics_ignore_the_last_group_because_the_end_of_the_track_cuts_it_short()
    {
        var spec = Samples(25, 100, _ => 100, 1, 11, 21);
        var stats = StatsOf(new MovieSpec { Tracks = [spec], MdatSize = 4000 }.Build());

        Assert.NotNull(stats.Gop);
        Assert.Equal(3, stats.Gop!.Count);
        Assert.Equal(10, stats.Gop.MinLength);
        Assert.Equal(10, stats.Gop.MaxLength);
        Assert.True(stats.Gop.Regular);
        Assert.Equal(1.0, stats.Gop.AverageSeconds);
    }

    [Fact]
    public void Seconds_group_samples_by_decode_time_and_skip_empty_seconds()
    {
        var spec = TrackSpec.Video().Timed((1, 100), (1, 5000), (1, 100));
        var seconds = SecondsOf(new MovieSpec { Tracks = [spec.Table(Mp4Bytes.Stsz(100, 100, 100)).Table(Mp4Bytes.Stsc((1, 3, 1)))] }.Build());

        Assert.Equal(2, seconds.Count);
        Assert.Equal(0, seconds.Label(0));
        Assert.Equal(5, seconds.Label(1));
        Assert.Equal(3, seconds.SampleCount);
        Assert.Equal(2, seconds.SamplesIn(0));
        Assert.Equal(1, seconds.SamplesIn(1));
        Assert.Equal(1, seconds.GroupOf(2));
        Assert.Equal(1, seconds.IndexOfLabel(5));
        Assert.Equal(-1, seconds.IndexOfLabel(3));
        Assert.Equal(-1, seconds.GroupOf(3));
    }

    [Fact]
    public void Every_sample_belongs_to_exactly_one_second()
    {
        var movie = new MovieSpec { Tracks = [Samples(95, 250, _ => 10, 1, 40, 80)], MdatSize = 4000 }.Build();
        var analyzed = TestPipeline.Run(movie);
        var index = analyzed.Index.Tracks[0].Index;
        var seconds = SampleGroups.BySecond(index);

        var total = 0;
        for (var g = 0; g < seconds.Count; g++)
        {
            Assert.True(seconds.SamplesIn(g) > 0);
            for (var i = seconds.First(g); i < seconds.End(g); i++)
            {
                Assert.Equal(g, seconds.GroupOf(i));
                Assert.Equal(seconds.Label(g), index.Dts(i) / index.TimeScale);
            }
            total += seconds.SamplesIn(g);
        }
        Assert.Equal(95, total);
    }

    [Fact]
    public void Groups_of_pictures_start_at_sync_samples_and_a_track_of_only_sync_samples_has_no_groups()
    {
        var gops = SampleGroups.ByGop(TestPipeline.Run(new MovieSpec { Tracks = [Samples(10, 100, _ => 100, 1, 6)] }.Build()).Index.Tracks[0].Index);
        Assert.Equal(2, gops.Count);
        Assert.Equal(1, gops.Label(0));
        Assert.Equal(2, gops.Label(1));
        Assert.Equal(5, gops.First(1));
        Assert.Equal(1, gops.GroupOf(7));
        Assert.False(gops.HasLeadingRun);
        Assert.False(gops.IsFlat);

        var audio = SampleGroups.ByGop(TestPipeline.Run(new MovieSpec { Tracks = [TrackSpec.Audio(0)] }.Build()).Index.Tracks[0].Index);
        Assert.True(audio.IsFlat);
        Assert.Equal(0, audio.Count);
    }

    [Fact]
    public void Samples_before_the_first_sync_sample_form_a_leading_run_labelled_zero()
    {
        var gops = SampleGroups.ByGop(TestPipeline.Run(new MovieSpec { Tracks = [Samples(10, 100, _ => 100, 4)] }.Build()).Index.Tracks[0].Index);

        Assert.True(gops.HasLeadingRun);
        Assert.Equal(2, gops.Count);
        Assert.Equal(0, gops.Label(0));
        Assert.Equal(1, gops.Label(1));
        Assert.Equal(3, gops.First(1));
        Assert.Equal(10, gops.SampleCount);
    }
}
