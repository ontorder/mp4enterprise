using Mp4Enterprise.Engine.Formats.IsoBmff;

namespace Mp4Enterprise.Engine.Features.OpenMedia;

/// <summary>
/// A partition of one track's samples into consecutive runs that exist only to structure a list: whole seconds of
/// decode time, or groups of pictures. Neither is an object of the file. <see cref="Label"/> is the number a run is
/// known by (the second, or the 1-based group number; 0 for samples that precede the first sync sample); runs are never
/// empty and are ordered like their samples. Memory is 12 bytes per run, whatever the number of samples.
/// </summary>
internal sealed class SampleGroups
{
    private readonly long[] labels;
    private readonly int[] firsts;
    private readonly int sampleCount;

    private SampleGroups(long[] labels, int[] firsts, int sampleCount)
    {
        this.labels = labels;
        this.firsts = firsts;
        this.sampleCount = sampleCount;
    }

    public static SampleGroups Empty { get; } = new([], [], 0);

    public int Count => labels.Length;
    public int SampleCount => sampleCount;

    public long Label(int group) => labels[group];

    /// <summary>Zero-based index of the first sample of a run.</summary>
    public int First(int group) => firsts[group];

    /// <summary>One past the last sample of a run.</summary>
    public int End(int group) => group + 1 < firsts.Length ? firsts[group + 1] : sampleCount;

    public int SamplesIn(int group) => End(group) - First(group);

    /// <summary>The run that holds a zero-based sample, or -1 when the sample does not exist.</summary>
    public int GroupOf(int sample)
    {
        if (sample < 0 || sample >= sampleCount || firsts.Length == 0) return -1;
        int low = 0, high = firsts.Length - 1, found = 0;
        while (low <= high)
        {
            var mid = (int)(((long)low + high) >> 1);
            if (firsts[mid] <= sample) { found = mid; low = mid + 1; }
            else high = mid - 1;
        }
        return found;
    }

    /// <summary>The position of the run with this label, or -1.</summary>
    public int IndexOfLabel(long label)
    {
        int low = 0, high = labels.Length - 1;
        while (low <= high)
        {
            var mid = (int)(((long)low + high) >> 1);
            if (labels[mid] == label) return mid;
            if (labels[mid] < label) low = mid + 1; else high = mid - 1;
        }
        return -1;
    }

    /// <summary>
    /// Runs of samples that start in the same whole second of decode time. A track whose timescale is zero has no seconds, so all
    /// its samples form one run labelled 0.
    /// </summary>
    public static SampleGroups BySecond(ITrackIndex index)
    {
        var count = index.Count;
        if (count == 0) return Empty;
        var scale = index.TimeScale;
        if (scale == 0) return new SampleGroups([0], [0], count);

        var labels = new List<long>();
        var firsts = new List<int>();
        var previous = long.MinValue;
        for (var i = 0; i < count; i++)
        {
            var second = index.Dts(i) / scale;
            if (second == previous) continue;
            labels.Add(second);
            firsts.Add(i);
            previous = second;
        }
        return new SampleGroups(labels.ToArray(), firsts.ToArray(), count);
    }

    /// <summary>
    /// Runs that each begin at a sync sample, numbered from 1. Samples before the first sync sample form a leading run of their
    /// own, labelled 0, so no sample is left out. A track in which every sample is a sync sample (audio, intra-only video) has no
    /// structure to show and is <see cref="IsFlat"/>.
    /// </summary>
    public static SampleGroups ByGop(ITrackIndex index)
    {
        var count = index.Count;
        if (count == 0) return Empty;
        var firsts = new List<int>();
        var syncs = 0;
        for (var i = 0; i < count; i++)
        {
            var sync = index.IsSync(i);
            if (sync) syncs++;
            if (sync || i == 0) firsts.Add(i);
        }
        if (syncs == count) return new SampleGroups([], [], count) { IsFlat = true };

        var leading = !index.IsSync(0);
        var labels = new long[firsts.Count];
        for (var i = 0; i < labels.Length; i++) labels[i] = leading ? i : i + 1;
        return new SampleGroups(labels, firsts.ToArray(), count) { HasLeadingRun = leading };
    }

    /// <summary>True when the track does not start at a sync sample, so its first run (label 0) is not a group of pictures.</summary>
    public bool HasLeadingRun { get; private init; }

    /// <summary>True when there is nothing to group: every sample would be a run of its own.</summary>
    public bool IsFlat { get; private init; }
}
