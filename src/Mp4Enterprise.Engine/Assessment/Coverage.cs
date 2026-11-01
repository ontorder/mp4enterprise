namespace Mp4Enterprise.Engine.Assessment;

internal enum CoverageState
{
    /// <summary>The stage examined everything it set out to examine.</summary>
    Complete,
    /// <summary>Part of the work was done; the reason says what is missing.</summary>
    Partial,
    /// <summary>The stage did not run (not requested, unsupported input or an earlier stage did not provide what it needs).</summary>
    Skipped,
    /// <summary>The stage stopped on an internal failure; results from it must not be trusted.</summary>
    Failed
}

/// <summary>
/// What a stage did and did not look at. Coverage is authoritative for "how much was checked": a clean list of
/// findings is only reassuring where coverage is complete. <see cref="Degrades"/> is false for skips the operator
/// asked for (for example payload scanning switched off), which must not turn a job into "partial".
/// <see cref="Track"/> is the 1-based track ordinal, or 0 for the whole file. <see cref="Reason"/> is a short stable
/// code (kebab-case); <see cref="Detail"/> carries the human wording with the numbers ("scanned 800 of 5,400 samples").
/// </summary>
internal sealed record CoverageEntry(string Stage, int Track, string Scope, CoverageState State, string Reason, bool Degrades = true)
{
    public string? Detail { get; init; }

    public static CoverageEntry Complete(string stage, int track, string scope) =>
        new(stage, track, scope, CoverageState.Complete, "complete", false);
}
