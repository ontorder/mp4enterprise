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

/// <summary>What an external probe (FFprobe) is asked to observe. Its output is an observation of that tool, never a native fact.</summary>
public enum ProbeMode
{
    /// <summary>No external probe runs.</summary>
    Off,
    /// <summary>Stream and format facts only.</summary>
    Streams,
    /// <summary>Stream facts plus every demuxed packet, compared with the native sample index.</summary>
    Packets
}

/// <summary>How much an external decoder (FFmpeg) is asked to decode. No mode can prove that a file is undamaged.</summary>
public enum DecodeMode
{
    /// <summary>Nothing is decoded.</summary>
    Off,
    /// <summary>A bounded number of time windows per audio/video track; the rest of the stream is not decoded.</summary>
    Sampled,
    /// <summary>Every audio/video track from its first to its last sample.</summary>
    Full
}
