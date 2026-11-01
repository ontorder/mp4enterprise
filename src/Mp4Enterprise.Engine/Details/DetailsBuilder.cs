using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Details;

/// <summary>
/// Builds the details page of any entity of an analysed file, on demand. The snapshot is the source of truth and is only
/// read; the few bytes a page re-reads from the file (a box's fields, a sample's start) come through the open source, and
/// only after the file is confirmed to be the one that was analysed. A key that names nothing, a stale key, a cancelled
/// request or a file that has gone away each produce a page that says so; the builder never throws for them.
/// </summary>
internal sealed class DetailsBuilder
{
    /// <summary>Rows of a table window when the request does not say.</summary>
    public const int DefaultRows = 200;
    /// <summary>The most rows one request can ask for, whatever the client sends.</summary>
    public const int MaxRows = 1000;

    private readonly MediaSnapshot snapshot;
    private readonly IMediaSource source;
    private readonly Func<string?>? verifySource;
    private readonly HelpCatalog help;
    private readonly RuleCatalog rules;

    /// <param name="verifySource">Returns null while the file on disk is the one that was analysed, else a short reason ("source-changed", "source-missing", "source-unavailable"); see <see cref="FileIdentity.Verify"/>.</param>
    public DetailsBuilder(MediaSnapshot snapshot, IMediaSource source, Func<string?>? verifySource = null, HelpCatalog? help = null, RuleCatalog? rules = null)
    {
        this.snapshot = snapshot;
        this.source = source;
        this.verifySource = verifySource;
        this.help = help ?? EngineHelp.Catalog;
        this.rules = rules ?? RuleCatalog.Default;
    }

    public DetailsPage Build(DetailsRequest request, CancellationToken cancellation = default)
    {
        var key = request.Key;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var status = ReadsBytes(key.Kind) ? ReadStatus() : DetailsStatus.Ok;
            var context = new DetailsContext(snapshot, source, request, help, rules, cancellation, status);
            return key.Kind switch
            {
                EntityKind.File => FilePage.Build(context),
                EntityKind.Track => TrackPage.Build(context, ClampToInt(key.A)),
                EntityKind.Second or EntityKind.Gop => GroupPage.Build(context, key),
                EntityKind.Chunk => ChunkPage.Build(context, key),
                EntityKind.Sample => SamplePage.Build(context, key),
                EntityKind.Box => BoxPage.Build(context, key.A),
                EntityKind.Gap => GapPage.Build(context, key.A),
                EntityKind.Finding => FindingPage.Build(context, key.A),
                _ => Unknown(key, "This kind of entity has no details page.")
            };
        }
        catch (OperationCanceledException)
        {
            return Failed(key, DetailsStatus.Interrupted, "Interrupted", "The request was cancelled, or ran out of time, before the page was complete.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return Failed(key, DetailsStatus.SourceUnavailable, "Unavailable", "The file could not be read: " + PageText.Safe(e.Message));
        }
    }

    /// <summary>The page for a key that names nothing in the snapshot.</summary>
    internal static DetailsPage Unknown(EntityKey key, string text) => Failed(key, DetailsStatus.UnknownEntity, "Unknown", text);

    private static DetailsPage Failed(EntityKey key, DetailsStatus status, string title, string text)
    {
        var recorder = new FieldRecorder(title);
        recorder.Section(title);
        recorder.Note(text);
        return new DetailsPage(key, title, key.ToString(), recorder.Complete()) { Status = status, StatusText = text };
    }

    /// <summary>Only the pages that re-read bytes need the file to be unchanged; the others are derived from the snapshot alone.</summary>
    private static bool ReadsBytes(EntityKind kind) => kind is EntityKind.Box or EntityKind.Gap or EntityKind.Sample;

    private DetailsStatus ReadStatus() => verifySource?.Invoke() switch
    {
        null => DetailsStatus.Ok,
        "source-changed" => DetailsStatus.SourceChanged,
        _ => DetailsStatus.SourceUnavailable
    };

    private static int ClampToInt(long value) => (int)Math.Clamp(value, 0, int.MaxValue);
}
