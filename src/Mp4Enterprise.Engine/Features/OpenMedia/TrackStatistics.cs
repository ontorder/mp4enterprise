using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Formats.IsoBmff;

namespace Mp4Enterprise.Engine.Features.OpenMedia;

internal enum RateClass : byte
{
    /// <summary>Too few samples, or no usable timescale.</summary>
    Unknown,
    /// <summary>Every sample lasts the same time (apart from the last one, which writers often leave short or long).</summary>
    Constant,
    /// <summary>Sample durations differ, the sign of variable frame rate or of timestamps that were rounded unevenly.</summary>
    Variable
}

/// <summary>Group-of-pictures structure read from the sync sample table. Lengths are in samples, durations in seconds of decode time.</summary>
internal sealed record GopStatistics(int Count, int MinLength, int MaxLength, double AverageLength, bool Regular,
    double MinSeconds, double MaxSeconds, double AverageSeconds);

/// <summary>
/// What the sample tables say about one track, independent of its codec: size, rate, bitrate, sync structure and
/// reordering. Everything is derived from the index in one pass and is exact for the samples the index holds; when the
/// index is partial the numbers describe that part only.
/// </summary>
internal sealed record TrackStatistics(int Track, int Samples, ulong Bytes, double DurationSeconds)
{
    public uint TimeScale { get; init; }
    public RateClass Rate { get; init; }
    /// <summary>The most common sample duration in timescale ticks (0 when there is no sample).</summary>
    public uint ModalDelta { get; init; }
    /// <summary>True when sample durations stay within one tick of the modal one, which is how a rounded 29.97 fps appears at a coarse timescale.</summary>
    public bool RateRounded { get; init; }
    /// <summary>Samples per second implied by the modal duration.</summary>
    public double? ModalRate { get; init; }
    /// <summary>Samples per second over the whole track.</summary>
    public double? AverageRate { get; init; }
    public double? AverageBitrate { get; init; }
    /// <summary>Largest number of bits in any whole second of decode time.</summary>
    public double? PeakBitrate { get; init; }
    public long PeakSecond { get; init; }
    public uint SmallestSample { get; init; }
    public uint LargestSample { get; init; }
    public int SyncSamples { get; init; }
    /// <summary>Fragment samples whose sync state the file does not declare; they are not counted in <see cref="SyncSamples"/>.</summary>
    public int SyncUndeclaredSamples { get; init; }
    public GopStatistics? Gop { get; init; }
    /// <summary>True when some sample is composed (shown) earlier than one that precedes it in decoding order.</summary>
    public bool HasReordering { get; init; }
    /// <summary>The largest distance, in seconds, by which a sample is shown before one decoded earlier.</summary>
    public double ReorderSeconds { get; init; }
    public SampleGroups Seconds { get; init; } = SampleGroups.Empty;
    public SampleGroups Gops { get; init; } = SampleGroups.Empty;

    private const int MaxDistinctDeltas = 64;

