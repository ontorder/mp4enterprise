using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Details;

/// <summary>
/// Lists the header and a window of the entries of one sample-table box (stts, ctts, stsz, stz2, stsc, stco, co64, stss).
/// The entries are read straight from the file for the requested window only, so a table of millions of entries costs the
/// same as a short one; the section carries the table's total so a client can offer paging.
/// </summary>
internal static class TableRows
{
    public static bool Handles(uint type) =>
        type == Fcc.Stts || type == Fcc.Ctts || type == Fcc.Stsz || type == Fcc.Stz2 || type == Fcc.Stsc ||
        type == Fcc.Stco || type == Fcc.Co64 || type == Fcc.Stss;

    public static void Describe(DetailsContext context, BoxNode node, TableRef table, TrackModel? track, FieldRecorder recorder)
    {
        var type = node.Type;
        RecordHeader(context, node, table, recorder);
        recorder.Section("Entries");

        if (table.Type == Fcc.Stsz && table.Aux != 0)
        {
            recorder.Note($"Every sample has the size {Fmt.Dec(table.Aux)} bytes (sample_size); the box stores no list of sizes.");
            return;
        }

        var total = table.AvailableCount;
        if (table.CountExceedsPayload)
            recorder.Note($"The box declares {Fmt.Dec(table.DeclaredCount)} entries but its bytes hold {Fmt.Dec(total)}; only those can be listed.");
        if (total == 0)
        {
            recorder.Note("The table has no entries.");
            return;
        }

        var first = Math.Clamp(context.Request.FirstRow, 0, total);
        var wanted = (int)Math.Min(context.Rows, total - first);
        recorder.Table(total, first);
        if (wanted <= 0)
        {
            recorder.Note($"The table has {Fmt.Dec(total)} entries; the window starts after the last one.");
            return;
        }

        var nibbles = table.Type == Fcc.Stz2 && table.Aux == 4;
        var entryBytes = nibbles ? 1 : table.EntryBytes;
        var startByte = nibbles ? first / 2 : first * entryBytes;
        var byteCount = nibbles ? (first + wanted + 1) / 2 - startByte : (long)wanted * entryBytes;
        var offset = table.EntriesOffset + startByte;
        var bytes = SourceBytes.Read(context.Source, offset, byteCount);
        if (bytes.Length < byteCount)
        {
            // The file ends inside the window: list the whole entries that are there and say what is missing.
            wanted = nibbles ? Math.Min(wanted, (int)(bytes.Length * 2 - first % 2)) : bytes.Length / entryBytes;
            recorder.Note("The file ends inside this table, so the rest of the entries cannot be read.");
        }

        var reader = new FieldReader(bytes, offset, recorder);
        var scale = track?.TimeScale ?? 0;
        reader.Enter(type, Title(table.Type));
        for (var i = 0; i < wanted; i++)
        {
            var number = first + i + 1;
            if (table.Type == Fcc.Stts)
            {
                reader.Enter("entry", $"Entry {Fmt.Dec(number)}");
                reader.U32("sample_count", "Sample count");
                var delta = reader.PeekU32();
                reader.U32("sample_delta", "Sample delta", DeltaMeaning(delta, scale));
                reader.Leave();
            }
            else if (table.Type == Fcc.Ctts)
            {
                reader.Enter("entry", $"Entry {Fmt.Dec(number)}");
                reader.U32("sample_count", "Sample count");
                var raw = reader.PeekU32();
                if (table.Version == 0) reader.U32("sample_offset", "Sample offset", OffsetMeaning(raw, false, scale));
                else reader.S32("sample_offset", "Sample offset", OffsetMeaning(raw, true, scale));
                reader.Leave();
            }
            else if (table.Type == Fcc.Stsc)
            {
                reader.Enter("entry", $"Entry {Fmt.Dec(number)}");
                reader.U32("first_chunk", "First chunk");
                reader.U32("samples_per_chunk", "Samples per chunk");
                var description = reader.PeekU32();
                reader.U32("sample_description_index", "Sample description index", DescriptionMeaning(description, track));
                reader.Leave();
            }
            else if (table.Type == Fcc.Stco)
            {
                var chunkOffset = reader.PeekU32();
                reader.U32("entry", $"Chunk {Fmt.Dec(number)}", OffsetInFile(context, chunkOffset));
            }
            else if (table.Type == Fcc.Co64)
            {
                var chunkOffset = reader.PeekU64();
                reader.U64("entry", $"Chunk {Fmt.Dec(number)}", OffsetInFile(context, chunkOffset));
            }
            else if (table.Type == Fcc.Stss)
            {
                reader.U32("entry", $"Sync sample {Fmt.Dec(number)}");
            }
            else if (table.Type == Fcc.Stsz)
            {
                var size = reader.PeekU32();
                reader.U32("entry", $"Sample {Fmt.Dec(number)}", size == 0 ? "empty: a sample of size 0 carries no data" : null);
            }
            else if (nibbles)
            {
                var index = first + i;
                var packed = bytes[index / 2 - first / 2];
                var high = index % 2 == 0;
                var value = high ? packed >> 4 : packed & 0xF;
                recorder.Bits("entry", $"Sample {Fmt.Dec(number)}", (ulong)value, offset + (index / 2 - first / 2), high ? 0 : 4, 4,
                    value == 0 ? "empty: a sample of size 0 carries no data" : null);
            }
            else if (table.Aux == 8) reader.U8("entry", $"Sample {Fmt.Dec(number)}");
            else reader.U16("entry", $"Sample {Fmt.Dec(number)}");
        }
        reader.Leave();
    }

