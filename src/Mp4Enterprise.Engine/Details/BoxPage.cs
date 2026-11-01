using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;

namespace Mp4Enterprise.Engine.Details;

/// <summary>The page of one box of the file: its header as written, where it lies, what its fields say, and the findings that point at it.</summary>
internal static class BoxPage
{
    private const int MaxChildTypes = 12;

    public static DetailsPage Build(DetailsContext context, long position)
    {
        var snapshot = context.Snapshot;
        var tree = snapshot.Tree;
        if (position < 0 || position >= tree.Count)
            return DetailsBuilder.Unknown(EntityKey.Box(position), "This box is not in the analysed file.");

        var box = (int)position;
        var node = tree[box];
        var recorder = context.NewRecorder(node.Type);
        RecordHeader(context, node, recorder);
        RecordPlacement(context, node, recorder);

        if (context.CanRead) BoxFields.Describe(new BoxFieldRequest(context, node, recorder));
        else
        {
            recorder.Section("Fields");
            recorder.Note(context.ReadProblem);
        }

        var related = DetailsFindings.Collect(snapshot, f => f.Subject.Kind == EntityKind.Box && f.Subject.A == box);
        var document = recorder.Complete();
        DetailsFindings.Mark(document, related.Findings);

        var title = node.UserType is null ? node.Type : node.Type + " " + node.UserType;
        var path = PathOf(snapshot.Tree, box);
        return new DetailsPage(node.Key, title, (path.Length == 0 ? "top level" : path) + " - offset " + Fmt.Dec(node.Offset) + ", " + Fmt.Dec(node.AvailableSize) + " bytes", document)
        {
            Status = context.ReadStatus,
            StatusText = context.ReadProblem,
            Help = context.Help.ForBox(node.Type),
            Findings = related.Items,
            FindingsOmitted = related.Omitted,
            Bytes = new ByteRange(node.Offset, node.AvailableSize)
        };
    }

    /// <summary>The types of the boxes that contain this one, outermost first, joined by '/' ("moov/trak/mdia"); empty at the top level.</summary>
    internal static string PathOf(BoxTree tree, int box)
    {
        List<string> parts = [];
        for (var parent = tree.ParentOf(box); parent >= 0; parent = tree.ParentOf(parent)) parts.Add(tree[parent].Type);
        parts.Reverse();
        return string.Join('/', parts);
    }

    private static void RecordHeader(DetailsContext context, BoxNode node, FieldRecorder recorder)
    {
        recorder.Section("Box header");
        if (!context.CanRead)
        {
            recorder.Note(context.ReadProblem);
            return;
        }

        var bytes = SourceBytes.Read(context.Source, node.Offset, Math.Min(node.HeaderSize, node.AvailableSize));
        var r = new FieldReader(bytes, node.Offset, recorder);
        r.Enter("header", "Box header");
        var size = r.PeekU32();
        r.U32("size", "Size", size switch
        {
            0 => "0: the box extends to the end of the file",
            1 => "1: the real size is in the 64-bit field that follows the type",
            _ => "the size of the box in bytes, this header included"
        });
        r.FourCc("type", "Type");
        if (size == 1) r.U64("largesize", "Large size", "the size of the box in bytes, this header included");
        if (node.TypeCode == Fcc.Uuid) r.Bytes(16, "usertype", "Extended type", "identifies the vendor-specific format of this box");
        r.Leave();
        if (r.Failed) recorder.Note("The file ends inside this box header, so it cannot be shown whole.");
    }

