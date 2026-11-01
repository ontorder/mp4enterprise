using Mp4Enterprise.Engine.Formats.IsoBmff;

namespace Mp4Enterprise.Engine.Formats.IsoBmff.Movie;

/// <summary>ftyp: the declared brand of the file. Brands are hints, not guarantees; no brand is ever required to open a file.</summary>
internal sealed record FtypInfo(int BoxIndex, string MajorBrand, uint MinorVersion, IReadOnlyList<string> CompatibleBrands, int StrayBytes)
{
    public bool IsQuickTime => MajorBrand == "qt  ";
    public bool Declares(string brand) => MajorBrand == brand || CompatibleBrands.Contains(brand);
}

/// <summary>mvhd. Times are seconds since 1904-01-01; <see cref="Duration"/> is in <see cref="TimeScale"/> ticks.</summary>
internal sealed record MovieHeader(int BoxIndex, byte Version, ulong CreationTime, ulong ModificationTime, uint TimeScale,
    ulong Duration, uint Rate, ushort Volume, uint NextTrackId);

/// <summary>tkhd. <see cref="Duration"/> is in the movie timescale; width/height are 16.16 fixed point.</summary>
internal sealed record TrackHeader(int BoxIndex, byte Version, uint Flags, ulong CreationTime, ulong ModificationTime,
    uint TrackId, ulong Duration, short Layer, short AlternateGroup, ushort Volume, IReadOnlyList<int> Matrix,
    uint Width, uint Height)
{
    public bool Enabled => (Flags & 1) != 0;
    public double DisplayWidth => Width / 65536.0;
    public double DisplayHeight => Height / 65536.0;
}

/// <summary>mdhd. <see cref="Duration"/> is in the media timescale. <see cref="DurationUnknown"/> marks the "all ones" value live writers leave behind.</summary>
internal sealed record MediaHeader(int BoxIndex, byte Version, ulong CreationTime, ulong ModificationTime, uint TimeScale,
    ulong Duration, ushort Language)
{
    public bool DurationUnknown => Version == 0 ? Duration == uint.MaxValue : Duration == ulong.MaxValue;

    /// <summary>ISO 639-2/T code packed as three 5-bit letters; null when the packing is not letters.</summary>
    public string? LanguageCode
    {
        get
        {
            var letters = new char[3];
            for (var i = 0; i < 3; i++)
            {
                var value = (Language >> (10 - 5 * i)) & 0x1F;
                if (value == 0) return null;
                letters[i] = (char)(value + 0x60);
            }
            return new string(letters);
        }
    }
}

/// <summary>hdlr under mdia: what kind of media the track holds. <see cref="HandlerType"/> is the FourCC as text (vide, soun, subt, text, tmcd, meta ...).</summary>
internal sealed record HandlerInfo(int BoxIndex, string HandlerType, uint HandlerCode, string ComponentType, string Name);

/// <summary>One elst entry. <see cref="MediaTime"/> -1 marks an empty edit (a pause before the media starts).</summary>
internal readonly record struct EditEntry(ulong SegmentDuration, long MediaTime, short RateInteger, short RateFraction)
{
    public bool IsEmpty => MediaTime == -1;
    public double Rate => RateInteger + RateFraction / 65536.0;
}

internal sealed record EditList(int BoxIndex, byte Version, long DeclaredCount, IReadOnlyList<EditEntry> Entries)
{
    /// <summary>True when the entry list was cut short by a count that exceeds the payload or by the in-memory cap.</summary>
    public bool Incomplete => Entries.Count < DeclaredCount;
}

/// <summary>
/// Where one sample-table box lives and what its header says. The table payload itself is never held in memory:
/// the index builder streams it from <see cref="EntriesOffset"/>. <see cref="AvailableCount"/> is the entry count
/// the payload can really hold, which is smaller than <see cref="DeclaredCount"/> in a cut or corrupt box.
/// <see cref="Aux"/> is stsz sample_size or stz2 field_size.
/// </summary>
internal sealed record TableRef(int BoxIndex, uint Type, long PayloadOffset, long PayloadLength, byte Version, uint Flags,
    long DeclaredCount, long AvailableCount, int HeaderBytes, int EntryBytes, uint Aux, bool BoxCut)
{
    public long EntriesOffset => PayloadOffset + HeaderBytes;
    public bool CountExceedsPayload => DeclaredCount > AvailableCount;
}

/// <summary>The sample-table boxes of one track as located by the movie parser (null = absent).</summary>
internal sealed record SampleTableRefs(TableRef? Stts, TableRef? Ctts, TableRef? Stsz, TableRef? Stz2, TableRef? Stsc,
    TableRef? Stco, TableRef? Co64, TableRef? Stss, TableRef? Cslg)
{
    public static SampleTableRefs None { get; } = new(null, null, null, null, null, null, null, null, null);
    public TableRef? Sizes => Stsz ?? Stz2;
    public TableRef? ChunkOffsets => Stco ?? Co64;
    public bool IsEmpty => Stts is null && Stsz is null && Stz2 is null && Stsc is null && Stco is null && Co64 is null;
}

/// <summary>One trak as the rest of the engine sees it. <see cref="Ordinal"/> is the 1-based position among the movie's tracks (track_ID is unreliable in damaged files).</summary>
internal sealed record TrackModel(int Ordinal, int TrakBoxIndex, TrackHeader? Header, MediaHeader? Media, HandlerInfo? Handler,
    EditList? Edits, IReadOnlyList<SampleEntryInfo> Entries, int StsdDeclaredCount, int StsdBoxIndex, SampleTableRefs Tables,
    int MdiaBoxIndex, int MinfBoxIndex, int StblBoxIndex)
{
    public uint TrackId => Header?.TrackId ?? 0;
    public string HandlerType => Handler?.HandlerType ?? "";
    public uint TimeScale => Media?.TimeScale ?? 0;
    public bool IsVideo => HandlerType == "vide";
    public bool IsAudio => HandlerType == "soun";
    public string Label => HandlerType switch
    {
        "vide" => "Video",
        "soun" => "Audio",
        "subt" or "text" or "sbtl" or "clcp" => "Subtitles",
        "tmcd" => "Timecode",
        "meta" or "mebx" => "Metadata",
        "hint" => "Hint",
        "" => "Track",
        _ => HandlerType
    };

    /// <summary>How messages name the track: "video track 2", or "track 2" when the handler tells nothing better.</summary>
    public string Name => HandlerType.Length == 0 ? $"track {Fields.Fmt.Dec(Ordinal)}" : $"{Label.ToLowerInvariant()} track {Fields.Fmt.Dec(Ordinal)}";
}

/// <summary>The movie as the box tree describes it. Everything here was read from headers only; no sample data was touched.</summary>
internal sealed record MovieModel(FtypInfo? Ftyp, MovieHeader? Header, IReadOnlyList<TrackModel> Tracks, int MoovBoxIndex,
    int MoovCount, bool HasMvex, int MoofCount, int MdatCount)
{
    public bool IsFragmented => HasMvex || MoofCount > 0;
    public bool IsQuickTime => Ftyp?.IsQuickTime ?? false;
    public uint TimeScale => Header?.TimeScale ?? 0;
}
