using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

/// <summary>
/// Rules about the sample tables (stts, ctts, stsc, stsz, stco and friends) and the sample positions they imply.
/// Some are found while locating the tables, some while the index is built from them and some while the positions
/// are checked against the file; the rule text is the same wherever they are raised.
/// </summary>
internal static class TableRules
{
    public static readonly RuleInfo Missing = new("table.missing", Severity.Error, FindingBasis.Spec,
        "Sample table box missing",
        "A box that locates or times the samples is absent from the sample table (stbl): stts (durations), stsz or stz2 (sizes), stsc (samples per chunk) or stco/co64 (chunk positions). Without all of them the samples cannot be found in the file.",
        "A moov cut off while it was being written loses its last boxes first. Compare with the box tree: which tables survived?")
    { Source = new("ISO/IEC 14496-12", "Sample Table Box (stbl)") };

    public static readonly RuleInfo Duplicate = new("table.duplicate", Severity.Warning, FindingBasis.Spec,
        "Sample table box appears more than once",
        "A sample table box occurs twice inside the same stbl. Only one of them can be right; the tool reads the first and ignores the rest, but other players may pick the last one.",
        "A tool that appended tables instead of replacing them produces this.")
    { Source = new("ISO/IEC 14496-12", "Sample Table Box (stbl): at most one of each box") };

    public static readonly RuleInfo CountExceedsPayload = new("table.count-exceeds-payload", Severity.Error, FindingBasis.Spec,
        "Table declares more entries than the box holds",
        "The entry count at the start of the table is larger than the number of entries that fit in the box. Either the count is corrupt or the box size is wrong. Only the entries that are really present are used.",
        "If the box is the last thing before a truncation, the layout findings explain it; otherwise a writer wrote the count before the data and never updated it.")
    { Source = new("ISO/IEC 14496-12", "Sample table boxes (entry_count)") };

    public static readonly RuleInfo TrailingBytes = new("table.trailing-bytes", Severity.Info, FindingBasis.Heuristic,
        "Unused bytes after the table entries",
        "The box holds more bytes than its entry count accounts for. Readers ignore them, but a count that is too small hides real entries.",
        "Compare the entry count with the box size; a count that was never updated while samples kept being added looks like this.");

    public static readonly RuleInfo Stz2FieldSize = new("table.stz2-field-size", Severity.Error, FindingBasis.Spec,
        "Compact sample size field has an invalid width",
        "stz2 stores each sample size in 4, 8 or 16 bits. Any other field_size makes the sizes unreadable.",
        "The box is corrupt or was written by a tool that does not follow the specification.")
    { Source = new("ISO/IEC 14496-12", "Compact Sample Size Box (field_size)") };

    public static readonly RuleInfo SttsCountMismatch = new("table.stts-count-mismatch", Severity.Warning, FindingBasis.Spec,
        "Durations do not cover exactly the samples of the track",
        "The decoding-time table (stts) accounts for a different number of samples than the sample size table. Samples without an entry have no decoding time (they are given a duration of zero here), and entries beyond the last sample are ignored.",
        "Typical for files that were cut or repaired by a tool that updated one table and not the other.")
    { Source = new("ISO/IEC 14496-12", "Decoding Time to Sample Box"), MinSeverity = Severity.Warning, MaxSeverity = Severity.Error };

    public static readonly RuleInfo CttsCountMismatch = new("table.ctts-count-mismatch", Severity.Warning, FindingBasis.Spec,
        "Composition offsets do not cover exactly the samples of the track",
        "The composition-offset table (ctts) accounts for a different number of samples than the sample size table. Samples without an entry are treated as having no offset, which puts reordered (B) frames in the wrong presentation order. Entries beyond the last sample describe no sample: they are listed as evidence and take no part in the checks of composition times.",
        "Compare with the durations table; the two normally cover the same samples.")
    { Source = new("ISO/IEC 14496-12", "Composition Time to Sample Box"), MinSeverity = Severity.Info, MaxSeverity = Severity.Warning };

