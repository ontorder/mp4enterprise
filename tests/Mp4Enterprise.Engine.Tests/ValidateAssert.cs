using Mp4Enterprise.Engine.Assessment;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>Assertions on what the validation stage reported, with the findings printed when they fail so a wrong expectation can be told from a wrong validator.</summary>
internal static class ValidateAssert
{
    public static string Describe(Analyzed analyzed)
    {
        var findings = analyzed.ValidationFindings.Select(f => $"  {f.Severity,-7} {f.RuleId} [{f.Subject}] {f.Message}");
        var coverage = analyzed.Validation.Coverage
            .Where(c => c.State != CoverageState.Complete)
            .Select(c => $"  coverage {c.Scope} track {c.Track}: {c.State} {c.Reason}");
        return string.Join(Environment.NewLine, findings.Concat(coverage));
    }

    /// <summary>The validation stage reported exactly these rules (each at least once) and no others.</summary>
    public static void Rules(Analyzed analyzed, params string[] expected)
    {
        var wanted = expected.Order(StringComparer.Ordinal).ToArray();
        if (!wanted.SequenceEqual(analyzed.ValidationRules))
            Assert.Fail($"Expected the rules [{string.Join(", ", wanted)}] but the validation reported [{string.Join(", ", analyzed.ValidationRules)}]:{Environment.NewLine}{Describe(analyzed)}");
    }

    /// <summary>The finding of a rule that was reported exactly once.</summary>
    public static Finding One(Analyzed analyzed, string rule)
    {
        var found = analyzed.Of(rule).ToList();
        if (found.Count != 1)
            Assert.Fail($"Expected one {rule} finding but found {found.Count}:{Environment.NewLine}{Describe(analyzed)}");
        return found[0];
    }

    public static string? Evidence(Finding finding, string name) => finding.Evidence?.FirstOrDefault(e => e.Name == name)?.Value;

    public static void Coverage(Analyzed analyzed, string scope, int track, CoverageState state, string? reason = null)
    {
        var entry = analyzed.Coverage(scope, track);
        if (entry.State != state || (reason is not null && entry.Reason != reason))
            Assert.Fail($"Expected {scope} track {track} to be {state} {reason} but it is {entry.State} {entry.Reason}:{Environment.NewLine}{Describe(analyzed)}");
    }
}
