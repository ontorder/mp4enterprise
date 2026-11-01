using System.Buffers.Binary;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

/// <summary>
/// Finds out where a sample-table box starts, how many entries it declares and how many its bytes can really hold.
/// Only the few header bytes are read; the entries are streamed later by the index builder, so a table of millions
/// of entries costs nothing here.
/// </summary>
internal static class TableBoxes
{
    public static bool IsTable(uint type) =>
        type == Fcc.Stts || type == Fcc.Ctts || type == Fcc.Stsz || type == Fcc.Stz2 || type == Fcc.Stsc ||
        type == Fcc.Stco || type == Fcc.Co64 || type == Fcc.Stss || type == Fcc.Cslg;

    /// <summary>Returns null when the box is too short for its own header or (stz2) uses an impossible field size; a finding says why.</summary>
    public static TableRef? Locate(PageReader pages, BoxNode node, FindingSink? findings)
    {
        var type = node.TypeCode;
        var length = node.PayloadSize;
        var sink = node.IsCut ? null : findings;
        var headerBytes = type == Fcc.Stsz || type == Fcc.Stz2 ? 12 : type == Fcc.Cslg ? 4 : 8;
        if (length < headerBytes)
        {
            sink?.Report(BoxRules.PayloadTooShort, node.Key,
                $"The {node.Type} box holds {Fmt.Dec(length)} payload byte(s), fewer than the {headerBytes} its header needs.", node.PayloadOffset);
            return null;
        }

        Span<byte> head = stackalloc byte[12];
        head = head[..headerBytes];
        pages.ReadExact(node.PayloadOffset, head);
        var version = head[0];
        var flags = (uint)(head[1] << 16 | head[2] << 8 | head[3]);

        long declared = 0;
        var entryBytes = 0;
        uint aux = 0;
        if (type == Fcc.Cslg)
        {
            // cslg is a fixed record of five values; it carries no entry count.
        }
        else if (type == Fcc.Stsz)
        {
            aux = BinaryPrimitives.ReadUInt32BigEndian(head[4..]);
            declared = BinaryPrimitives.ReadUInt32BigEndian(head[8..]);
            entryBytes = aux == 0 ? 4 : 0;
        }
        else if (type == Fcc.Stz2)
        {
            aux = head[7];
            declared = BinaryPrimitives.ReadUInt32BigEndian(head[8..]);
            if (aux is not (4 or 8 or 16))
            {
                sink?.Report(TableRules.Stz2FieldSize, node.Key,
                    $"stz2 declares a field size of {aux} bits; only 4, 8 and 16 are defined, so its sizes cannot be read.", node.PayloadOffset + 7);
                return null;
            }
            entryBytes = (int)(aux / 8);
        }
        else
        {
            declared = BinaryPrimitives.ReadUInt32BigEndian(head[4..]);
            entryBytes = type == Fcc.Stsc ? 12 : type == Fcc.Stss || type == Fcc.Stco ? 4 : 8;
        }

        var maxVersion = type == Fcc.Ctts || type == Fcc.Cslg ? 1 : 0;
        if (version > maxVersion)
            sink?.Report(BoxRules.VersionUnsupported, node.Key,
                $"The {node.Type} box uses version {version}, which is not defined for it; its entries were read as version {maxVersion}.", node.PayloadOffset);

        var body = length - headerBytes;
        long available;
        long used;
        if (type == Fcc.Cslg)
        {
            available = 0;
            used = body;
        }
        else if (type == Fcc.Stsz && aux != 0)
        {
            // Constant sample size: the entries are implicit, and any bytes after the header are unused.
            available = declared;
            used = 0;
        }
        else if (type == Fcc.Stz2 && aux == 4)
        {
            available = Math.Min(declared, body * 2);
            used = (available + 1) / 2;
        }
        else
        {
            available = Math.Min(declared, body / entryBytes);
            used = available * entryBytes;
        }

        var backed = !(type == Fcc.Stsz && aux != 0) && type != Fcc.Cslg;
        if (backed && declared > available)
            sink?.Report(TableRules.CountExceedsPayload, node.Key,
                $"{node.Type} declares {Fmt.Dec(declared)} entries but its payload holds {Fmt.Dec(available)}.",
                node.PayloadOffset + 4, evidence: [new("declared-entries", Fmt.Dec(declared)), new("entries-that-fit", Fmt.Dec(available))]);
        else if (type != Fcc.Cslg && body > used)
            sink?.Report(TableRules.TrailingBytes, node.Key,
                $"{node.Type} has {Fmt.Dec(body - used)} byte(s) after its last declared entry.", node.PayloadOffset + headerBytes + used);

        return new TableRef(node.Index, type, node.PayloadOffset, length, version, flags, declared, available, headerBytes, entryBytes, aux, node.IsCut);
    }
}
