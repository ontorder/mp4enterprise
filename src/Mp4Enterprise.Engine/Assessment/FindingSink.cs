using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine.Assessment;

/// <summary>Zero-based inclusive range of sample indexes.</summary>
internal readonly record struct SampleRange(long First, long Last);

/// <summary>Everything the sink recorded for one (rule, track): exact counts, bounds and coalesced affected-sample ranges.</summary>
internal sealed class RuleHits
{
    internal RuleHits(RuleInfo rule, int track, long[] counts, long firstSample, long lastSample,
        SampleRange[][] ranges, bool rangesTruncated, int examplesKept)
    {
        Rule = rule;
        Track = track;
        Counts = counts;
        FirstSample = firstSample;
        LastSample = lastSample;
        Ranges = ranges;
        RangesTruncated = rangesTruncated;
        ExamplesKept = examplesKept;
    }

    public RuleInfo Rule { get; }
    /// <summary>1-based track ordinal, or 0 for rules not tied to a track.</summary>
    public int Track { get; }
    /// <summary>Occurrences by severity (Info, Warning, Error); every report is counted even when no example is kept.</summary>
    public long[] Counts { get; }
    public long Total => Counts[0] + Counts[1] + Counts[2];
    /// <summary>1-based ISO sample numbers; <c>long.MaxValue</c>/<c>long.MinValue</c> when no sample-level hit exists.</summary>
    public long FirstSample { get; }
    public long LastSample { get; }
    /// <summary>Merged, sorted, zero-based affected sample ranges per severity.</summary>
    public SampleRange[][] Ranges { get; }
    public bool RangesTruncated { get; }
    public int ExamplesKept { get; }
    public bool HasSamples => FirstSample != long.MaxValue;

    public Severity Worst => Counts[2] > 0 ? Severity.Error : Counts[1] > 0 ? Severity.Warning : Severity.Info;

    public Severity? WorstIn(long first, long last)
    {
        for (var severity = 2; severity >= 0; severity--)
            if (Intersects(Ranges[severity], first, last)) return (Severity)severity;
        return null;
    }

    private static bool Intersects(SampleRange[] ranges, long first, long last)
    {
        int lo = 0, hi = ranges.Length - 1, candidate = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            if (ranges[mid].Last >= first) { candidate = mid; hi = mid - 1; }
            else lo = mid + 1;
        }
        return candidate >= 0 && ranges[candidate].First <= last;
    }
}

/// <summary>Immutable result of one stage's findings: listed examples/summaries plus the exact per-rule statistics.</summary>
internal sealed class FrozenFindings
{
    public static FrozenFindings Empty { get; } = new([], [], false);

    public FrozenFindings(IReadOnlyList<Finding> items, IReadOnlyList<RuleHits> hits, bool examplesTruncated)
    {
        Items = items;
        Hits = hits;
        ExamplesTruncated = examplesTruncated;
    }

    /// <summary>Individual examples in discovery order, then one summary per rule/track that had more occurrences than examples.</summary>
    public IReadOnlyList<Finding> Items { get; }
    public IReadOnlyList<RuleHits> Hits { get; }
    /// <summary>True when the example budget was exhausted; counts and ranges stay exact.</summary>
    public bool ExamplesTruncated { get; }

    public static FrozenFindings Combine(IEnumerable<FrozenFindings> parts)
    {
        var items = new List<Finding>();
        var hits = new List<RuleHits>();
        var truncated = false;
        foreach (var part in parts)
        {
            items.AddRange(part.Items);
            hits.AddRange(part.Hits);
            truncated |= part.ExamplesTruncated;
        }
        return new FrozenFindings(items, hits, truncated);
    }

    /// <summary>Only specification and interoperability findings can gate a job; heuristics and coverage pointers never do.</summary>
    public static bool IsDecisive(FindingBasis basis) => basis is FindingBasis.Spec or FindingBasis.Interop;

    /// <summary>
    /// Occurrences (not groups) at or above a severity. With <paramref name="decisiveOnly"/> only findings whose
    /// basis is a specification or interoperability statement count, because heuristics never gate a job.
    /// </summary>
    public long CountAtLeast(Severity minimum, bool decisiveOnly = false)
    {
        long total = 0;
        foreach (var hit in Hits)
        {
            if (decisiveOnly && !IsDecisive(hit.Rule.Basis)) continue;
            for (var severity = (int)minimum; severity < 3; severity++) total += hit.Counts[severity];
        }
        return total;
    }

    public Severity? WorstForTrack(int track)
    {
        Severity? worst = null;
        foreach (var hit in Hits)
            if (hit.Track == track && (worst is null || hit.Worst > worst)) worst = hit.Worst;
        return worst;
    }

    /// <summary>Worst severity affecting any sample in the zero-based inclusive range, or null.</summary>
    public Severity? WorstInRange(int track, long first, long last)
    {
        Severity? worst = null;
        foreach (var hit in Hits)
        {
            if (hit.Track != track || !hit.HasSamples) continue;
            var found = hit.WorstIn(first, last);
            if (found is { } severity && (worst is null || severity > worst)) worst = severity;
        }
        return worst;
    }

