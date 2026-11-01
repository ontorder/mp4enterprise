using System.Buffers.Binary;
using System.Diagnostics;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>
/// Damaged real files. Whatever is wrong with them, the pipeline finishes in reasonable time, nothing inside it fails,
/// every finding is well formed, and a read error is never mistaken for a verdict about the file.
/// </summary>
public sealed class ValidateRobustnessTests
{
    private static readonly IndexLimits Limits = new(MaxSamplesPerTrack: 200_000, MaxSamplesPerFile: 400_000, MaxChunksPerTrack: 200_000);
    private static readonly TimeSpan Slowest = TimeSpan.FromSeconds(10);

    public static TheoryData<string> Fixtures() => MovieParserTests.Fixtures();

    private static Analyzed Run(byte[] data, string context)
    {
        var clock = Stopwatch.StartNew();
        var analyzed = TestPipeline.Run(data, limits: Limits);
        clock.Stop();
        Assert.True(clock.Elapsed < Slowest, $"{context}: took {clock.Elapsed}.");
        AssertSound(analyzed, data.Length, context);
        return analyzed;
    }

    private static void AssertSound(Analyzed analyzed, long length, string context)
    {
        var failed = analyzed.Scan.Coverage.Concat(analyzed.Index.Coverage).Concat(analyzed.Validation.Coverage)
            .Where(c => c.State == CoverageState.Failed)
            .ToList();
        if (failed.Count > 0)
            Assert.Fail($"{context}: {string.Join("; ", failed.Select(c => $"{c.Scope} track {c.Track}: {c.Reason} {c.Detail}"))}");

        foreach (var finding in analyzed.Everything)
        {
            if (string.IsNullOrWhiteSpace(finding.Message)) Assert.Fail($"{context}: {finding.RuleId} has no message.");
            if (RuleCatalog.Default.Find(finding.RuleId) is null) Assert.Fail($"{context}: {finding.RuleId} is not in the rule catalog.");
            if (finding.Offset is < 0) Assert.Fail($"{context}: {finding.RuleId} has the offset {finding.Offset}.");
            // Sample and chunk positions come from the tables and may point anywhere; box and field offsets lie in the file.
            var structural = finding.RuleId.StartsWith("layout.", StringComparison.Ordinal) || finding.RuleId.StartsWith("movie.", StringComparison.Ordinal)
                || finding.RuleId.StartsWith("box.", StringComparison.Ordinal);
            if (structural && finding.Offset > length) Assert.Fail($"{context}: {finding.RuleId} points at {finding.Offset} in a file of {length} bytes.");
        }
    }

    /// <summary>Everything the pipeline said, in order, for comparing two runs.</summary>
    private static string Fingerprint(Analyzed analyzed) => string.Join('\n', analyzed.Everything.Select(f => $"{f.Severity} {f.RuleId} {f.Subject} {f.Offset} {f.Message}")
        .Concat(analyzed.Validation.Coverage.Concat(analyzed.Index.Coverage).Select(c => $"{c.Scope} {c.Track} {c.State} {c.Reason}")));

    private static bool IsHealthy(Analyzed analyzed) =>
        analyzed.Everything.All(f => f.Severity < Severity.Warning)
        && analyzed.Scan.Coverage.Concat(analyzed.Index.Coverage).Concat(analyzed.Validation.Coverage).All(c => c.State == CoverageState.Complete);

