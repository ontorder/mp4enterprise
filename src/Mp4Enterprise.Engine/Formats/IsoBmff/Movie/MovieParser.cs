using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Common;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.IO;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

internal sealed record MovieParseResult(MovieModel Movie, IReadOnlyList<CoverageEntry> Coverage);

/// <summary>
/// Turns the box skeleton into the movie model: brand, movie header, and for every trak its header, handler,
/// edit list, sample descriptions and the location of each sample table. Only header bytes are read; the sample
/// tables themselves are located, not loaded. This stage reports syntax problems of the boxes it reads
/// (too short, unknown version, impossible counts) and leaves the meaning of the values to the validators.
/// </summary>
internal static class MovieParser
{
    public const string Stage = "movie";
    public const int MaxTracks = 4096;

    private const int MaxFtypPayload = 16 * 1024;
    private const int MaxHeaderPayload = 4096;
    private const int MaxElstPayload = 8 + 20 * 8192;

    public static MovieParseResult Parse(IMediaSource source, BoxTree tree, AnalysisBudget budget, FindingSink findings) =>
        new Reader(new PageReader(source, 4096, budget), tree, budget, findings).Run();

    private sealed class Reader(PageReader pages, BoxTree tree, AnalysisBudget budget, FindingSink findings)
    {
        public MovieParseResult Run()
        {
            int ftyp = -1, moov = -1, moovCount = 0, moofCount = 0, mdatCount = 0;
            foreach (var index in tree.TopLevel())
            {
                var code = tree[index].TypeCode;
                if (code == Fcc.Ftyp) { if (ftyp < 0) ftyp = index; }
                else if (code == Fcc.Moov) { moovCount++; if (moov < 0) moov = index; }
                else if (code == Fcc.Moof) moofCount++;
                else if (code == Fcc.Mdat) mdatCount++;
            }

            FtypInfo? brand = null;
            if (ftyp >= 0)
            {
                var node = tree[ftyp];
                brand = FtypBox.Parse(ReadPayload(node, MaxFtypPayload), ftyp, Context(node));
            }

            MovieHeader? header = null;
            var hasMvex = false;
            var tracks = new List<TrackModel>();
            var coverage = new List<CoverageEntry>();
            if (moov < 0)
            {
                coverage.Add(new CoverageEntry(Stage, 0, "movie", CoverageState.Skipped, "no-moov")
                {
                    Detail = "The file has no movie box (moov), so its tracks and sample tables are unknown."
                });
            }
            else
            {
                var mvhd = tree.FindChild(moov, "mvhd");
                if (mvhd >= 0)
                {
                    var node = tree[mvhd];
                    header = MvhdBox.Parse(ReadPayload(node, MaxHeaderPayload), mvhd, Context(node));
                }
                hasMvex = tree.FindChild(moov, "mvex") >= 0;

                var ordinal = 0;
                foreach (var trak in tree.FindChildren(moov, "trak"))
                {
                    ordinal++;
                    if (ordinal > MaxTracks)
                    {
                        coverage.Add(new CoverageEntry(Stage, 0, "movie", CoverageState.Partial, "track-cap")
                        {
                            Detail = $"Only the first {Fmt.Dec(MaxTracks)} tracks were read."
                        });
                        break;
                    }
                    if (budget.ShouldStop())
                    {
                        coverage.Add(new CoverageEntry(Stage, 0, "movie", CoverageState.Partial, budget.ExhaustedReason ?? "time-budget")
                        {
                            Detail = $"The analysis budget ran out before track {ordinal} was read."
                        });
                        break;
                    }
                    tracks.Add(ReadTrack(ordinal, trak, header?.TimeScale ?? 0));
                }
            }
            if (coverage.Count == 0) coverage.Add(CoverageEntry.Complete(Stage, 0, "movie"));

            var movie = new MovieModel(brand, header, tracks, moov, moovCount, hasMvex, moofCount, mdatCount);
            return new MovieParseResult(movie, coverage);
        }

