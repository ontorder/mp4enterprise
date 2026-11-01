namespace Mp4Enterprise.Core;

public enum InspectionState { Completed, Partial, Cancelled, Failed }

public sealed record ScanLimits
{
    public int MaxBoxes { get; init; } = 10_000;
    public int MaxDepth { get; init; } = 24;
    public long MaxHeaderBytes { get; init; } = 1_048_576;
    public int TimeoutSeconds { get; init; } = 60;

    public void Validate()
    {
        if (MaxBoxes is < 1 or > 50_000 || MaxDepth is < 1 or > 64 ||
            MaxHeaderBytes is < 32 or > 16_777_216 || TimeoutSeconds is < 1 or > 600)
            throw new ArgumentException("Inspection limits exceed supported bounds.");
    }
}

public sealed record BoxHeader(int Index, int? ParentIndex, int Depth, string Type,
    string TypeHex, long Offset, ulong DeclaredSize, long AvailableSize,
    int HeaderSize, string HeaderHex, bool ExtendsToEnd, string Disposition);

public sealed record Finding(string Code, string Severity, long Offset, string Message);

public sealed record InspectionSummary(string RevisionId, string InputPath, long FileSize,
    InspectionState State, string StopReason, string FormatEvidence, int BoxCount,
    long HeaderBytesRead, int FindingCount, DateTimeOffset StartedAt, DateTimeOffset FinishedAt)
{
    public string Scope { get; init; } =
        "Box headers and known structural containers only. Payloads, sample tables, codecs and playback are not validated.";
}

public sealed record InspectionSnapshot(InspectionSummary Summary,
    IReadOnlyList<BoxHeader> Boxes, IReadOnlyList<Finding> Findings);
