namespace Mp4Enterprise.TestSupport;

internal enum Mp4Interleave
{
    /// <summary>Chunk 0 of every track, then chunk 1 of every track, and so on.</summary>
    RoundRobin,

    /// <summary>All chunks of track 0, then all chunks of track 1, and so on.</summary>
    Sequential,
}

internal enum Mp4ChunkOffsetMode
{
    /// <summary>stco unless an offset does not fit 32 bits.</summary>
    Auto,
    Stco,

    /// <summary>co64 even when everything fits 32 bits.</summary>
    Co64,
}

internal enum Mp4StszMode
{
    /// <summary>One constant sample_size when every sample has the same size, otherwise a table.</summary>
    Auto,

    /// <summary>Always a per-sample table.</summary>
    Table,

    /// <summary>stz2 with 4-bit, 8-bit or 16-bit entries (sizes must fit).</summary>
    Stz2Bits4,
    Stz2Bits8,
    Stz2Bits16,
}

internal enum Mp4TableMode
{
    /// <summary>Written when the samples need it (stss: not every sample is sync; ctts: some composition offset is non-zero).</summary>
    Auto,
    Omit,

    /// <summary>Written even when it would be redundant.</summary>
    Force,
}

internal enum Mp4PayloadKind
{
    /// <summary>Deterministic pseudo-random bytes.</summary>
    Random,

    /// <summary>Length-prefixed H.264 NAL units: real framing, NAL header byte 0x65 (IDR) or 0x41, non-zero payload bytes so no start-code or emulation issue.</summary>
    AvcNal,

    /// <summary>3GPP timed text samples: 16-bit length, then text.</summary>
    Text,
}

internal readonly record struct Mp4SttsEntry(uint Count, uint Delta);

/// <summary>Composition offset run. <see cref="Offset"/> is stored as its low 32 bits (unsigned in version 0, signed in version 1).</summary>
internal readonly record struct Mp4CttsEntry(uint Count, long Offset);

internal readonly record struct Mp4StscEntry(uint FirstChunk, uint SamplesPerChunk, uint DescriptionIndex);

/// <summary>Edit list entry; SegmentDuration is in movie timescale units, MediaTime in media timescale units (-1 = empty edit).</summary>
internal readonly record struct Mp4EditEntry(long SegmentDuration, long MediaTime, int MediaRateInteger = 1, int MediaRateFraction = 0);

internal readonly record struct Mp4CslgValues(long CompositionToDtsShift, long LeastDecodeToDisplayDelta, long GreatestDecodeToDisplayDelta, long CompositionStartTime, long CompositionEndTime);

internal sealed record Mp4DrefEntry(string Type = "url ", int Flags = 1, string Location = "");

internal sealed class Mp4SampleSpec
{
    public int Size { get; set; }
    public uint Duration { get; set; }

    /// <summary>Composition time offset (cts - dts) in media timescale units.</summary>
    public int CompositionOffset { get; set; }

    public bool IsSync { get; set; } = true;

    /// <summary>1-based index into the track's sample entries.</summary>
    public int EntryIndex { get; set; } = 1;

    /// <summary>Explicit sample bytes; when set the size is taken from it.</summary>
    public byte[]? Data { get; set; }

    /// <summary>Payload kind AvcNal only: explicit NAL unit sizes (header byte included, length prefix not); the sample size becomes their sum plus the prefixes.</summary>
    public int[]? NalSizes { get; set; }

    /// <summary>Explicit sdtp byte for this sample (otherwise derived from <see cref="IsSync"/>).</summary>
    public byte? Sdtp { get; set; }
}

internal sealed class Mp4MovieSpec
{
    public uint Timescale { get; set; } = 1000;

    /// <summary>Movie duration in movie timescale units; null = longest track (edit list total when present).</summary>
    public long? Duration { get; set; }

    public int? Version { get; set; }
    public long CreationTime { get; set; }
    public long ModificationTime { get; set; }
    public uint Rate { get; set; } = 0x00010000;
    public int Volume { get; set; } = 0x0100;
    public int[] Matrix { get; set; } = Identity();
    public uint? NextTrackId { get; set; }

    internal static int[] Identity() => [0x00010000, 0, 0, 0, 0x00010000, 0, 0, 0, 0x40000000];
}

internal sealed class Mp4TrackSpec
{
    public string Handler { get; set; } = "vide";
    public string? HandlerName { get; set; }
    public uint? TrackId { get; set; }

    /// <summary>Media timescale (mdhd).</summary>
    public uint Timescale { get; set; } = 1000;

