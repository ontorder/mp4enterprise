using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Features.IndexSamples;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.IO;
using Mp4Enterprise.Engine.Validate;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>Every stage's result for one file, produced the way the pipeline will chain them.</summary>
internal sealed record Analyzed(
    BoxScanResult Scan,
    MovieModel Movie,
    FrozenFindings StructureFindings,
    IndexResult Index,
    ValidateResult Validation)
{
    public BoxTree Tree => Scan.Tree;

    public IEnumerable<Finding> Everything => StructureFindings.Items.Concat(Index.Findings.Items).Concat(Validation.Findings.Items);

    public IReadOnlyList<Finding> ValidationFindings => Validation.Findings.Items;

    public string[] ValidationRules => Validation.Findings.Items.Select(f => f.RuleId).Distinct().Order(StringComparer.Ordinal).ToArray();

    public CoverageEntry Coverage(string scope, int track = 0) =>
        Validation.Coverage.Single(c => c.Scope == scope && c.Track == track);

    public IEnumerable<Finding> Of(string ruleId) => Validation.Findings.Items.Where(f => f.RuleId == ruleId);
}

internal static class TestPipeline
{
    /// <summary>
    /// Runs scan, parse, index and validate. Scan, parse and index use an unlimited budget so that
    /// <paramref name="validateBudget"/> and <paramref name="validateSource"/> only influence the validation stage;
    /// <paramref name="wrapSource"/> sits in front of the file for every stage.
    /// </summary>
    public static Analyzed Run(byte[] data, AnalysisBudget? validateBudget = null, Func<IMediaSource, IMediaSource>? validateSource = null,
        IndexLimits? limits = null, Func<IMediaSource, IMediaSource>? wrapSource = null)
    {
        using var raw = new MemoryMediaSource(data);
        var source = wrapSource?.Invoke(raw) ?? raw;
        var budget = AnalysisBudget.Unlimited();
        var structure = new FindingSink();
        var scan = BoxScanner.Scan(source, budget, structure);
        var movie = MovieParser.Parse(source, scan.Tree, budget, structure).Movie;
        var index = IndexStage.Run(movie, scan.Tree, source, budget, limits);

        var validationSource = validateSource?.Invoke(source) ?? source;
        var context = new ValidationContext(scan.Tree, scan.Recognized, movie, index, validationSource, validateBudget ?? AnalysisBudget.Unlimited());
        var validation = ValidateStage.Run(context);
        return new Analyzed(scan, movie, structure.Freeze(), index, validation);
    }
}

/// <summary>Reports a different length than the wrapped source, to exercise offsets in files larger than 4 GiB without having one. The wrapped source is owned by the caller.</summary>
internal sealed class ClaimedLengthSource(IMediaSource inner, long length) : IMediaSource
{
    public string Path => inner.Path;
    public long Length => length;
    public int Read(long offset, Span<byte> destination) => offset >= inner.Length ? 0 : inner.Read(offset, destination);
    public void Dispose()
    {
    }
}

/// <summary>Counts reads and throws an <see cref="IOException"/> from the one numbered <paramref name="failAtRead"/> (zero-based). The wrapped source is owned by the caller.</summary>
internal sealed class FaultySource(IMediaSource inner, long failAtRead) : IMediaSource
{
    public long Reads { get; private set; }
    public string Path => inner.Path;
    public long Length => inner.Length;

    public int Read(long offset, Span<byte> destination)
    {
        if (Reads++ == failAtRead) throw new IOException("Injected read failure.");
        return inner.Read(offset, destination);
    }

    public void Dispose()
    {
    }
}
