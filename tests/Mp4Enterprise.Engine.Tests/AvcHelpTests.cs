using Mp4Enterprise.Engine.Codecs.Avc;

namespace Mp4Enterprise.Engine.Tests;

public sealed class AvcHelpTests
{
    [Fact]
    public void EveryRecordedRowPathHasHelp()
    {
        var ids = AvcHelp.All.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        var missing = AvcInventory.Collect().Keys.Where(path => !ids.Contains(path)).ToList();

        Assert.True(missing.Count == 0, "rows without help: " + string.Join(", ", missing));
    }

    [Fact]
    public void IdsAreUniqueAndTextIsPlainAndBounded()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var entry in AvcHelp.All)
        {
            if (!seen.Add(entry.Id)) problems.Add("duplicate id " + entry.Id);
            if (string.IsNullOrWhiteSpace(entry.Summary)) problems.Add("empty summary " + entry.Id);
            else if (entry.Summary.Length > 120) problems.Add(entry.Id + ": summary has " + entry.Summary.Length + " chars");
            if (entry.Detail is { Length: > 400 }) problems.Add(entry.Id + ": detail has " + entry.Detail.Length + " chars");
            if (entry.Summary.Contains("  ", StringComparison.Ordinal)) problems.Add(entry.Id + ": double space");
            if (entry.Source is not null && !entry.Source.StartsWith("ITU-T H.264", StringComparison.Ordinal) && !entry.Source.StartsWith("ISO/IEC 14496-15", StringComparison.Ordinal))
                problems.Add(entry.Id + ": unexpected source " + entry.Source);
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void ParameterSetHelpIsAvailableUnderBothPrefixes()
    {
        var ids = AvcHelp.All.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("avcC.sps.vui.nal_hrd.cpb_cnt_minus1", ids);
        Assert.Contains("nal.sps.vui.vcl_hrd.time_offset_length", ids);
        Assert.Contains("avcC.pps.transform_8x8_mode_flag", ids);
        Assert.Contains("nal.pps.transform_8x8_mode_flag", ids);
        Assert.Contains("nal.slice.delta_pic_order_cnt[1]", ids);
    }
}