        private TrackModel ReadTrack(int ordinal, int trak, uint movieTimeScale)
        {
            TrackHeader? tkhd = null;
            var tkhdIndex = tree.FindChild(trak, "tkhd");
            if (tkhdIndex >= 0)
            {
                var node = tree[tkhdIndex];
                tkhd = TkhdBox.Parse(ReadPayload(node, MaxHeaderPayload), tkhdIndex, Context(node), movieTimeScale);
            }

            MediaHeader? mdhd = null;
            HandlerInfo? hdlr = null;
            int minf = -1, stbl = -1;
            var mdia = tree.FindChild(trak, "mdia");
            if (mdia >= 0)
            {
                var mdhdIndex = tree.FindChild(mdia, "mdhd");
                if (mdhdIndex >= 0)
                {
                    var node = tree[mdhdIndex];
                    mdhd = MdhdBox.Parse(ReadPayload(node, MaxHeaderPayload), mdhdIndex, Context(node));
                }
                // Only the hdlr that is a direct child of mdia describes the track; minf and meta carry their own.
                var hdlrIndex = tree.FindChild(mdia, "hdlr");
                if (hdlrIndex >= 0)
                {
                    var node = tree[hdlrIndex];
                    hdlr = HdlrBox.Parse(ReadPayload(node, MaxHeaderPayload), hdlrIndex, Context(node));
                }
                minf = tree.FindChild(mdia, "minf");
                if (minf >= 0) stbl = tree.FindChild(minf, "stbl");
            }

            EditList? edits = null;
            var edts = tree.FindChild(trak, "edts");
            var elst = edts >= 0 ? tree.FindChild(edts, "elst") : -1;
            if (elst >= 0)
            {
                var node = tree[elst];
                edits = ElstBox.Parse(ReadPayload(node, MaxElstPayload), elst, Context(node), movieTimeScale, mdhd?.TimeScale ?? 0);
            }

            TableRef? stts = null, ctts = null, stsz = null, stz2 = null, stsc = null, stco = null, co64 = null, stss = null, cslg = null;
            var stsd = -1;
            IReadOnlyList<SampleEntryInfo> entries = [];
            var stsdDeclared = 0;
            if (stbl >= 0)
            {
                var seen = new HashSet<uint>();
                foreach (var child in tree.Children(stbl))
                {
                    var node = tree[child];
                    var code = node.TypeCode;
                    if (code != Fcc.Stsd && !TableBoxes.IsTable(code)) continue;
                    if (!seen.Add(code))
                    {
                        if (!node.IsCut)
                            findings.Report(TableRules.Duplicate, node.Key,
                                $"{node.Type} occurs more than once in the sample table; the first one is used.", node.Offset);
                        continue;
                    }
                    if (code == Fcc.Stsd)
                    {
                        stsd = child;
                        continue;
                    }
                    var table = TableBoxes.Locate(pages, node, findings);
                    if (code == Fcc.Stts) stts = table;
                    else if (code == Fcc.Ctts) ctts = table;
                    else if (code == Fcc.Stsz) stsz = table;
                    else if (code == Fcc.Stz2) stz2 = table;
                    else if (code == Fcc.Stsc) stsc = table;
                    else if (code == Fcc.Stco) stco = table;
                    else if (code == Fcc.Co64) co64 = table;
                    else if (code == Fcc.Stss) stss = table;
                    else cslg = table;
                }
                if (stsd >= 0)
                {
                    var result = SampleEntryParser.Parse(pages, tree, stsd, hdlr?.HandlerCode ?? 0, findings);
                    entries = result.Entries;
                    stsdDeclared = result.DeclaredCount;
                }
            }

            var tables = new SampleTableRefs(stts, ctts, stsz, stz2, stsc, stco, co64, stss, cslg);
            return new TrackModel(ordinal, trak, tkhd, mdhd, hdlr, edits, entries, stsdDeclared, stsd, tables, mdia, minf, stbl);
        }

        private BoxContext Context(BoxNode node) => new(node.PayloadOffset, node.Key, node.IsCut ? null : findings, null);

        private byte[] ReadPayload(BoxNode node, int max)
        {
            var buffer = new byte[(int)Math.Min(node.PayloadSize, max)];
            if (buffer.Length > 0) pages.ReadExact(node.PayloadOffset, buffer);
            return buffer;
        }
    }
}
