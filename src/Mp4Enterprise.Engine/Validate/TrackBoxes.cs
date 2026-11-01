using System.Buffers.Binary;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Validate;

/// <summary>Facts about a track's sample tables that live in boxes the movie model does not keep.</summary>
internal static class TrackBoxes
{
    private const int MaxReferences = 64;

    /// <summary>
    /// For every sample description (1-based; index 0 is unused) whether its data lies outside this file, because it
    /// refers to a data reference that is not marked self-contained. Without a dref every description is internal.
    /// </summary>
    public static bool[] ExternalDescriptions(BoxTree tree, PageReader reader, TrackModel track)
    {
        var external = new bool[track.Entries.Count + 1];
        if (track.MinfBoxIndex < 0) return external;
        var dinf = tree.FindChild(track.MinfBoxIndex, "dinf");
        var dref = dinf < 0 ? -1 : tree.FindChild(dinf, "dref");
        if (dref < 0) return external;

        var references = new List<bool>();
        Span<byte> versionAndFlags = stackalloc byte[4];
        foreach (var child in tree.Children(dref))
        {
            if (references.Count >= MaxReferences) break;
            var node = tree[child];
            var selfContained = node.PayloadSize >= 4
                && reader.Read(node.PayloadOffset, versionAndFlags) == 4
                && (BinaryPrimitives.ReadUInt32BigEndian(versionAndFlags) & 1) != 0;
            references.Add(!selfContained);
        }
        foreach (var entry in track.Entries)
        {
            var slot = entry.DataReferenceIndex;
            if (entry.DescriptionIndex >= 1 && entry.DescriptionIndex < external.Length && slot >= 1 && slot <= references.Count)
                external[entry.DescriptionIndex] = references[slot - 1];
        }
        return external;
    }

    /// <summary>True when the track says some of its samples are legitimate random access points although stss does not list them ('rap ' or 'roll' sample groups).</summary>
    public static bool HasRandomAccessGroups(BoxTree tree, PageReader reader, TrackModel track)
    {
        if (track.StblBoxIndex < 0) return false;
        Span<byte> header = stackalloc byte[8];
        foreach (var child in tree.Children(track.StblBoxIndex))
        {
            var node = tree[child];
            if (node.Type is not ("sbgp" or "sgpd") || node.PayloadSize < 8) continue;
            if (reader.Read(node.PayloadOffset, header) < 8) continue;
            var grouping = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
            if (grouping == Fcc.Of("rap ") || grouping == Fcc.Of("roll")) return true;
        }
        return false;
    }
}
