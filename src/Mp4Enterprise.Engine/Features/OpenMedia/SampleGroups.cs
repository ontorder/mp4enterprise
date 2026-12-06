using Mp4Enterprise.Engine.Formats.IsoBmff;

namespace Mp4Enterprise.Engine.Features.OpenMedia;

/// <summary>
/// A partition of one track's samples into consecutive runs that exist only to structure a list: whole seconds of
/// decode time, or groups of pictures. Neither is an object of the file. <see cref="Label"/> is the number a run is
/// known by (the second, or the 1-based group number; 0 for samples that precede the first sync sample); runs are never
/// empty and are ordered like their samples, and labels strictly increase so a label names one run. Memory is 12 bytes per
/// run (20 for seconds whose decode time goes backwards), whatever the number of samples.
/// </summary>
internal sealed class SampleGroups
{
    private readonly long[] labels;
    private readonly int[] firsts;
    private readonly int sampleCount;
    private readonly long[]? seconds;

    private SampleGroups(long[] labels, int[] firsts, int sampleCount, long[]? seconds = null)
    {
        this.labels = labels;
        this.firsts = firsts;
        this.sampleCount = sampleCount;
        this.seconds = seconds;
    }

    public static SampleGroups Empty { get; } = new([], [], 0);

    public int Count => labels.Length;
    public int SampleCount => sampleCount;

    public long Label(int group) => labels[group];

    /// <summary>
    /// The whole second of decode time a run of <see cref="BySecond"/> starts in. It equals <see cref="Label"/> unless decode
    /// time went backwards before the run (a fragment whose tfdt goes back): its second was then already used, so the run is
    /// labelled after the previous one instead and <see cref="StepsBack"/> is true.
    /// </summary>
    public long Second(int group) => seconds is null ? labels[group] : seconds[group];

    /// <summary>True when the run starts at an earlier second than the run before it.</summary>
    public bool StepsBack(int group) => seconds is not null && group > 0 && seconds[group] < seconds[group - 1];

    /// <summary>True when some run starts at an earlier second than the run before it.</summary>
    public bool HasStepsBack => seconds is not null;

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
        var seconds = new List<long>();
        var firsts = new List<int>();
        var previous = long.MinValue;
        var back = false;
        for (var i = 0; i < count; i++)
        {
            var second = index.Dts(i) / scale;
            if (second == previous) continue;
            var label = second;
            if (labels.Count > 0 && label <= labels[^1])
            {
                // Decode time went back: keep labels unique and ordered, and keep the real second beside them.
                back = true;
                label = labels[^1] + 1;
            }
            labels.Add(label);
            seconds.Add(second);
            firsts.Add(i);
            previous = second;
        }
        return new SampleGroups(labels.ToArray(), firsts.ToArray(), count, back ? seconds.ToArray() : null);
    }

    /// <summary>
    /// Runs that each begin at a sync sample, numbered from 1. Samples before the first sync sample form a leading run of their
    /// own, labelled 0, so no sample is left out. A track in which every sample is a sync sample (audio, intra-only video) has no
    /// structure to show and is <see cref="IsFlat"/>. So is a track with fragment samples whose sync state the file does not
    /// declare (<see cref="SyncUndeclared"/>): where its groups begin cannot be told, and none is made up.
    /// </summary>
    public static SampleGroups ByGop(ITrackIndex index)
    {
        var count = index.Count;
        if (count == 0) return Empty;
        if (index.HasUndeclaredSync) return new SampleGroups([], [], count) { IsFlat = true, SyncUndeclared = true };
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

    /// <summary>True when there is nothing to group: every sample would be a run of its own, or the groups cannot be told.</summary>
    public bool IsFlat { get; private init; }

    /// <summary>True when the track is flat because some samples have no declared sync state, not because every sample is a sync sample.</summary>
    public bool SyncUndeclared { get; private init; }
}
