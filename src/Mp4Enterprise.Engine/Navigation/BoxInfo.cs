using Mp4Enterprise.Engine.Features.OpenMedia;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;
using Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

namespace Mp4Enterprise.Engine.Navigation;

/// <summary>
/// One line of content for each box the movie parser understood (<c>ftyp: brand isom</c>, <c>stts: 12 entries</c>), found
/// by box index. Boxes it did not parse are not in the map; the caller falls back to the generic description of the type.
/// The text restates what the parsed headers say and nothing else, so it can never disagree with the details pane.
/// </summary>
internal static class BoxInfo
{
    public static Dictionary<int, string> Build(MediaSnapshot snapshot)
    {
        var movie = snapshot.Movie;
        Dictionary<int, string> map = [];
        void Add(int box, string text)
        {
            if (box >= 0 && box < snapshot.Tree.Count) map.TryAdd(box, text);
        }

        if (movie.Ftyp is { } ftyp)
        {
            var brands = ftyp.CompatibleBrands.Count == 0 ? "" : ", compatible " + string.Join(' ', ftyp.CompatibleBrands.Select(static b => b.Trim()));
            Add(ftyp.BoxIndex, "brand " + ftyp.MajorBrand.Trim() + brands);
        }
        if (movie.Header is { } header)
            Add(header.BoxIndex, $"timescale {Fmt.Dec(header.TimeScale)}, {Duration(header.Duration, header.TimeScale, header.Version == 0 ? uint.MaxValue : ulong.MaxValue)}");
        if (movie.MoovBoxIndex >= 0 && movie.Tracks.Count > 0)
            Add(movie.MoovBoxIndex, CellText.Plural(movie.Tracks.Count, "track"));

        foreach (var track in movie.Tracks)
        {
            Add(track.TrakBoxIndex, track.Name);
            if (track.Header is { } tkhd)
            {
                var size = tkhd.Width != 0 || tkhd.Height != 0 ? ", " + Fmt.Num(tkhd.DisplayWidth, "0.##") + "x" + Fmt.Num(tkhd.DisplayHeight, "0.##") : "";
                Add(tkhd.BoxIndex, $"track ID {Fmt.Dec(tkhd.TrackId)}{size}, {(tkhd.Enabled ? "enabled" : "disabled")}");
            }
            if (track.Media is { } mdhd)
            {
                var language = mdhd.LanguageCode is { } code ? ", " + code : "";
                Add(mdhd.BoxIndex, $"timescale {Fmt.Dec(mdhd.TimeScale)}, {Duration(mdhd.Duration, mdhd.TimeScale, mdhd.Version == 0 ? uint.MaxValue : ulong.MaxValue)}{language}");
            }
            if (track.Handler is { } hdlr)
                Add(hdlr.BoxIndex, hdlr.Name.Length == 0 ? hdlr.HandlerType : hdlr.HandlerType + ", " + hdlr.Name);
            if (track.Edits is { } elst)
                Add(elst.BoxIndex, CellText.Plural(elst.DeclaredCount, "edit") + (elst.Incomplete ? $" ({Fmt.Dec(elst.Entries.Count)} readable)" : ""));
            if (track.Entries.Count > 0)
                Add(track.StsdBoxIndex, string.Join(", ", track.Entries.Select(static e => e.Type)));

            var tables = track.Tables;
            AddTable(Add, tables.Stts, "entry");
            AddTable(Add, tables.Ctts, "entry");
            AddTable(Add, tables.Stss, "entry");
            AddTable(Add, tables.Stsc, "entry");
            AddTable(Add, tables.Stco, "chunk");
            AddTable(Add, tables.Co64, "chunk");
            AddTable(Add, tables.Cslg, "entry");
            AddSizes(Add, tables.Stsz);
            AddSizes(Add, tables.Stz2);
        }
        return map;
    }

    private static void AddTable(Action<int, string> add, TableRef? table, string unit)
    {
        if (table is null) return;
        add(table.BoxIndex, table.CountExceedsPayload
            ? $"{CellText.Plural(table.DeclaredCount, unit)} declared, {Fmt.Dec(table.AvailableCount)} present"
            : CellText.Plural(table.DeclaredCount, unit));
    }

    private static void AddSizes(Action<int, string> add, TableRef? table)
    {
        if (table is null) return;
        if (table.Aux != 0 && table.Type == Fcc.Stsz)
        {
            add(table.BoxIndex, $"{CellText.Plural(table.DeclaredCount, "sample")} of {Fmt.Dec(table.Aux)} bytes each");
            return;
        }
        add(table.BoxIndex, table.CountExceedsPayload
            ? $"{CellText.Plural(table.DeclaredCount, "sample")} declared, {Fmt.Dec(table.AvailableCount)} present"
            : CellText.Plural(table.DeclaredCount, "sample"));
    }

    private static string Duration(ulong ticks, uint timeScale, ulong unknown)
    {
        if (ticks == unknown) return "duration not set";
        if (timeScale == 0 || ticks > long.MaxValue) return "duration " + Fmt.Dec(ticks) + " ticks";
        return Fmt.Num((double)ticks / timeScale, "0.###") + " s";
    }
}
