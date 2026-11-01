using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine.Assessment;

/// <summary>Names the standard and the structure a rule is based on. Clause numbers are only ever given when verified against the standard's text.</summary>
internal sealed record Citation(string Standard, string Where);

/// <summary>A tunable threshold a rule uses, stated so operators and reports can see exactly what was applied.</summary>
internal sealed record RuleParameter(string Name, string Value, string Meaning);

/// <summary>
/// Single source of truth for one validation rule: identity, default severity and the plain-language text shown
/// to operators. Findings reference rules by <see cref="Id"/>; no other layer carries its own copy of the text.
/// A rule may only be reported within [<see cref="MinSeverity"/>, <see cref="MaxSeverity"/>] (default: exactly its
/// default severity) so an override can never silently relabel a finding.
/// </summary>
internal sealed record RuleInfo(string Id, Severity DefaultSeverity, FindingBasis Basis,
    string Title, string Explanation, string WhatToCheck)
{
    /// <summary>Bumped whenever the rule's logic changes, so saved reports stay interpretable.</summary>
    public int Revision { get; init; } = 1;
    public Severity? MinSeverity { get; init; }
    public Severity? MaxSeverity { get; init; }
    public Citation? Source { get; init; }
    public IReadOnlyList<RuleParameter> Parameters { get; init; } = [];

    public Severity LowestSeverity => MinSeverity ?? DefaultSeverity;
    public Severity HighestSeverity => MaxSeverity ?? DefaultSeverity;
}
