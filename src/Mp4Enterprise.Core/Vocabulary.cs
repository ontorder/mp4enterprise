namespace Mp4Enterprise.Core;

public enum Severity { Info, Warning, Error }

/// <summary>Why a rule exists: how much a finding can be trusted by an operator.</summary>
public enum FindingBasis
{
    /// <summary>A normative requirement of the container/codec specification.</summary>
    Spec,
    /// <summary>Compatible players or demuxers are known to reject or mishandle this.</summary>
    Interop,
    /// <summary>A statistical or experience-based suspicion; never proof of corruption.</summary>
    Heuristic,
    /// <summary>The analysis could not look at something; this is a coverage statement, not a defect.</summary>
    Limitation
}

public enum InspectionState { Completed, Partial, Cancelled, Failed }

/// <summary>How deeply sample payloads are read by the bitstream stage.</summary>
public enum BitstreamMode
{
    /// <summary>Container structure and sample tables only.</summary>
    Off,
    /// <summary>NAL/frame headers only; payload bytes are skipped (bounded random reads).</summary>
    Light,
    /// <summary>Every payload byte of every analyzed track is read and checked.</summary>
    Full
}