    public static TrackStatistics Build(TrackIndexResult result)
    {
        var index = result.Index;
        var count = index.Count;
        var scale = index.TimeScale;
        var timeline = result.Stats;
        var duration = scale == 0 ? 0 : (double)timeline.TotalDuration / scale;
        if (count == 0)
            return new TrackStatistics(result.Track.Ordinal, 0, 0, duration) { TimeScale = scale };

        var seconds = SampleGroups.BySecond(index);
        var gops = SampleGroups.ByGop(index);

        ulong bytes = 0;
        uint smallest = uint.MaxValue, largest = 0;
        var sync = 0;
        var undeclared = index.HasUndeclaredSync ? 0 : -1;
        var deltas = new Dictionary<uint, int>();
        var overflow = false;
        long maxCts = long.MinValue, maxBack = 0;
        var reordering = false;
        for (var i = 0; i < count; i++)
        {
            var size = index.Size(i);
            bytes += size;
            smallest = Math.Min(smallest, size);
            largest = Math.Max(largest, size);
            if (index.IsSync(i)) sync++;
            else if (undeclared >= 0 && !index.IsSyncDeclared(i)) undeclared++;

            if (i < count - 1 && !overflow)
            {
                var delta = index.Duration(i);
                deltas.TryGetValue(delta, out var seen);
                if (seen == 0 && deltas.Count >= MaxDistinctDeltas) overflow = true;
                else deltas[delta] = seen + 1;
            }

            var cts = index.Cts(i);
            if (cts < maxCts)
            {
                reordering = true;
                maxBack = Math.Max(maxBack, maxCts - cts);
            }
            else maxCts = cts;
        }

        uint modal = 0;
        var modalCount = 0;
        foreach (var (delta, seen) in deltas)
            if (seen > modalCount || seen == modalCount && delta < modal) (modal, modalCount) = (delta, seen);
        if (count == 1) modal = index.Duration(0);

        var rate = RateClass.Unknown;
        var rounded = false;
        if (scale != 0 && count >= 3 && !overflow && modal > 0)
        {
            var strict = deltas.Count == 1;
            var near = deltas.Count <= 3 && modal >= 20 && deltas.Keys.All(d => d + 1 >= modal && d <= modal + 1);
            rate = strict || near ? RateClass.Constant : RateClass.Variable;
            rounded = !strict && near;
        }
        else if (scale != 0 && count >= 3 && overflow) rate = RateClass.Variable;

        double? modalRate = scale != 0 && modal > 0 ? (double)scale / modal : null;
        double? averageRate = duration > 0 ? count / duration : null;

        double? average = duration > 0 ? bytes * 8.0 / duration : null;
        double? peak = null;
        long peakSecond = 0;
        if (scale != 0)
        {
            ulong best = 0;
            for (var g = 0; g < seconds.Count; g++)
            {
                ulong inSecond = 0;
                for (var i = seconds.First(g); i < seconds.End(g); i++) inSecond += index.Size(i);
                if (inSecond > best) { best = inSecond; peakSecond = seconds.Second(g); }
            }
            peak = best * 8.0;
        }

        return new TrackStatistics(result.Track.Ordinal, count, bytes, duration)
        {
            TimeScale = scale,
            Rate = rate,
            ModalDelta = modal,
            RateRounded = rounded,
            ModalRate = modalRate,
            AverageRate = averageRate,
            AverageBitrate = average,
            PeakBitrate = peak,
            PeakSecond = peakSecond,
            SmallestSample = smallest,
            LargestSample = largest,
            SyncSamples = sync,
            SyncUndeclaredSamples = Math.Max(undeclared, 0),
            Gop = BuildGop(index, gops, result),
            HasReordering = reordering,
            ReorderSeconds = scale == 0 ? 0 : (double)maxBack / scale,
            Seconds = seconds,
            Gops = gops
        };
    }

    private static GopStatistics? BuildGop(ITrackIndex index, SampleGroups gops, TrackIndexResult result)
    {
        if (gops.IsFlat || gops.Count == 0 || index.TimeScale == 0) return null;
        var starts = new List<int>();
        for (var g = 0; g < gops.Count; g++)
            if (index.IsSync(gops.First(g))) starts.Add(g);
        if (starts.Count == 0) return null;

        var scale = (double)index.TimeScale;
        var lengths = new List<int>();
        var seconds = new List<double>();
        foreach (var g in starts)
        {
            lengths.Add(gops.SamplesIn(g));
            var first = gops.First(g);
            var endTicks = g + 1 < gops.Count ? index.Dts(gops.First(g + 1)) : result.Stats.DtsEnd;
            seconds.Add(Math.Max(0, endTicks - index.Dts(first)) / scale);
        }

        // The last group is cut off by the end of the track and says nothing about how the writer chose its interval.
        var judged = lengths.Count > 1 ? lengths.Count - 1 : lengths.Count;
        var min = int.MaxValue;
        var max = 0;
        double minSeconds = double.MaxValue, maxSeconds = 0, totalSeconds = 0;
        long total = 0;
        var regular = true;
        for (var i = 0; i < judged; i++)
        {
            min = Math.Min(min, lengths[i]);
            max = Math.Max(max, lengths[i]);
            minSeconds = Math.Min(minSeconds, seconds[i]);
            maxSeconds = Math.Max(maxSeconds, seconds[i]);
            totalSeconds += seconds[i];
            total += lengths[i];
            if (lengths[i] != lengths[0]) regular = false;
        }
        return new GopStatistics(starts.Count, min, max, (double)total / judged, regular, minSeconds, maxSeconds, totalSeconds / judged);
    }
}
