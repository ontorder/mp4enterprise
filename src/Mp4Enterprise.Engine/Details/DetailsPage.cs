using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Details;

/// <summary>Why a page holds less than it should. Stable codes: a client maps them to wording, a script compares them.</summary>
internal enum DetailsStatus : byte
{
    Ok,
    /// <summary>The key names nothing in this snapshot (stale, out of range or made up).</summary>
    UnknownEntity,
    /// <summary>The file on disk is no longer the one that was analysed, so bytes read now would be described wrongly.</summary>
    SourceChanged,
    /// <summary>Bytes could not be read; the page shows what is known without them.</summary>
    SourceUnavailable,
    /// <summary>The request was cancelled or ran out of time before the page was complete.</summary>
    Interrupted
}

/// <summary>Bytes of the file: <see cref="Length"/> bytes starting at <see cref="Offset"/>.</summary>
internal readonly record struct ByteRange(long Offset, long Length)
{
    public long End => Offset + Length;
}

/// <summary>A finding that concerns the thing a page describes. <see cref="Key"/> addresses it in the findings list.</summary>
internal sealed record RelatedFinding(EntityKey Key, Severity Severity, FindingBasis Basis, string RuleId, string Message, long Count);

/// <summary>
/// Asks for the details of one entity. <see cref="FirstRow"/> and <see cref="Rows"/> window the one table a box can hold
/// (the entries of stts, stco, ...), so a table of a million entries is read a page at a time; other entities ignore them.
/// </summary>
internal sealed record DetailsRequest(EntityKey Key)
{
    public long FirstRow { get; init; }
    public int Rows { get; init; } = DetailsBuilder.DefaultRows;
}

/// <summary>
/// Everything the details pane shows for one entity: a title, the sections of field rows (each row carrying the byte range
/// it came from, its explanation id and a severity mark), the findings that concern it and the file bytes it occupies.
/// Pages are produced on demand from the immutable snapshot and a few re-read bytes; nothing here is cached or shared.
/// </summary>
internal sealed record DetailsPage(EntityKey Key, string Title, string Subtitle, FieldDocument Document)
{
    public DetailsStatus Status { get; init; }
    /// <summary>One sentence for the operator when <see cref="Status"/> is not <see cref="DetailsStatus.Ok"/>; otherwise empty.</summary>
    public string StatusText { get; init; } = "";
    /// <summary>The explanation of the entity itself (for a box, <c>box.&lt;type&gt;</c>); field explanations are looked up per row by path.</summary>
    public HelpEntry? Help { get; init; }
    public IReadOnlyList<RelatedFinding> Findings { get; init; } = [];
    /// <summary>Findings that concern the entity but are not listed because there are too many.</summary>
    public long FindingsOmitted { get; init; }
    /// <summary>The bytes of the file this entity occupies, when it occupies any.</summary>
    public ByteRange? Bytes { get; init; }
    /// <summary>For a finding: the entity it is about, so a client can offer to go there.</summary>
    public EntityKey? Subject { get; init; }
}