    // ---- damage ---------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Random_corruption_of_the_movie_box_never_fails_the_pipeline_and_gives_the_same_answer_twice(string fixture)
    {
        var original = TestFiles.FixtureBytes(fixture);
        var moov = TestPipeline.Run(original).Tree.Nodes.FirstOrDefault(n => n.Type == "moov");
        var from = moov is null ? 0 : (int)moov.PayloadOffset;
        var to = moov is null ? original.Length : (int)moov.End;
        var random = new Random(20260801);
        var noticed = 0;

        for (var round = 0; round < 100; round++)
        {
            var data = (byte[])original.Clone();
            for (var flips = random.Next(1, 6); flips > 0; flips--) data[random.Next(from, to)] = (byte)random.Next(256);

            var analyzed = Run(data, $"{fixture}, round {round}");
            if (!IsHealthy(analyzed)) noticed++;
            if (round % 10 == 0) Assert.Equal(Fingerprint(analyzed), Fingerprint(Run(data, $"{fixture}, round {round}, again")));
        }

        // Many flips land on dates, names or other fields that mean nothing to a checker, but not a quarter of them.
        Assert.True(noticed >= 25, $"{fixture}: only {noticed} of 100 corrupted files were noticed.");
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void A_file_cut_short_anywhere_is_never_reported_as_healthy(string fixture)
    {
        var original = TestFiles.FixtureBytes(fixture);
        var tree = TestPipeline.Run(original).Tree;
        var cuts = new SortedSet<int>();
        foreach (var node in tree.Nodes.Where(n => n.Depth <= 1))
        {
            foreach (var delta in new long[] { -1, 0, 1, 7, 8, 9, 15, 16, 17 }) cuts.Add((int)Math.Clamp(node.Offset + delta, 0, original.Length));
            cuts.Add((int)Math.Clamp(node.End - 1, 0, original.Length));
        }
        for (var i = 1; i < 80; i++) cuts.Add((int)(original.LongLength * i / 80));

        foreach (var cut in cuts.Where(c => c > 0 && c < original.Length))
        {
            var context = $"{fixture} cut at {cut} of {original.Length}";
            var analyzed = Run(original[..cut], context);
            if (IsHealthy(analyzed)) Assert.Fail($"{context} was reported as healthy.");
        }
    }

    private static readonly (string Type, int Version0, int Version1)[] WildFields =
    [
        ("stts", 4, 4), ("ctts", 4, 4), ("stsc", 4, 4), ("stco", 4, 4), ("co64", 4, 4), ("stss", 4, 4),
        ("stsz", 4, 4), ("stsz", 8, 8), ("stz2", 8, 8), ("elst", 4, 4), ("stsd", 4, 4), ("dref", 4, 4),
        ("mvhd", 12, 20), ("mvhd", 16, 24), ("mdhd", 12, 20), ("mdhd", 16, 24), ("tkhd", 12, 20), ("tkhd", 20, 28)
    ];

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Wild_counts_sizes_timescales_and_durations_are_bounded_and_never_fail_the_pipeline(string fixture)
    {
        var original = TestFiles.FixtureBytes(fixture);
        var tree = TestPipeline.Run(original).Tree;
        var mutated = 0;
        var noticed = 0;

        foreach (var (type, version0, version1) in WildFields)
        {
            var nodes = tree.Nodes.Where(n => n.Type == type && n.PayloadSize > 0).Take(3).ToList();
            for (var occurrence = 0; occurrence < nodes.Count; occurrence++)
            {
                var node = nodes[occurrence];
                var relative = original[(int)node.PayloadOffset] == 1 ? version1 : version0;
                if (relative + 4 > node.PayloadSize) continue;

                var at = (int)node.PayloadOffset + relative;
                var before = BinaryPrimitives.ReadUInt32BigEndian(original.AsSpan(at));
                foreach (var value in new uint[] { 0, 1, (uint)node.PayloadSize + 1, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFF })
                {
                    if (value == before) continue;
                    var data = (byte[])original.Clone();
                    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at), value);
                    var analyzed = Run(data, $"{fixture}: {type} #{occurrence + 1} at +{relative} set to {value}");
                    mutated++;
                    if (!IsHealthy(analyzed)) noticed++;
                }
            }
        }

        Assert.True(mutated >= 20, $"{fixture}: only {mutated} mutations were made.");
        Assert.True(noticed * 2 >= mutated, $"{fixture}: only {noticed} of {mutated} wild values were noticed.");
    }

    // ---- reading --------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void A_failing_read_stops_the_pipeline_with_an_io_exception_wherever_it_happens(string fixture)
    {
        var data = TestFiles.FixtureBytes(fixture);
        FaultySource? last = null;
        Analyzed Fail(long at) => TestPipeline.Run(data, limits: Limits, wrapSource: raw => last = new FaultySource(raw, at));

        Fail(long.MaxValue);
        var reads = last!.Reads;
        Assert.True(reads > 0);

        var stride = Math.Max(1, reads / 150);
        for (var at = 0L; at < reads; at += stride)
        {
            var failAt = at;
            var exception = Record.Exception(() => Fail(failAt));
            Assert.True(exception is IOException, $"{fixture}: a failure at read {failAt} of {reads} gave {exception?.GetType().Name ?? "a result"}.");
        }
    }
}
