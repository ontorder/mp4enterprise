using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Codecs;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Tests;

/// <summary>Calls every sample whatever <c>kind</c> says (audio tracks are all <see cref="SampleKind.Audio"/>), so that views of an analysed track can be tested without a codec.</summary>
internal sealed class FakeAnalysis(int count, Func<int, SampleKind> kind, Func<int, bool> examined) : ITrackAnalysis
{
    public string Codec => "fake";
    public int SamplesAnalyzed => Enumerable.Range(0, count).Count(examined);

    public ObservationHead HeadAt(int sample) =>
        sample >= 0 && sample < count && examined(sample) ? new ObservationHead(kind(sample), ObservationFlags.Examined, 0) : default;

    public string KindLabel(int sample) => !HeadAt(sample).Examined ? "?" : kind(sample) switch
    {
        SampleKind.Idr => "IDR",
        SampleKind.I => "I",
        SampleKind.P => "P",
        SampleKind.B => "B",
        SampleKind.Audio => "AAC",
        _ => "other"
    };

    public string Summary(int sample) => HeadAt(sample).Examined ? "fake " + sample : "";
    public void DescribeSample(int sample, IMediaSource source, FieldRecorder recorder) { }
    public int EpochCount => 0;
    public void DescribeEpoch(int epoch, FieldRecorder recorder) { }
    public IReadOnlyList<AnalysisFact> Facts { get; } = [];
    public BitstreamColorEvidence? Color => null;
}

internal sealed class FakeAnalyzer(Func<int, SampleKind> video, Func<int, bool>? examined = null) : ICodecAnalyzer
{
    public string Name => "fake";
    public bool Handles(string sampleEntryType) => true;

    public TrackAnalysisOutcome Analyze(TrackAnalysisContext context) =>
        new(new FakeAnalysis(context.Track.Index.Count, context.Track.HandlerType == "soun" ? static _ => SampleKind.Audio : video, examined ?? (static _ => true)),
            [CoverageEntry.Complete(OpenMediaPipeline.BitstreamStage, context.Track.Ordinal, "fake")]);
}

/// <summary>A snapshot together with the bytes it was made from, for tests that read the file again (details) and for those that do not.</summary>
internal sealed class OpenedFile(MediaSnapshot snapshot, MemoryMediaSource source) : IDisposable
{
    public MediaSnapshot Snapshot { get; } = snapshot;
    public MemoryMediaSource Source { get; } = source;
    public void Dispose() => Source.Dispose();
}

internal static class Snapshots
{
    public static OpenedFile Keep(byte[] data, AnalysisOptions? options = null, AnalyzerRegistry? registry = null)
    {
        var source = new MemoryMediaSource(data);
        var identity = new FileIdentity("memory", data.Length, DateTime.UnixEpoch);
        return new OpenedFile(OpenMediaPipeline.Run(source, identity, options ?? AnalysisOptions.Default, registry ?? AnalyzerRegistry.None, null, CancellationToken.None), source);
    }

    public static MediaSnapshot Open(byte[] data, AnalysisOptions? options = null, AnalyzerRegistry? registry = null)
    {
        using var opened = Keep(data, options, registry);
        return opened.Snapshot;
    }

    /// <summary>A video track of <paramref name="samples"/> samples of ten bytes lasting <paramref name="delta"/> ticks each (timescale 1000), with a sync sample every <paramref name="gop"/> samples.</summary>
    public static TrackSpec Video(int samples, uint delta, int gop, int slot = 0)
    {
        var sync = Enumerable.Range(0, (samples + gop - 1) / gop).Select(g => (uint)(g * gop + 1)).ToArray();
        return Shaped(TrackSpec.Video(slot), samples, delta).Table(Mp4Bytes.Stss(sync));
    }

    /// <summary>The same for an audio track, in which every sample is a sync sample.</summary>
    public static TrackSpec Audio(int samples, uint delta, int slot = 1) => Shaped(TrackSpec.Audio(slot), samples, delta);

    private static TrackSpec Shaped(TrackSpec track, int samples, uint delta) => track
        .Timed(((uint)samples, delta))
        .Table(Mp4Bytes.Stsz(Enumerable.Repeat(10u, samples).ToArray()))
        .Table(Mp4Bytes.Stsc((1, (uint)samples, 1)));
}