    public List<Mp4SampleEntrySpec> Entries { get; } = [];
    public List<Mp4SampleSpec> Samples { get; } = [];
    public Mp4PayloadKind Payload { get; set; } = Mp4PayloadKind.Random;

    /// <summary>AvcNal payload only: split each sample into this many NAL units.</summary>
    public int NalsPerSample { get; set; } = 1;

    public int SamplesPerChunk { get; set; } = 4;

    /// <summary>Explicit samples per chunk; the last value repeats. A chunk also ends whenever the sample entry changes.</summary>
    public int[]? ChunkSizes { get; set; }

    public Mp4ChunkOffsetMode OffsetBox { get; set; }
    public Mp4StszMode StszMode { get; set; }
    public Mp4TableMode StssMode { get; set; }
    public Mp4TableMode CttsMode { get; set; }
    public bool WriteCslg { get; set; }
    public bool WriteSdtp { get; set; }

    public int? TkhdVersion { get; set; }
    public int? MdhdVersion { get; set; }
    public int TkhdFlags { get; set; } = 3;
    public int Layer { get; set; }
    public int AlternateGroup { get; set; }

    /// <summary>tkhd volume (8.8); null = 0x0100 for audio, 0 otherwise.</summary>
    public int? Volume { get; set; }

    public int[] Matrix { get; set; } = Mp4MovieSpec.Identity();

    /// <summary>tkhd width/height in 16.16 fixed point; null = first sample entry's pixel size.</summary>
    public uint? WidthFixed { get; set; }

    public uint? HeightFixed { get; set; }

    /// <summary>tkhd duration in movie timescale units; null = derived.</summary>
    public long? TrackDuration { get; set; }

    /// <summary>mdhd duration in media timescale units; null = sum of sample durations.</summary>
    public long? MediaDuration { get; set; }

    public int Language { get; set; } = 0x55C4;

    /// <summary>Edit list entries; null = no edts box at all.</summary>
    public List<Mp4EditEntry>? Edits { get; set; }

    public int? ElstVersion { get; set; }
    public List<Mp4DrefEntry> Dref { get; } = [new Mp4DrefEntry()];
    public int? CttsVersion { get; set; }
    public int? CslgVersion { get; set; }
    public Mp4CslgValues? CslgOverride { get; set; }

    // Typed table overrides: replace the table derived from the samples.
    public List<Mp4SttsEntry>? Stts { get; set; }
    public List<Mp4CttsEntry>? Ctts { get; set; }
    public List<Mp4StscEntry>? Stsc { get; set; }
    public List<uint>? StssEntries { get; set; }
    public List<byte>? SdtpEntries { get; set; }
    public List<ulong>? ChunkOffsets { get; set; }
    public uint? StszSampleSize { get; set; }
    public List<uint>? StszEntries { get; set; }
    public uint? StszSampleCount { get; set; }

    /// <summary>
    /// Raw payload overrides keyed by box type ("stts") or by path relative to the trak ("mdia/minf/stbl/stts"); the value is the box
    /// payload after the 8-byte header (version/flags included). A null value omits the box.
    /// </summary>
    public Dictionary<string, byte[]?> Raw { get; } = [];

    public Mp4TrackSpec AddSamples(int count, int size, uint duration, bool sync = true, int entryIndex = 1)
    {
        for (var i = 0; i < count; i++)
        {
            Samples.Add(new Mp4SampleSpec { Size = size, Duration = duration, IsSync = sync, EntryIndex = entryIndex });
        }

        return this;
    }

    /// <summary>A video track with a GOP structure. <paramref name="reorderBFrames"/> &gt; 0 gives decode-order samples with composition offsets (all non-negative).</summary>
    public static Mp4TrackSpec Video(int frames, Mp4SampleEntrySpec? entry = null, int gop = 12, uint timescale = 12800, uint frameDuration = 512,
        int syncSize = 2000, int sampleSize = 700, int reorderBFrames = 0)
    {
        var track = new Mp4TrackSpec { Handler = "vide", Timescale = timescale, Payload = Mp4PayloadKind.AvcNal };
        track.Entries.Add(entry ?? new Mp4AvcEntry());
        var display = new int[frames];
        var index = 1;
        var anchor = 0;
        while (index < frames)
        {
            var b = Math.Min(reorderBFrames, frames - index - 1);
            display[index++] = anchor + b + 1;
            for (var j = 1; j <= b; j++) display[index++] = anchor + j;
            anchor += b + 1;
        }

        var isB = new bool[frames];
        var highest = 0;
        for (var i = 1; i < frames; i++)
        {
            isB[i] = display[i] < highest;
            highest = Math.Max(highest, display[i]);
        }

        for (var i = 0; i < frames; i++)
        {
            var sync = i == 0 || (!isB[i] && display[i] % gop == 0);
            track.Samples.Add(new Mp4SampleSpec
            {
                Size = sync ? syncSize : sampleSize,
                Duration = frameDuration,
                IsSync = sync,
                CompositionOffset = (int)((display[i] + reorderBFrames - i) * frameDuration),
            });
        }

        return track;
    }

