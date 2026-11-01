using Mp4Enterprise.Engine.Formats.IsoBmff;

namespace Mp4Enterprise.Engine.Codecs;

/// <summary>A run of consecutive samples that a budgeted scan will examine as one unit (stateful checks restart at its first sample).</summary>
internal readonly record struct SampleWindow(int First, int Count)
{
    public int End => First + Count;
}

/// <summary>
/// Decides which samples a budgeted bitstream scan visits. When everything fits the answer is one window over the
/// whole track. Otherwise it returns windows in priority order - first the start of the file, then the end (where
/// truncation shows), then the middle in evenly refining positions - so that stopping at any point leaves a
/// deterministic, well-spread sample of the track rather than a prefix. Middle windows begin at a sync sample
/// where one exists so that state carried between samples (frame_num, POC) restarts cleanly.
/// </summary>
internal static class SamplePlan
{
    public const int DefaultWindowSamples = 512;
    /// <summary>Light scans hop over payload, so a sample is charged at most this many bytes regardless of its size.</summary>
    public const int LightCostCap = 8192;

    public static IReadOnlyList<SampleWindow> Create(ITrackIndex index, long byteBudget, bool full, int windowSamples = DefaultWindowSamples)
    {
        var count = index.Count;
        if (count == 0) return [];
        long total = 0;
        for (var i = 0; i < count && total <= byteBudget; i++) total += Cost(index.Size(i), full);
        if (total <= byteBudget) return [new SampleWindow(0, count)];

        var windows = new List<SampleWindow>();
        long spent = 0;
        bool TryAdd(SampleWindow window, bool force = false)
        {
            long cost = 0;
            for (var i = window.First; i < window.End; i++) cost += Cost(index.Size(i), full);
            if (!force && spent + cost > byteBudget) return false;
            spent += cost;
            windows.Add(window);
            return true;
        }

        var head = new SampleWindow(0, Math.Min(windowSamples, count));
        TryAdd(head, force: true);
        if (head.End >= count) return windows;
        var tailFirst = Math.Max(head.End, count - windowSamples);
        var tail = new SampleWindow(tailFirst, count - tailFirst);
        if (!TryAdd(tail)) return windows;

        var middleStart = head.End;
        var middleEnd = tail.First;
        var slots = (middleEnd - middleStart + windowSamples - 1) / windowSamples;
        if (slots <= 0) return windows;
        var bits = 1;
        while ((1 << bits) < slots) bits++;
        for (var k = 0; k < 1 << bits; k++)
        {
            var slot = Reverse(k, bits);
            if (slot >= slots) continue;
            var slotStart = middleStart + slot * windowSamples;
            var slotEnd = Math.Min(middleEnd, slotStart + windowSamples);
            var start = slotStart;
            for (var i = slotStart; i < slotEnd; i++)
                if (index.IsSync(i)) { start = i; break; }
            if (!TryAdd(new SampleWindow(start, slotEnd - start))) break;
        }
        return windows;
    }

    private static long Cost(uint size, bool full) => full ? size : Math.Min(size, LightCostCap);

    private static int Reverse(int value, int bits)
    {
        var result = 0;
        for (var i = 0; i < bits; i++)
        {
            result = (result << 1) | (value & 1);
            value >>= 1;
        }
        return result;
    }
}
