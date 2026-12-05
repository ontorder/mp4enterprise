using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Codecs.Avc;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Boxes;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Details;

/// <summary>One box whose fields are to be listed: where it sits in the file, the recorder to list them into and, on demand, its payload bytes.</summary>
internal sealed class BoxFieldRequest(DetailsContext context, BoxNode node, FieldRecorder recorder)
{
    private byte[]? payload;

    public DetailsContext Context { get; } = context;
    public BoxNode Node { get; } = node;
    public FieldRecorder Recorder { get; } = recorder;
    public MediaSnapshot Snapshot => Context.Snapshot;

    /// <summary>FourCC of the box that contains this one, or 0 at the top level.</summary>
    public uint ParentType
    {
        get
        {
            var parent = Snapshot.Tree.ParentOf(Node.Index);
            return parent < 0 ? 0 : Snapshot.Tree[parent].TypeCode;
        }
    }

    /// <summary>The track this box belongs to, or null for a box outside every track.</summary>
    public TrackModel? Track => Snapshot.TrackContaining(Node.Index);

    /// <summary>The payload as far as it is read (see <see cref="DetailsContext.MaxPayloadBytes"/>); read on first use, so a describer that streams its own window never pays for it.</summary>
    public byte[] Payload => payload ??= SourceBytes.Read(Context.Source, Node.PayloadOffset, Math.Min(Node.PayloadSize, DetailsContext.MaxPayloadBytes));

    /// <summary>True when <see cref="Payload"/> holds every payload byte the file has for this box.</summary>
    public bool PayloadComplete => Node.PayloadSize <= DetailsContext.MaxPayloadBytes && Payload.Length == Node.PayloadSize;

    /// <summary>The context box parsers take: they record into <see cref="Recorder"/> and report nothing, so showing a box never counts a finding twice.</summary>
    public BoxContext Box => new(Node.PayloadOffset, Node.Key, null, Recorder);

    /// <summary>The first bytes of the payload, without reading the rest.</summary>
    public byte[] Prefix(int count) => SourceBytes.Read(Context.Source, Node.PayloadOffset, Math.Min(Node.PayloadSize, count));
}

/// <summary>
/// Knows the fields of some boxes. Describers are tried in order; the first that recognises a box lists its fields (into a
/// section of its own choosing) and returns true. One that does not recognise the box returns false having recorded nothing.
/// New box families are added as describers, not by growing a switch.
/// </summary>
internal interface IBoxDescriber
{
    bool TryDescribe(BoxFieldRequest request);
}

/// <summary>Lists the fields of any box: the registered describers first, then a plain hex preview for what nobody decodes.</summary>
internal static class BoxFields
{
    private const int RawPreviewBytes = 128;

    /// <summary>Tried in this order. Specific describers come before the one that only lists the children of a container.</summary>
    public static IReadOnlyList<IBoxDescriber> Describers { get; } =
    [
        new MovieBoxDescriber(),
        new TableBoxDescriber(),
        new SampleEntryDescriber(),
        new ExtendedBoxDescriber(),
        new ContainerDescriber()
    ];

    public static void Describe(BoxFieldRequest request)
    {
        var recorder = request.Recorder;
        if (request.Node.PayloadSize == 0)
        {
            recorder.Section("Fields");
            recorder.Note("The box has no payload: there are no fields to show.");
            return;
        }

        foreach (var describer in Describers)
        {
            request.Context.ThrowIfCancelled();
            if (describer.TryDescribe(request)) return;
        }

        recorder.Section("Fields");
        recorder.Note("This tool does not decode the fields of this box; its first bytes are shown as they are in the file.");
        recorder.Section("Bytes");
        HexPreview.Record(request.Context, recorder, request.Node.PayloadOffset, request.Node.PayloadSize, RawPreviewBytes);
    }
}

