using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Codecs.Aac;
using Mp4Enterprise.Engine.Codecs.Avc;

namespace Mp4Enterprise.Engine.Features.OpenMedia;

/// <summary>The codec analyzers the pipeline may use, chosen by the sample entry type of a track. A track nobody handles is reported as skipped, never as clean.</summary>
internal sealed class AnalyzerRegistry(IReadOnlyList<ICodecAnalyzer> analyzers)
{
    public static AnalyzerRegistry Default { get; } = new(BuiltIn());

    public static AnalyzerRegistry None { get; } = new([]);

    public IReadOnlyList<ICodecAnalyzer> Analyzers { get; } = analyzers;

    public ICodecAnalyzer? For(string sampleEntryType)
    {
        foreach (var analyzer in Analyzers)
            if (analyzer.Handles(sampleEntryType)) return analyzer;
        return null;
    }

    private static List<ICodecAnalyzer> BuiltIn() => [new AvcAnalyzer(), new AacAnalyzer()];
}