    /// <summary>Rules that hit this sample (zero-based), with the worst severity each applied to it.</summary>
    public IEnumerable<(RuleHits Hits, Severity Severity)> CoveringSample(int track, long sample)
    {
        foreach (var hit in Hits)
        {
            if (hit.Track != track || !hit.HasSamples) continue;
            if (hit.WorstIn(sample, sample) is { } severity) yield return (hit, severity);
        }
    }
}

/// <summary>
/// Collects findings for one stage with bounded memory and never blocks or aborts analysis.
/// Every report is counted exactly. For each (rule, track) the first <c>examplesPerRule</c> occurrences are kept as
/// individual findings, subject to a per-severity cap so a flood of low-severity findings can never shed a
/// serious one; the rest are folded into one summary finding. Affected samples are tracked as coalesced ranges
/// (bounded per rule), from which views derive per-sample marks without a mutable shared array.
/// The sink is the only writer of findings; <see cref="Freeze"/> publishes an immutable result.
/// </summary>
internal sealed class FindingSink(int examplesPerRule = 10, int errorCap = 2_000, int warningCap = 2_000, int infoCap = 1_000,
    int maxRangesPerRule = 4_096)
{
    private sealed class Group(RuleInfo rule, int track)
    {
        public RuleInfo Rule { get; } = rule;
        public int Track { get; } = track;
        public readonly long[] Counts = new long[3];
        public readonly List<SampleRange>[] Ranges = [[], [], []];
        public bool RangesTruncated;
        public long First = long.MaxValue;
        public long Last = long.MinValue;
        public int Kept;
        /// <summary>Occurrences reported as resting on a hypothesis of the tool rather than on a declaration of the file.</summary>
        public long UnderHypothesis;
        public long Total => Counts[0] + Counts[1] + Counts[2];
        public Severity Worst => Counts[2] > 0 ? Severity.Error : Counts[1] > 0 ? Severity.Warning : Severity.Info;
    }

    private readonly object gate = new();
    private readonly Dictionary<(string Rule, int Track), Group> groups = new();
    private readonly List<Finding> examples = [];
    private readonly int[] keptBySeverity = new int[3];
    private bool examplesTruncated;

    /// <summary>Counts an occurrence. Returns true when an example should still be built and passed to <see cref="Example"/>.</summary>
    /// <param name="underHypothesis">
    /// The occurrence rests on a hypothesis of the tool (for example a NAL length size found by trial), not on a declaration of the file.
    /// The caller has capped its severity at Warning and marked its message; the sink counts it so that the summary of a long list says so too.
    /// </param>
    public bool Hit(RuleInfo rule, EntityKey subject, Severity? severity = null, bool underHypothesis = false)
    {
        var effective = Effective(rule, severity, underHypothesis);
        lock (gate)
        {
            var group = GroupFor(rule, subject.TrackOrdinal);
            group.Counts[(int)effective]++;
            if (underHypothesis) group.UnderHypothesis++;
            if (subject.Kind == EntityKind.Sample && subject.B >= 1) NoteSample(group, subject.B, effective);
            return group.Kept < examplesPerRule && keptBySeverity[(int)effective] < CapOf(effective);
        }
    }

    /// <summary>Stores an example for an occurrence already counted by <see cref="Hit"/>.</summary>
    public void Example(RuleInfo rule, EntityKey subject, string message, long? offset = null,
        Severity? severity = null, string? fieldPath = null, IReadOnlyList<EvidenceItem>? evidence = null, bool underHypothesis = false)
    {
        var effective = Effective(rule, severity, underHypothesis);
        lock (gate)
        {
            var group = GroupFor(rule, subject.TrackOrdinal);
            if (group.Kept >= examplesPerRule) return;
            if (keptBySeverity[(int)effective] >= CapOf(effective))
            {
                examplesTruncated = true;
                return;
            }
            group.Kept++;
            keptBySeverity[(int)effective]++;
            examples.Add(new Finding(rule.Id, effective, rule.Basis, message, subject)
            {
                Offset = offset,
                FieldPath = fieldPath,
                Evidence = evidence
            });
        }
    }

    /// <summary>Counts and, while the budget allows, records an occurrence. Use <see cref="Hit"/> directly in hot loops.</summary>
    public void Report(RuleInfo rule, EntityKey subject, string message, long? offset = null,
        Severity? severity = null, string? fieldPath = null, IReadOnlyList<EvidenceItem>? evidence = null, bool underHypothesis = false)
    {
        if (Hit(rule, subject, severity, underHypothesis)) Example(rule, subject, message, offset, severity, fieldPath, evidence, underHypothesis);
    }

    /// <summary>Live occurrence count at or above a severity (safe to call while the stage runs).</summary>
    public long CountAtLeast(Severity minimum, bool decisiveOnly = false)
    {
        lock (gate)
        {
            long total = 0;
            foreach (var group in groups.Values)
            {
                if (decisiveOnly && !FrozenFindings.IsDecisive(group.Rule.Basis)) continue;
                for (var severity = (int)minimum; severity < 3; severity++) total += group.Counts[severity];
            }
            return total;
        }
    }

    public FrozenFindings Freeze()
    {
        lock (gate)
        {
            var items = new List<Finding>(examples);
            var hits = new List<RuleHits>(groups.Count);
            foreach (var group in groups.Values.OrderBy(g => g.Rule.Id, StringComparer.Ordinal).ThenBy(g => g.Track))
            {
                var merged = new SampleRange[3][];
                for (var severity = 0; severity < 3; severity++) merged[severity] = Merge(group.Ranges[severity]);
                hits.Add(new RuleHits(group.Rule, group.Track, (long[])group.Counts.Clone(), group.First, group.Last,
                    merged, group.RangesTruncated, group.Kept));
                if (group.Total > group.Kept) items.Add(Summarize(group));
            }
            return new FrozenFindings(items, hits, examplesTruncated);
        }
    }

    private static Finding Summarize(Group group)
    {
        var hasSamples = group.First != long.MaxValue;
        var evidence = new List<EvidenceItem> { new("occurrences", group.Total.ToString()) };
        var where = "";
        if (hasSamples)
        {
            evidence.Add(new("first-sample", group.First.ToString()));
            evidence.Add(new("last-sample", group.Last.ToString()));
            where = $"; first sample {group.First}, last sample {group.Last}";
        }
        var subject = hasSamples ? EntityKey.Sample(group.Track, group.First)
            : group.Track > 0 ? EntityKey.Track(group.Track) : EntityKey.File;
        // The occurrences that are not listed lose the mark their messages carry, so the summary has to say how many rest on a hypothesis.
        var guessed = "";
        if (group.UnderHypothesis > 0)
        {
            evidence.Add(new("under-hypothesis", group.UnderHypothesis.ToString()));
            guessed = $" {group.UnderHypothesis:N0} of them rest on a hypothesis of this tool, not on a declaration of the file; the coverage of the track says which.";
        }
        return new Finding(group.Rule.Id, group.Worst, group.Rule.Basis,
            $"{group.Rule.Title}: {group.Total:N0} occurrences in total, {group.Total - group.Kept:N0} not listed individually{where}.{guessed}", subject)
        {
            Count = group.Total,
            Evidence = evidence
        };
    }

    private Group GroupFor(RuleInfo rule, int track)
    {
        if (!groups.TryGetValue((rule.Id, track), out var group))
            groups[(rule.Id, track)] = group = new Group(rule, track);
        return group;
    }

    private void NoteSample(Group group, long sampleNumber, Severity severity)
    {
        group.First = Math.Min(group.First, sampleNumber);
        group.Last = Math.Max(group.Last, sampleNumber);
        var index = sampleNumber - 1;
        var ranges = group.Ranges[(int)severity];
        if (ranges.Count > 0)
        {
            var last = ranges[^1];
            if (index >= last.First && index <= last.Last + 1)
            {
                if (index > last.Last) ranges[^1] = last with { Last = index };
                return;
            }
        }
        if (ranges.Count < maxRangesPerRule) ranges.Add(new SampleRange(index, index));
        else group.RangesTruncated = true;
    }

    private static SampleRange[] Merge(List<SampleRange> ranges)
    {
        if (ranges.Count == 0) return [];
        var sorted = ranges.ToArray();
        Array.Sort(sorted, (a, b) => a.First.CompareTo(b.First));
        var result = new List<SampleRange>(sorted.Length);
        var current = sorted[0];
        for (var i = 1; i < sorted.Length; i++)
        {
            if (sorted[i].First <= current.Last + 1) current = current with { Last = Math.Max(current.Last, sorted[i].Last) };
            else
            {
                result.Add(current);
                current = sorted[i];
            }
        }
        result.Add(current);
        return [.. result];
    }

    private int CapOf(Severity severity) => severity switch
    {
        Severity.Error => errorCap,
        Severity.Warning => warningCap,
        _ => infoCap
    };

    private static Severity Effective(RuleInfo rule, Severity? severity, bool underHypothesis = false)
    {
        var effective = severity ?? rule.DefaultSeverity;
        // A report that rests on a hypothesis is capped at Warning by its caller whatever the rule's own range is:
        // the cap says how sure the tool is, not how serious the rule is.
        if (underHypothesis && effective == Severity.Warning && rule.LowestSeverity > Severity.Warning) return effective;
        if (effective < rule.LowestSeverity || effective > rule.HighestSeverity)
            throw new ArgumentOutOfRangeException(nameof(severity),
                $"Rule {rule.Id} may only be reported between {rule.LowestSeverity} and {rule.HighestSeverity}, not {effective}.");
        return effective;
    }
}