    public static readonly RuleInfo StscOrder = new("table.stsc-order", Severity.Warning, FindingBasis.Spec,
        "Chunk runs are out of order",
        "The sample-to-chunk table (stsc) must start at chunk 1 and its first_chunk values must increase. Otherwise the number of samples in each chunk, and therefore the position of every sample, cannot be derived reliably.",
        "Look at the entries of stsc in the table view.")
    { Source = new("ISO/IEC 14496-12", "Sample To Chunk Box (first_chunk)") };

    public static readonly RuleInfo StscZeroRun = new("table.stsc-zero-run", Severity.Warning, FindingBasis.Spec,
        "A chunk run holds zero samples",
        "An stsc entry declares samples_per_chunk = 0, so the chunks of that run carry no samples. This is almost certainly a corrupt entry.",
        "Look at the entries of stsc in the table view.")
    { Source = new("ISO/IEC 14496-12", "Sample To Chunk Box (samples_per_chunk)") };

    public static readonly RuleInfo StscDescriptionIndex = new("table.stsc-desc-index", Severity.Error, FindingBasis.Spec,
        "Chunk refers to a sample description that does not exist",
        "An stsc entry selects a sample description (codec setup) number that is zero or larger than the number of entries in stsd. The samples of those chunks cannot be decoded with any known configuration.",
        "Compare the number in stsc with the entries listed in stsd.")
    { Source = new("ISO/IEC 14496-12", "Sample To Chunk Box (sample_description_index)") };

    public static readonly RuleInfo StscChunkRange = new("table.stsc-chunk-range", Severity.Warning, FindingBasis.Spec,
        "Chunk run starts after the last chunk",
        "An stsc entry starts at a chunk number that is larger than the number of chunks in stco/co64, so it never applies.",
        "A chunk offset table that was cut, or an stsc that was not trimmed together with it.")
    { Source = new("ISO/IEC 14496-12", "Sample To Chunk Box (first_chunk)") };

    public static readonly RuleInfo StscSampleMismatch = new("table.stsc-sample-mismatch", Severity.Error, FindingBasis.Spec,
        "Chunk tables do not account for all samples",
        "Following stsc and stco/co64, the samples that fit into the chunks are fewer or more than the sample count in stsz/stz2. Samples that cannot be placed in a chunk cannot be located in the file.",
        "Typical for a recording whose chunk tables were not finished; the missing samples may still exist in mdat. Chunk tables that could hold more samples than stsz lists are only a warning: the surplus has no size and is ignored.")
    { Source = new("ISO/IEC 14496-12", "Sample To Chunk Box / Chunk Offset Box / Sample Size Box"), MinSeverity = Severity.Warning, MaxSeverity = Severity.Error };

    public static readonly RuleInfo StssOrder = new("table.stss-order", Severity.Warning, FindingBasis.Interop,
        "Sync sample numbers are not in increasing order",
        "The sync sample table (stss) must list keyframes in strictly increasing order. Duplicates or out-of-order entries make some players lose keyframes after the disorder, which breaks seeking.",
        "Look at the entries of stss in the table view.")
    { Source = new("ISO/IEC 14496-12", "Sync Sample Box (sample_number)") };

    public static readonly RuleInfo StssRange = new("table.stss-range", Severity.Error, FindingBasis.Spec,
        "Sync sample number outside the track",
        "stss lists a sample number that is zero or larger than the number of samples in the track.",
        "Look at the entries of stss in the table view; the table may belong to a longer version of the video.")
    { Source = new("ISO/IEC 14496-12", "Sync Sample Box (sample_number)") };

    public static readonly RuleInfo StssEmpty = new("table.stss-empty", Severity.Warning, FindingBasis.Interop,
        "Sync sample table is present but empty",
        "An empty stss means that no sample is a sync (random access) sample, so players cannot start decoding anywhere except possibly the first sample and seeking breaks. A track in which every sample is a sync sample should omit stss instead.",
        "Check which tool wrote the table; the usual cause is a writer that never recorded a keyframe.")
    { Source = new("ISO/IEC 14496-12", "Sync Sample Box") };

