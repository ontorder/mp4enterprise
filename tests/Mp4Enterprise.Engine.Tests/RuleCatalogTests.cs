using System.Text.RegularExpressions;
using Mp4Enterprise.Engine.Features.OpenMedia;

namespace Mp4Enterprise.Engine.Tests;

public sealed partial class RuleCatalogTests
{
    [GeneratedRegex("^[a-z0-9]+(\\.[a-z0-9]+(-[a-z0-9]+)*)$")]
    private static partial Regex IdGrammar();

    [Fact]
    public void Every_rule_has_a_unique_id_in_the_domain_dot_kebab_grammar()
    {
        var rules = RuleCatalog.Default.All;

        Assert.NotEmpty(rules);
        Assert.Equal(rules.Count, rules.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.All(rules, rule => Assert.Matches(IdGrammar(), rule.Id));
    }

    [Fact]
    public void Every_rule_explains_itself_to_an_operator()
    {
        Assert.All(RuleCatalog.Default.All, rule =>
        {
            Assert.False(string.IsNullOrWhiteSpace(rule.Title), $"{rule.Id} has no title");
            Assert.False(string.IsNullOrWhiteSpace(rule.Explanation), $"{rule.Id} has no explanation");
            Assert.False(string.IsNullOrWhiteSpace(rule.WhatToCheck), $"{rule.Id} says nothing about what to check");
            Assert.True(rule.LowestSeverity <= rule.DefaultSeverity && rule.DefaultSeverity <= rule.HighestSeverity, $"{rule.Id} default is outside its range");
            Assert.True(rule.Revision >= 1);
        });
    }

    [Fact]
    public void Looking_up_an_unknown_rule_gives_nothing_instead_of_throwing()
    {
        Assert.NotNull(RuleCatalog.Default.Find(RuleCatalog.Default.All[0].Id));
        Assert.Null(RuleCatalog.Default.Find("no.such-rule"));
        Assert.Null(RuleCatalog.Default.Find(""));
    }

    [Fact]
    public void Declaring_a_rule_twice_is_refused()
    {
        var rule = RuleCatalog.Default.All[0];
        Assert.Throws<ArgumentException>(() => new RuleCatalog([rule, rule]));
    }
}