    private static void RecordHeader(DetailsContext context, BoxNode node, TableRef table, FieldRecorder recorder)
    {
        recorder.Section("Fields");
        var head = SourceBytes.Read(context.Source, table.PayloadOffset, table.HeaderBytes);
        var r = new FieldReader(head, table.PayloadOffset, recorder);
        r.Enter(node.Type, Title(table.Type));
        var version = r.U8("version", "Version", VersionMeaning(table));
        r.U24("flags", "Flags", "no flags are defined");
        if (table.Type == Fcc.Stsz)
        {
            r.U32("sample_size", "Sample size", table.Aux == 0 ? "0: the sizes are listed per sample" : "every sample has this size");
            r.U32("sample_count", "Sample count");
        }
        else if (table.Type == Fcc.Stz2)
        {
            r.Skip(3, "reserved", "Reserved", "must be 0");
            r.U8("field_size", "Field size", table.Aux is 4 or 8 or 16 ? "bits per sample size" : "not a defined size (only 4, 8 and 16 are)");
            r.U32("sample_count", "Sample count");
        }
        else
        {
            r.U32("entry_count", "Entry count");
        }
        r.Leave();
        _ = version;
    }

    private static string? VersionMeaning(TableRef table) => table.Type == Fcc.Ctts
        ? table.Version == 0 ? "version 0: offsets are unsigned" : table.Version == 1 ? "version 1: offsets are signed (a sample may be shown before it is decoded)" : "not defined for ctts"
        : table.Version == 0 ? null : "not defined for this box";

    private static string Title(uint type) => type switch
    {
        _ when type == Fcc.Stts => "Decoding time to sample",
        _ when type == Fcc.Ctts => "Composition time to sample",
        _ when type == Fcc.Stsz => "Sample sizes",
        _ when type == Fcc.Stz2 => "Compact sample sizes",
        _ when type == Fcc.Stsc => "Sample to chunk",
        _ when type == Fcc.Stco => "Chunk offsets (32-bit)",
        _ when type == Fcc.Co64 => "Chunk offsets (64-bit)",
        _ when type == Fcc.Stss => "Sync samples",
        _ => Fmt.FourCc(type)
    };

    private static string? DeltaMeaning(uint delta, uint scale)
    {
        if (delta == 0) return "zero: these samples share one decode time";
        return scale == 0 ? null : Fmt.Num(delta * 1000.0 / scale, "0.###") + " ms per sample";
    }

    private static string? OffsetMeaning(uint raw, bool signed, uint scale)
    {
        long value = signed ? unchecked((int)raw) : raw;
        if (!signed && raw > int.MaxValue)
            return $"{Fmt.Dec(raw)} as unsigned (a delay of about {Fmt.Num(raw / (double)Math.Max(scale, 1u), "0")} s); as signed it would be {Fmt.Dec(unchecked((int)raw))}";
        if (value == 0) return "shown when decoded";
        var ms = scale == 0 ? "" : Fmt.Num(Math.Abs((double)value) * 1000.0 / scale, "0.###") + " ms ";
        return value > 0 ? ms + "later than decoded" : ms + "earlier than decoded";
    }

    private static string? DescriptionMeaning(uint index, TrackModel? track)
    {
        if (track is null) return null;
        if (index >= 1 && index <= track.Entries.Count) return "sample entry " + track.Entries[(int)index - 1].Type;
        return $"no such sample entry (the track has {Fmt.Dec(track.Entries.Count)})";
    }

    private static string? OffsetInFile(DetailsContext context, ulong offset)
    {
        var text = Fmt.Hex(offset);
        if (offset > (ulong)long.MaxValue) return text + ": beyond any file";
        if (offset >= (ulong)context.Source.Length) return text + ": past the end of the file";
        return context.Mdat.Contains((long)offset, 1) ? text : text + ": outside every mdat box";
    }
}