    /// <summary>An AAC audio track: all samples sync, constant duration.</summary>
    public static Mp4TrackSpec Audio(int frames, Mp4SampleEntrySpec? entry = null, uint timescale = 44100, uint frameDuration = 1024, int sampleSize = 180)
    {
        var track = new Mp4TrackSpec { Handler = "soun", Timescale = timescale, SamplesPerChunk = 8 };
        track.Entries.Add(entry ?? new Mp4AacEntry());
        return track.AddSamples(frames, sampleSize, frameDuration);
    }
}

internal sealed class Mp4FragmentSpec
{
    /// <summary>Samples of each track per moof/mdat pair; the last fragment takes the remainder.</summary>
    public int SamplesPerFragment { get; set; } = 4;

    /// <summary>Write a styp box before every moof (CMAF / DASH media segment flavour).</summary>
    public bool Cmaf { get; set; }

    public string StypBrand { get; set; } = "msdh";
    public List<string> StypCompatibleBrands { get; } = ["msdh", "msix"];
    public bool TfdtVersion1 { get; set; }

    /// <summary>Writes an mehd box with this fragment_duration (movie timescale) at the start of mvex; null = no mehd.</summary>
    public long? MehdDuration { get; set; }
}

internal sealed class Mp4Spec
{
    /// <summary>Major brand; null = "isom", or "qt  " when <see cref="QuickTime"/> is set.</summary>
    public string? Brand { get; set; }

    public uint? MinorVersion { get; set; }

    /// <summary>Compatible brands; null = a sensible list for the brand.</summary>
    public List<string>? CompatibleBrands { get; set; }

    /// <summary>QuickTime flavour: qt brand, Pascal-string handler names, mhlr/dhlr handler boxes, and the 'wide' atom before mdat when <see cref="Wide"/> is set.</summary>
    public bool QuickTime { get; set; }

    public bool Wide { get; set; }
    public bool MoovFirst { get; set; }
    public int Mdats { get; set; } = 1;

    /// <summary>Explicit chunk counts per mdat (length = <see cref="Mdats"/>); null = even split.</summary>
    public int[]? MdatChunkCounts { get; set; }

    public bool LargeMdatHeader { get; set; }
    public Mp4Interleave Interleave { get; set; }

    /// <summary>Explicit global chunk order as (track, chunk) pairs; must contain every chunk exactly once.</summary>
    public List<(int Track, int Chunk)>? ChunkOrder { get; set; }

    /// <summary>Total size of a free/skip box after ftyp (0 = none, otherwise at least 8).</summary>
    public int FreePadding { get; set; }

    public int FreeBetweenMdats { get; set; }
    public int FreeAtEnd { get; set; }
    public string FreeType { get; set; } = "free";

    public Mp4MovieSpec Movie { get; } = new();
    public List<Mp4TrackSpec> Tracks { get; } = [];

    /// <summary>Items of the movie-level udta; null = no udta.</summary>
    public List<Mp4Atom>? Udta { get; set; }

    /// <summary>Append the QuickTime 32-bit zero terminator at the end of udta.</summary>
    public bool UdtaTerminator { get; set; }

    /// <summary>Non-null = fragmented output (ftyp + moov with mvex + moof/mdat pairs).</summary>
    public Mp4FragmentSpec? Fragments { get; set; }

    /// <summary>Seed of the deterministic payload generator.</summary>
    public ulong Seed { get; set; } = 1;

    /// <summary>Raw payload overrides for movie-level boxes ("mvhd").</summary>
    public Dictionary<string, byte[]?> Raw { get; } = [];

    /// <summary>One AVC video track (24 frames, GOP 12) and one AAC track (40 frames), moov last: the smallest realistic file.</summary>
    public static Mp4Spec Basic()
    {
        var spec = new Mp4Spec();
        spec.Tracks.Add(Mp4TrackSpec.Video(24));
        spec.Tracks.Add(Mp4TrackSpec.Audio(40));
        return spec;
    }
}

internal sealed record BuiltMp4(byte[] Bytes, Mp4Layout Layout);