    private static void RecordPlacement(DetailsContext context, BoxNode node, FieldRecorder recorder)
    {
        var tree = context.Snapshot.Tree;
        recorder.Section("Placement");
        recorder.Field("position.offset", "Offset", Fmt.Dec(node.Offset), Fmt.Hex((ulong)node.Offset));
        recorder.Field("position.declared_size", "Declared size", node.ExtendsToEnd ? "to the end of the file" : Fmt.Dec(node.DeclaredSize),
            node.ExtendsToEnd ? "the header says this is the last box and holds everything that follows" : "bytes the header says the box occupies");
        var missing = node.DeclaredSize > (ulong)node.AvailableSize && !node.ExtendsToEnd ? node.DeclaredSize - (ulong)node.AvailableSize : 0;
        recorder.Field("position.available_size", "Size in the file", Fmt.Dec(node.AvailableSize),
            missing > 0 ? $"{Fmt.Dec(missing)} byte(s) fewer than declared: the file or the box around it ends first" : null);
        recorder.Field("position.payload", "Payload", $"{Fmt.Dec(node.PayloadOffset)}, {Fmt.Dec(node.PayloadSize)} bytes", "the bytes after the header");
        recorder.Field("position.end", "End", Fmt.Dec(node.End), "the offset of the first byte after this box");

        var path = PathOf(tree, node.Index);
        recorder.Field("position.parent", "Inside", path.Length == 0 ? "top level" : path);

        var count = tree.ChildCount(node.Index);
        if (count > 0)
        {
            var types = tree.Children(node.Index).Select(c => tree[c].Type).Distinct().Take(MaxChildTypes + 1).ToList();
            var text = string.Join(", ", types.Take(MaxChildTypes)) + (types.Count > MaxChildTypes ? ", ..." : "");
            recorder.Field("position.children", "Child boxes", Fmt.Dec(count), text);
        }

        if (node.IsCut)
            recorder.Field("position.state", "State", node.Disposition switch
            {
                BoxDisposition.TruncatedExtent => "cut: the file ends before the box does",
                BoxDisposition.InvalidExtent => "the declared size is impossible (smaller than the header, or larger than the box around it)",
                BoxDisposition.TruncatedHeader => "the file, or the box around it, ends before the header is complete",
                _ => "damaged"
            });
    }
}

/// <summary>The page of a stretch of the file that no box accounts for, or of an offset inside a box: the box it falls in and the bytes found there.</summary>
internal static class GapPage
{
    private const int PreviewBytes = 64;

    public static DetailsPage Build(DetailsContext context, long offset)
    {
        var snapshot = context.Snapshot;
        var key = EntityKey.Gap(offset);
        var length = snapshot.Identity.Length;
        if (offset < 0 || offset >= length) return DetailsBuilder.Unknown(key, "This offset is not inside the analysed file.");

        var tree = snapshot.Tree;
        var next = tree.NextStartAfter(offset);
        var extent = (next < 0 ? length : Math.Min(next, length)) - offset;
        var (box, contains) = tree.BoxAt(offset);

        var recorder = context.NewRecorder("Offset " + Fmt.Dec(offset));
        recorder.Section("Location");
        recorder.Field("gap.offset", "Offset", Fmt.Dec(offset), Fmt.Hex((ulong)offset));
        if (box < 0)
            recorder.Field("gap.box", "Box", "none", "no box starts before this offset");
        else if (contains)
            recorder.Field("gap.box", "Inside box", tree[box].Type, $"byte {Fmt.Dec(offset - tree[box].Offset)} of the {Fmt.Dec(tree[box].AvailableSize)} the box holds; box {Fmt.Dec(box)} of the outline");
        else
            recorder.Field("gap.box", "After box", tree[box].Type, $"that box ends at {Fmt.Dec(tree[box].End)}; no box covers this offset");
        recorder.Field("gap.extent", "Bytes up to the next box", Fmt.Dec(extent),
            next < 0 ? "to the end of the file" : "the next box starts at " + Fmt.Dec(next));

        recorder.Section("Bytes");
        if (context.CanRead) HexPreview.Record(context, recorder, offset, extent, PreviewBytes);
        else recorder.Note(context.ReadProblem);

        var related = DetailsFindings.Collect(snapshot, f =>
            f.Subject is { Kind: EntityKind.Gap } gap && gap.A == offset || f.Offset is { } at && at >= offset && at < offset + extent && f.Subject.Kind != EntityKind.Sample);
        var document = recorder.Complete();
        DetailsFindings.Mark(document, related.Findings);
        return new DetailsPage(key, "Offset " + Fmt.Dec(offset), (contains ? "inside " : "outside every box, ") + (box < 0 ? "before the first box" : tree[box].Type), document)
        {
            Status = context.ReadStatus,
            StatusText = context.ReadProblem,
            Findings = related.Items,
            FindingsOmitted = related.Omitted,
            Bytes = new ByteRange(offset, extent)
        };
    }
}
