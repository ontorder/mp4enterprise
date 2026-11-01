using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.TestSupport;
using Xunit.Abstractions;

namespace Mp4Enterprise.Engine.Tests;

public sealed class ValidateTests(ITestOutputHelper output)
{
    public static TheoryData<string> Fixtures() => MovieParserTests.Fixtures();

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Healthy_fixture_validates_with_no_finding_above_info(string fixture)
    {
        var analyzed = TestPipeline.Run(TestFiles.FixtureBytes(fixture));
        foreach (var finding in analyzed.Everything)
            output.WriteLine($"{finding.Severity,-7} {finding.RuleId} {finding.Subject}: {finding.Message}");
        foreach (var entry in analyzed.Validation.Coverage)
            output.WriteLine($"coverage {entry.Scope} track {entry.Track}: {entry.State} {entry.Reason} {entry.Detail}");

        Assert.DoesNotContain(analyzed.Everything, f => f.Severity >= Severity.Warning);
        if (!analyzed.Movie.IsFragmented)
            Assert.All(analyzed.Validation.Coverage, c => Assert.Equal(CoverageState.Complete, c.State));
    }
}