    public static readonly RuleInfo FirstSampleNotSync = new("table.first-sample-not-sync", Severity.Warning, FindingBasis.Interop,
        "The first sample is not a sync sample",
        "Decoding has to start at a sync sample. When the first sample of a video track is not marked as one, players cannot begin playback from the start, and a recording that starts in the middle of a GOP shows grey or broken pictures until the first keyframe.",
        "Check whether the first samples were cut away from a longer recording. Open GOP recordings and gradual decoder refresh streams can legitimately start this way, which is why 'rap ' and 'roll' sample groups are consulted first.")
    { Source = new("ISO/IEC 14496-12", "Sync Sample Box") };

    public static readonly RuleInfo SampleSizeZero = new("table.sample-size-zero", Severity.Warning, FindingBasis.Heuristic,
        "Samples of size zero",
        "A sample with no bytes cannot hold a video frame or an audio frame. In video and audio tracks this usually marks a frame that was dropped or never written.",
        "Zero-size samples are legitimate in some timed-metadata and subtitle tracks, where they mean 'nothing to show in this interval'.")
    { MinSeverity = Severity.Info };

    public static readonly RuleInfo OffsetPastEof = new("table.offset-past-eof", Severity.Error, FindingBasis.Spec,
        "Samples located beyond the end of the file",
        "The tables place samples at positions that are not inside the file. The data was never written or the file was cut after its movie box was written: an interrupted copy or upload usually looks like this.",
        "Compare the file size with the size at the source. Samples before the cut are normally still playable.")
    { Source = new("ISO/IEC 14496-12", "Chunk Offset Box / Sample Size Box") };

    public static readonly RuleInfo OffsetOutsideMdat = new("table.offset-outside-mdat", Severity.Warning, FindingBasis.Interop,
        "Samples located outside the media data box",
        "Samples are placed at positions that are inside the file but not inside any mdat box (nor an external or item data area). The bytes there are other boxes, so a decoder would be fed garbage.",
        "Offsets that are consistently shifted by the same amount point to a writer or editor that moved mdat without updating stco/co64.");

    public static readonly RuleInfo ChunkOverlap = new("table.chunk-overlap", Severity.Warning, FindingBasis.Interop,
        "Two chunks overlap in the file",
        "Following the tables, two runs of samples occupy the same bytes. Sample data of different samples cannot be the same bytes (apart from deliberate sharing), so at least one table is wrong.",
        "Check stsz and stsc first; a wrong samples_per_chunk shifts every following sample.");

    public static readonly RuleInfo UnreferencedMdat = new("table.unreferenced-mdat", Severity.Info, FindingBasis.Heuristic,
        "Media data that no sample refers to",
        "Part of mdat is not referenced by any sample of any track. That is normal for padding and for data of tracks this tool does not index; a large unreferenced tail in a file with a broken or missing sample table suggests frames that can be recovered.",
        "Compare the size of the unreferenced area with the size of an average sample.");

    public static readonly RuleInfo StcoWrap = new("table.stco-wrap", Severity.Warning, FindingBasis.Interop,
        "Chunk offsets look truncated to 32 bits",
        "The file is larger than 4 GiB but the chunk offsets (stco) are 32-bit and decrease, as if the real offsets were cut modulo 2^32. Players seek to the wrong place for every sample after the wrap. A 64-bit table (co64) is needed for files this large.",
        "Rewrite the file with a muxer that uses co64, or have the offsets reconstructed.");

    public static IReadOnlyList<RuleInfo> All { get; } =
    [
        Missing, Duplicate, CountExceedsPayload, TrailingBytes, Stz2FieldSize, SttsCountMismatch, CttsCountMismatch,
        StscOrder, StscZeroRun, StscDescriptionIndex, StscChunkRange, StscSampleMismatch, StssOrder, StssRange,
        StssEmpty, FirstSampleNotSync, SampleSizeZero, OffsetPastEof, OffsetOutsideMdat, ChunkOverlap, UnreferencedMdat,
        StcoWrap
    ];
}
