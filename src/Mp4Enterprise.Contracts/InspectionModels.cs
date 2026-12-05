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

public sealed record InspectionReport(InspectionSummary Summary, InspectionLimits Limits, BitstreamMode Bitstream,
    IReadOnlyList<TrackDto> Tracks, IReadOnlyList<CoverageDto> Coverage, IReadOnlyList<FindingDto> Findings,
    IReadOnlyList<RuleDto> Rules, IReadOnlyList<ProducerDto> Producer)
{
    public IReadOnlyList<RuleHitsDto> RuleHits { get; init; } = [];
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