internal sealed class ExtendedBoxDescriber : IBoxDescriber
{
    public bool TryDescribe(BoxFieldRequest request)
    {
        var node = request.Node;
        var isAvc = node.TypeCode == Fcc.Of("avcC");
        if (!isAvc && BoxDescribers.Find(node.TypeCode, request.ParentType) is null) return false;
        request.Recorder.Section("Fields");
        var entry = BoxInspection.Entry(request.Snapshot.Tree, node, request.Track);
        var box = request.Box;
        if (isAvc)
        {
            request.Recorder.Enter("avcC", "AVC decoder configuration");
            AvcDecoderConfig.Parse(request.Payload, box, entry?.Type);
            request.Recorder.Leave();
        }
        else
        {
            var movie = request.Snapshot.Movie;
            var trackIds = movie.Tracks.Select(t => t.TrackId).ToHashSet();
            // Sample groups in stbl describe the samples of the moov tables, which stsz counts.
            var samples = request.Track is { } track ? request.Snapshot.Index.ForTrack(track.Ordinal)?.Stats.DeclaredSamples : null;
            var hints = BoxInspection.Hints(node, movie, trackIds, entry, samples,
                request.Context.Request.FirstRow, request.Context.Rows);
            BoxDescribers.TryDescribe(node.TypeCode, request.ParentType,
                BoxInspection.PrefixOnly(node.TypeCode) ? [] : request.Payload, box, movie.IsQuickTime, hints);
        }
        if (!BoxInspection.PrefixOnly(node.TypeCode) && !request.PayloadComplete)
            request.Recorder.Note("Only the first 1 MiB of this payload is shown; fields beyond that limit are unavailable.");
        return true;
    }
}

/// <summary>ftyp, mvhd, tkhd, mdhd, hdlr and elst, decoded by the very parsers that read them during the scan.</summary>
internal sealed class MovieBoxDescriber : IBoxDescriber
{
    public bool TryDescribe(BoxFieldRequest request)
    {
        var code = request.Node.TypeCode;
        if (code != Fcc.Ftyp && code != Fcc.Styp && code != Fcc.Mvhd && code != Fcc.Tkhd && code != Fcc.Mdhd && code != Fcc.Hdlr && code != Fcc.Elst)
            return false;

        request.Recorder.Section("Fields");
        var payload = request.Payload;
        var box = request.Box;
        var index = request.Node.Index;
        var movieScale = request.Snapshot.Movie.TimeScale;
        if (code == Fcc.Ftyp || code == Fcc.Styp) FtypBox.Parse(payload, index, in box);
        else if (code == Fcc.Mvhd) MvhdBox.Parse(payload, index, in box);
        else if (code == Fcc.Tkhd) TkhdBox.Parse(payload, index, in box, movieScale);
        else if (code == Fcc.Mdhd) MdhdBox.Parse(payload, index, in box);
        else if (code == Fcc.Hdlr) HdlrBox.Parse(payload, index, in box);
        else ElstBox.Parse(payload, index, in box, movieScale, request.Track?.TimeScale ?? 0);
        return true;
    }
}

/// <summary>The sample-table boxes: a header and a window of entries read straight from the file.</summary>
internal sealed class TableBoxDescriber : IBoxDescriber
{
    public bool TryDescribe(BoxFieldRequest request)
    {
        var node = request.Node;
        if (!TableRows.Handles(node.TypeCode)) return false;
        var table = TableBoxes.Locate(new Mp4Enterprise.Engine.IO.PageReader(request.Context.Source), node, null);
        if (table is null)
        {
            request.Recorder.Section("Fields");
            request.Recorder.Note($"The {node.Type} box is too short for its own header, so no fields can be shown.");
            return true;
        }
        TableRows.Describe(request.Context, node, table, request.Track, request.Recorder);
        return true;
    }
}

/// <summary>A box that only holds other boxes: its fields are its children, listed so that each can be selected.</summary>
internal sealed class ContainerDescriber : IBoxDescriber
{
    private const int MaxChildren = 200;

    public bool TryDescribe(BoxFieldRequest request)
    {
        var node = request.Node;
        if (node.Disposition != BoxDisposition.Container) return false;

        request.Recorder.Section("Child boxes");
        request.Recorder.Note("This box only contains other boxes; select one to see its fields.");
        RecordChildren(request);
        return true;
    }

    /// <summary>Lists the children of the box as rows that carry their byte ranges, so the pane can highlight them.</summary>
    internal static void RecordChildren(BoxFieldRequest request)
    {
        var recorder = request.Recorder;
        var tree = request.Snapshot.Tree;
        var shown = 0;
        foreach (var child in tree.Children(request.Node.Index))
        {
            if (shown++ >= MaxChildren)
            {
                recorder.Note($"{Fmt.Dec(tree.ChildCount(request.Node.Index) - MaxChildren)} further child box(es) are not listed.");
                break;
            }
            var box = tree[child];
            recorder.Field("children.box", box.Type, $"offset {Fmt.Dec(box.Offset)}, {Fmt.Dec(box.AvailableSize)} bytes", null, box.Offset,
                (int)Math.Min(box.AvailableSize, int.MaxValue));
        }
    }
}
