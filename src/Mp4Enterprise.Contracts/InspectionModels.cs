using Mp4Enterprise.Core;

namespace Mp4Enterprise.Contracts;

public sealed record InspectionLimits
{
    public int TimeoutSeconds { get; init; } = 900;
    public long MaxReadBytes { get; init; } = long.MaxValue;
    public long MaxStateBytes { get; init; } = 1L << 30;
    public long LightBytesPerTrack { get; init; } = 256L << 20;
    public int MaxSamplesPerTrack { get; init; } = 5_000_000;
    public long MaxSamplesPerFile { get; init; } = 8_000_000;
    public int MaxChunksPerTrack { get; init; } = 8_000_000;

    public void Validate()
    {
        if (TimeoutSeconds is < 1 or > 86_400 || MaxReadBytes < 1 ||
            MaxStateBytes is < 1 or > (2L << 30) || LightBytesPerTrack < 1 ||
            MaxSamplesPerTrack is < 1 or > 20_000_000 || MaxSamplesPerFile is < 1 or > 32_000_000 ||
            MaxChunksPerTrack is < 1 or > 20_000_000)
            throw new ArgumentException("Analysis limits are outside their supported bounds.");
    }
}

public sealed record InspectionSummary(string RevisionId, InspectionState State, string InputPath,
    long FileSize, int BoxCount, int TrackCount, long SampleCount, long BytesRead, double ElapsedMilliseconds,
    long Errors, long Warnings, long Information, bool Fragmented, string Scope);

public sealed record CoverageDto(string Stage, int Track, string Scope, string State, string Reason,
    bool Degrades, string? Detail);
public sealed record FactDto(string Group, string Name, string Value, string? Meaning);
public sealed record TrackDto(int Ordinal, uint TrackId, string Handler, string Codec, uint TimeScale,
    long Samples, long DeclaredSamples, ulong Bytes, double DurationSeconds, int AnalyzedSamples,
    IReadOnlyList<FactDto> Facts);
public sealed record FindingDto(string Key, string RuleId, Severity Severity, FindingBasis Basis, string Message,
    string Subject, long? Offset, string? FieldPath, long Count)
{
    public IReadOnlyList<EvidenceDto> Evidence { get; init; } = [];
}
public sealed record EvidenceDto(string Name, string Value);
public sealed record RuleParameterDto(string Name, string Value, string Meaning);
public sealed record RuleDto(string Id, int Revision, Severity Severity, FindingBasis Basis, string Title,
    string Explanation, string WhatToCheck, string? Source)
{
    public IReadOnlyList<RuleParameterDto> Parameters { get; init; } = [];
}
public sealed record SampleRangeDto(long First, long Last);
public sealed record RuleHitsDto(string RuleId, int Track, IReadOnlyList<long> Counts,
    IReadOnlyList<IReadOnlyList<SampleRangeDto>> Ranges, bool RangesTruncated);
public sealed record ProducerDto(string Kind, string Name, string Value, string? Detail);

/// <summary>An external executable as it was identified before use; <see cref="Available"/> false means the checks that need it did not run.</summary>
public sealed record ToolDto(string Role, string Path, bool Available, string? Reason, string? Detail, long? Length,
    string? Sha256, string? VersionLine, string? Version, string? Configuration)
{
    public IReadOnlyList<string> Libraries { get; init; } = [];
    public IReadOnlyList<string> Capabilities { get; init; } = [];
}

/// <summary>One process run exactly as launched. An exit code of zero is an observation about the run, not about the media.</summary>
public sealed record ToolRunDto(string Purpose, int Track, string Program, IReadOnlyList<string> Arguments, string End,
    int? ExitCode, double ElapsedMilliseconds, long StdoutBytes, long StderrBytes, long StderrLines,
    IReadOnlyList<string> Stderr, string? Detail);

public sealed record ProbePacketsDto(long Count, long Bytes, long Key, long FlaggedCorrupt, long Compared, long Mismatched,
    long? FirstMismatchSample, long NotJudged);

/// <summary>A stream as FFprobe reported it. Null values were not printed by the tool. Track is 0 when no single track matches.</summary>
public sealed record ProbeStreamDto(int Index, string? Id, string? CodecType, string? CodecName, string? Profile,
    int? Width, int? Height, string? PixelFormat, int? SampleRate, int? Channels, string? TimeBase, long? StartPts,
    long? DurationTs, long? Frames, int Track, string Association)
{
    public ProbePacketsDto? Packets { get; init; }
}

public sealed record DecodeMessageDto(string Kind, string Level, string Component, string Text, string Example, long Count, bool OutputSide);

/// <summary>
/// What one decode run reported. StartSeconds is null for a run over the whole stream; otherwise it is a timestamp in
/// the stream's own timeline, which need not start at zero. There is no "passed" value: a run without messages only
/// shows that this build accepted the data, and a run without frames or output time shows nothing at all.
/// </summary>
public sealed record DecodeRunDto(int Track, int StreamIndex, double? StartSeconds, double? DurationSeconds, int Run,
    bool ReachedEnd, long? Frames, long? OutTimeMicroseconds, long Errors, long Warnings, long Concealment,
    long OutputSideLines, long OtherLines, long LinesNotListed, IReadOnlyList<DecodeMessageDto> Messages);

/// <summary>Observations of external tools, kept apart from the native analysis. Caveat applies to every decode run listed.</summary>
public sealed record ExternalToolsDto(ProbeMode Probe, DecodeMode Decode, string Caveat, IReadOnlyList<ToolDto> Tools,
    IReadOnlyList<ToolRunDto> Runs, IReadOnlyList<ProbeStreamDto> Streams, IReadOnlyList<DecodeRunDto> Decodes);

public sealed record InspectionReport(InspectionSummary Summary, InspectionLimits Limits, BitstreamMode Bitstream,
    IReadOnlyList<TrackDto> Tracks, IReadOnlyList<CoverageDto> Coverage, IReadOnlyList<FindingDto> Findings,
    IReadOnlyList<RuleDto> Rules, IReadOnlyList<ProducerDto> Producer)
{
    public IReadOnlyList<RuleHitsDto> RuleHits { get; init; } = [];
    /// <summary>Null when no external probe or decode was requested.</summary>
    public ExternalToolsDto? ExternalTools { get; init; }
}

public sealed record ProgressDto(string Stage, int Track, string Kind, string Message, double Fraction);
public sealed record OutlineRowDto(long Index, string Key, int Depth, bool Expandable, bool Expanded,
    string Label, string Time, string Offset, string Size, string Info, Severity? Mark);
public sealed record OutlinePageDto(string View, long Version, long TotalRows, long FirstRow,
    IReadOnlyList<OutlineRowDto> Rows, string Outcome = "ok", long SelectedRow = -1);
public sealed record HelpDto(string Id, string Summary, string? Detail, string? Source);
public sealed record FieldDto(string Section, int Depth, string Path, string Name, string Value, string? Meaning,
    long Offset, int Length, int BitStart, int BitLength, bool IsGroup, Severity? Mark, HelpDto? Help);
public sealed record DetailsDto(string Key, string Title, string Subtitle, string Status, string StatusText,
    int TotalFields, int FirstField, bool Truncated, IReadOnlyList<FieldDto> Fields,
    IReadOnlyList<FindingDto> Findings, string? Subject, HelpDto? Help)
{
    public long FindingsOmitted { get; init; }
}
