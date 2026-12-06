using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs.Aac;
using Mp4Enterprise.Engine.Codecs.Avc;
using Mp4Enterprise.Engine.Features.ExternalTools;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.Validate;

namespace Mp4Enterprise.Engine.Features.OpenMedia;

/// <summary>
/// The one list of every rule the engine can report. A finding carries only a rule id; its title, explanation and
/// "what to check" text are looked up here, so the wording exists in exactly one place and reports of any age can still
/// be explained by the rule revision they quote.
/// </summary>
internal sealed class RuleCatalog
{
    private readonly Dictionary<string, RuleInfo> byId;

    public RuleCatalog(IEnumerable<RuleInfo> rules)
    {
        var all = new List<RuleInfo>();
        byId = new Dictionary<string, RuleInfo>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            if (!byId.TryAdd(rule.Id, rule)) throw new ArgumentException($"Rule id '{rule.Id}' is declared twice.", nameof(rules));
            all.Add(rule);
        }
        All = all;
    }

    public static RuleCatalog Default { get; } = new(
    [
        .. BoxRules.All,
        .. LayoutRules.All,
        .. MovieRules.All,
        .. TableRules.All,
        .. FragmentRules.All,
        .. TimeRules.All,
        .. BoxDescriberRules.All,
        .. AvcRules.All,
        .. AacRules.All,
        .. ColorRules.All,
        .. ExternalRules.All
    ]);

    public IReadOnlyList<RuleInfo> All { get; }

    public RuleInfo? Find(string id) => byId.GetValueOrDefault(id);
}
