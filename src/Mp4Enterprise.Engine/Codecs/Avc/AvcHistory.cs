using Mp4Enterprise.Engine.Common;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>An x264 settings text as an SEI message carried it. <see cref="Cut"/>: the message holds more characters than the parser keeps.</summary>
internal readonly record struct AvcEncoderText(string Text, bool Cut);

/// <summary>What makes a colour run: the colour declaration, the bit depths and the chroma format of an SPS. <see cref="Sps"/> is the one that was seen first and is not part of the key.</summary>
internal readonly record struct AvcColourKey(VuiColour Vui, int BitDepthLuma, int BitDepthChroma, int ChromaFormatIdc, AvcSps Sps)
{
    public static AvcColourKey Of(AvcSps sps) => new(ColourOf(sps), sps.BitDepthLuma, sps.BitDepthChroma, (int)sps.ChromaFormatIdc, sps);

    public static bool Same(AvcColourKey a, AvcColourKey b) =>
        a.BitDepthLuma == b.BitDepthLuma && a.BitDepthChroma == b.BitDepthChroma && a.ChromaFormatIdc == b.ChromaFormatIdc && a.Vui == b.Vui;

    /// <summary>
    /// What the SPS declares about colour, with null for everything it does not declare. The initial values the VUI holds for fields that
    /// are absent (2 and 5) never leave it, and a VUI that ends before its colour fields declares nothing that could be read.
    /// </summary>
    public static VuiColour ColourOf(AvcSps sps)
    {
        if (sps.Vui is not { } vui) return new VuiColour(false, false, null, null, false, null, null, null);
        if (!vui.Has(AvcVuiPart.SignalType)) return new VuiColour(true, false, null, null, false, null, null, null) { Cut = true };
        if (!vui.VideoSignalTypePresent) return new VuiColour(true, false, null, null, false, null, null, null);
        if (!vui.ColourDescriptionPresent) return new VuiColour(true, true, vui.VideoFormat, vui.FullRange, false, null, null, null);
        return new VuiColour(true, true, vui.VideoFormat, vui.FullRange, true, vui.ColourPrimaries, vui.TransferCharacteristics, vui.MatrixCoefficients);
    }
}

/// <summary>A run as the history hands it out: the sample entry, where it applies and the value.</summary>
internal readonly record struct AvcHistoryRun<T>(int Entry, SampleSpan Span, T Value);

/// <summary>A user_data_unregistered UUID that is not x264's, the first sample that carries it and how many scanned samples do.</summary>
internal sealed class AvcUserDataId(string uuid, int firstSample)
{
    public string Uuid { get; } = uuid;
    public int FirstSample { get; set; } = firstSample;
    public int Samples { get; set; } = 1;
}

/// <summary>
/// One list of runs: where each value applies, over the samples that were scanned and took part.
/// <para>
/// A scan visits windows of the track in an order of its own (start, end, then the middle), so the samples do not arrive in decode
/// order. The list therefore keeps pieces: a piece covers samples that were scanned in one go and never reaches across samples that
/// may still be scanned. A run is what pieces that are neighbours in decode order and hold the same value in the same stretch of one
/// sample entry add up to; <see cref="Runs"/> merges them. The number of runs is known at every moment, so the limit is a limit on
/// runs however many windows the scan has.
/// </para>
/// <para>
/// A stretch is a maximal sequence of samples the sample table gives to one sample entry, named by its first sample. A change of
/// sample entry always ends a run, also when the samples of the other entry leave nothing in the list (they are not H.264, or were
/// not scanned): two pieces of the same entry only join when no such change lies between them.
/// </para>
/// <para>
/// The values of a sample are staged while the sample is walked and only kept by <see cref="Commit"/>, after the caller has reserved
/// <see cref="StagedCost"/>. No more values are staged than the list can still take.
/// </para>
/// </summary>
internal sealed class AvcRunList<T>(string name, Func<T, T, bool> same, Func<T, long>? valueCost = null)
{
    private sealed class Piece(int entry, int stretch, T value, int sample, int segment)
    {
        public int Entry { get; } = entry;
        /// <summary>First sample of the stretch of the sample entry the piece lies in.</summary>
        public int Stretch { get; } = stretch;
        public T Value { get; } = value;
        public int First { get; } = sample;
        public int Last { get; set; } = sample;
        public int Scanned { get; set; } = 1;
        public int Segment { get; } = segment;
    }

    /// <summary>Sorted by first sample; pieces of one sample keep the order of the bitstream.</summary>
    private readonly List<Piece> pieces = [];
    private readonly List<T> staged = [];
    private Piece? current;
    private int runs;
    private bool stagedExtends;
    private bool stagedOverflow;
    private int stagedRuns;
    private long stagedCost;
    private Piece? stagedAfter;
    private bool stagedPlaced;

    /// <summary>How coverage calls the list.</summary>
    public string Name => name;
    public int RunCount => runs;
    /// <summary>A run that would have been one too many was not recorded, and nothing was recorded after it.</summary>
    public bool Truncated { get; private set; }
    /// <summary>The sample (zero-based) at which the list stopped; -1 while it has not.</summary>
    public int StopSample { get; private set; } = -1;
    /// <summary>State bytes to reserve before <see cref="Commit"/> keeps what the sample staged.</summary>
    public long StagedCost => stagedCost;

    private bool Equal(int stretchA, T a, int stretchB, T b) => stretchA == stretchB && same(a, b);

    /// <summary>Stages a value of the sample being walked. Values arrive in bitstream order; a value equal to the one before it in the same sample changes nothing.</summary>
    /// <param name="stretch">First sample of the stretch of the sample entry that holds <paramref name="sample"/>.</param>
    public void Offer(int stretch, int sample, int segment, T value)
    {
        if (Truncated || stagedOverflow) return;
        if (staged.Count > 0)
        {
            if (same(staged[^1], value)) return;
        }
        else if (stagedExtends)
        {
            if (same(current!.Value, value)) return;
        }
        else if (current is not null && current.Segment == segment && current.Stretch == stretch && same(current.Value, value))
        {
            stagedExtends = true;
            return;
        }

        // A value that differs from the one before it starts a piece. Its neighbours in decode order say how many runs that adds.
        if (!stagedPlaced)
        {
            stagedPlaced = true;
            var at = UpperBound(sample);
            stagedAfter = at < pieces.Count ? pieces[at] : null;
        }
        var after = stagedAfter;
        int delta;
        T kept = value;
        var own = true;
        if (staged.Count > 0)
        {
            // The staged value before this one differs from it, so a run starts here whatever follows.
            var before = staged[^1];
            var joinsAfter = after is not null && Equal(stretch, value, after.Stretch, after.Value);
            var beforeJoinedAfter = after is not null && Equal(stretch, before, after.Stretch, after.Value);
            delta = 1 + (after is null || joinsAfter ? 0 : 1) - (after is null || beforeJoinedAfter ? 0 : 1);
            if (joinsAfter)
            {
                kept = after!.Value;
                own = false;
            }
        }
        else
        {
            var before = stagedExtends ? current : Before(sample);
            var joinsBefore = before is not null && Equal(stretch, value, before.Stretch, before.Value);
            var joinsAfter = after is not null && Equal(stretch, value, after.Stretch, after.Value);
            if (before is null && after is null) delta = 1;
            else if (before is null) delta = joinsAfter ? 0 : 1;
            else if (after is null) delta = joinsBefore ? 0 : 1;
            else delta = (joinsBefore ? 0 : 1) + (joinsAfter ? 0 : 1) - (Equal(before.Stretch, before.Value, after.Stretch, after.Value) ? 0 : 1);
            if (joinsBefore)
            {
                kept = before!.Value;
                own = false;
            }
            else if (joinsAfter)
            {
                kept = after!.Value;
                own = false;
            }
        }

        if (runs + stagedRuns + delta > AvcHistory.MaxRuns)
        {
            stagedOverflow = true;
            return;
        }
        // A piece that continues a run shares the value of that run, so only a value of its own costs more than the piece.
        staged.Add(kept);
        stagedRuns += delta;
        stagedCost += AvcHistory.PieceStateBytes + (long)delta * AvcHistory.RunStateBytes + (own && valueCost is not null ? valueCost(value) : 0);
    }

    /// <summary>Keeps what the sample staged. The caller has reserved <see cref="StagedCost"/> and recorded the sample.</summary>
    /// <param name="entry">One-based description index of the sample entry of <paramref name="stretch"/>.</param>
    public void Commit(int entry, int stretch, int sample, int segment)
    {
        if (stagedExtends)
        {
            current!.Last = sample;
            current.Scanned++;
        }
        if (staged.Count > 0)
        {
            var at = UpperBound(sample);
            foreach (var value in staged)
            {
                current = new Piece(entry, stretch, value, sample, segment);
                pieces.Insert(at++, current);
            }
            runs += stagedRuns;
        }
        if (stagedOverflow)
        {
            Truncated = true;
            StopSample = sample;
        }
        Discard();
    }

    /// <summary>Forgets what the sample staged: nothing of a sample that is not recorded is kept.</summary>
    public void Discard()
    {
        staged.Clear();
        stagedExtends = false;
        stagedOverflow = false;
        stagedRuns = 0;
        stagedCost = 0;
        stagedAfter = null;
        stagedPlaced = false;
    }

    /// <summary>The runs in decode order: neighbouring pieces with the same value in the same stretch of a sample entry are one run.</summary>
    public List<AvcHistoryRun<T>> Runs()
    {
        var list = new List<AvcHistoryRun<T>>(runs);
        Piece? head = null;
        var last = 0;
        var scanned = 0;
        foreach (var piece in pieces)
        {
            if (head is not null && Equal(head.Stretch, head.Value, piece.Stretch, piece.Value))
            {
                last = Math.Max(last, piece.Last);
                scanned += piece.Scanned;
                continue;
            }
            if (head is not null) list.Add(new AvcHistoryRun<T>(head.Entry, new SampleSpan(head.First, last, scanned), head.Value));
            head = piece;
            last = piece.Last;
            scanned = piece.Scanned;
        }
        if (head is not null) list.Add(new AvcHistoryRun<T>(head.Entry, new SampleSpan(head.First, last, scanned), head.Value));
        return list;
    }

    /// <summary>Index of the first piece that starts after <paramref name="sample"/>.</summary>
    private int UpperBound(int sample)
    {
        var low = 0;
        var high = pieces.Count;
        while (low < high)
        {
            var mid = (low + high) >> 1;
            if (pieces[mid].First <= sample) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    private Piece? Before(int sample)
    {
        var at = UpperBound(sample);
        return at > 0 ? pieces[at - 1] : null;
    }
}

/// <summary>
/// Where the values the scan found apply: one list of runs each for the colour declaration of the SPS, the parameter-set generation,
/// the mastering display, content light level and alternative transfer SEI messages and the x264 settings text, plus the set of
/// foreign user-data UUIDs. Everything in it comes from samples that were examined and recorded; a sample the scan could not
/// record leaves nothing here.
/// <para>
/// Every list has a limit, and everything that is kept for the lifetime of the result is reserved against the state budget before
/// it is kept (<see cref="Reserve"/>). The reservations are never released: the history lives as long as the analysis result.
/// </para>
/// </summary>
internal sealed class AvcHistory(AnalysisBudget budget) : IAvcSeiValues
{
    /// <summary>Runs one list holds. One more is not recorded: the list stops and coverage says so.</summary>
    public const int MaxRuns = 64;
    /// <summary>Distinct foreign user-data UUIDs that are kept.</summary>
    public const int MaxUuids = 8;
    /// <summary>State reserved for a run that starts: the run and the facts built from it.</summary>
    public const int RunStateBytes = 1024;
    /// <summary>State reserved for each stretch of samples a run is put together from (one per scan window at least).</summary>
    public const int PieceStateBytes = 64;
    /// <summary>State reserved per character of an encoder text, in addition to its run: the run holds the text and so do its facts.</summary>
    public const int TextStateBytesPerCharacter = 4;
    /// <summary>State reserved for a UUID added to the set.</summary>
    public const int UuidStateBytes = 1024;
    /// <summary>
    /// What is held for one sample while it is parsed, and no longer: at most 64 staged texts of at most 4,096 characters of two bytes.
    /// Reserved once before the scan and released with the NAL buffer.
    /// </summary>
    public const int SeiTransientBytes = AvcSeiParser.MaxMessages * AvcSeiParser.MaxText * 2;
    /// <summary>Distinct SPS with a cut VUI that are told apart; beyond that only "more than" is known.</summary>
    public const int MaxCutVuiSps = AvcCatalog.MaxItems;

    private readonly List<AvcUserDataId> userData = [];
    private readonly List<string> stagedUuids = [];
    private readonly List<AvcSps> cutVui = [];
    private int stagedSeen;
    private bool stagedUuidOverflow;
    private int entry;
    private int stretch;
    private int sample = -1;
    private int segment;
    private bool walking;
    private long reservedForSample;
    private AvcSps? keySps;
    private AvcColourKey key;
    private AvcSps? lastCutChecked;

    public AvcRunList<AvcColourKey> Colour { get; } = new("colour", AvcColourKey.Same);
    public AvcRunList<int> Epochs { get; } = new("parameter sets", static (a, b) => a == b);
    public AvcRunList<MasteringDisplay> Mastering { get; } = new("mastering display", SameMastering);
    public AvcRunList<ContentLightLevel> ContentLight { get; } = new("content light level", static (a, b) => a == b);
    public AvcRunList<int> PreferredTransfer { get; } = new("alternative transfer", static (a, b) => a == b);
    public AvcRunList<AvcEncoderText> EncoderTexts { get; } = new("encoder text",
        static (a, b) => a.Cut == b.Cut && string.Equals(a.Text, b.Text, StringComparison.Ordinal),
        static text => (long)TextStateBytesPerCharacter * text.Text.Length);

    public IReadOnlyList<AvcUserDataId> UserData => userData;
    public bool UserDataTruncated { get; private set; }
    public int UserDataStopSample { get; private set; } = -1;

    /// <summary>Scanned samples with a slice whose PPS, or the SPS that PPS names, is not known. They are in no colour run.</summary>
    public int UnresolvedSamples { get; private set; }
    /// <summary>Scanned samples with SEI data that was not read completely, whatever the cause.</summary>
    public int SeiUnparsedSamples { get; private set; }
    public int SeiCutSamples { get; private set; }
    public int SeiMalformedSamples { get; private set; }
    public int SeiOverLimitSamples { get; private set; }
    /// <summary>
    /// Distinct SPS whose VUI ends before its last field: those a scanned sample uses and those the track rules looked at
    /// (<see cref="NoteCutVui"/>). At most <see cref="MaxCutVuiSps"/> are told apart.
    /// </summary>
    public int CutVuiSps => cutVui.Count;
    public bool CutVuiSpsOverflow { get; private set; }

    /// <summary>Any of the four lists the colour stage reads stopped at its limit.</summary>
    public bool ColourRunsTruncated => Colour.Truncated || Mastering.Truncated || ContentLight.Truncated || PreferredTransfer.Truncated;

    /// <summary>Mastering display values hold arrays, so they are compared element by element.</summary>
    public static bool SameMastering(MasteringDisplay a, MasteringDisplay b) =>
        a.WhiteX == b.WhiteX && a.WhiteY == b.WhiteY && a.MaxLuminance == b.MaxLuminance && a.MinLuminance == b.MinLuminance
        && a.PrimariesX.AsSpan().SequenceEqual(b.PrimariesX) && a.PrimariesY.AsSpan().SequenceEqual(b.PrimariesY);

    /// <summary>
    /// Samples of one sample entry that are scanned in one go begin. A piece is not continued across what lies between two such
    /// segments; whether two pieces are one run is decided by the stretch they lie in.
    /// </summary>
    /// <param name="stretchStart">First sample of the stretch of the sample entry these samples belong to (it may lie before the segment).</param>
    public void BeginSegment(int stretchStart)
    {
        segment++;
        stretch = stretchStart;
    }

    /// <summary>The walk of a sample begins; the SEI values that arrive from now on are staged for it.</summary>
    /// <param name="descriptionIndex">One-based sample description index of the sample.</param>
    public void BeginSample(int descriptionIndex, int sampleIndex)
    {
        DiscardStaged();
        entry = descriptionIndex;
        sample = sampleIndex;
        walking = true;
    }

    // SEI values, as the parser finds them

    void IAvcSeiValues.Mastering(MasteringDisplay value)
    {
        if (walking) Mastering.Offer(stretch, sample, segment, value);
    }

    void IAvcSeiValues.ContentLight(ContentLightLevel value)
    {
        if (walking) ContentLight.Offer(stretch, sample, segment, value);
    }

    void IAvcSeiValues.PreferredTransfer(int value)
    {
        if (walking) PreferredTransfer.Offer(stretch, sample, segment, value);
    }

    void IAvcSeiValues.EncoderText(string text, bool cut)
    {
        if (walking) EncoderTexts.Offer(stretch, sample, segment, new AvcEncoderText(text, cut));
    }

    void IAvcSeiValues.ForeignUserData(string uuid)
    {
        if (!walking || UserDataTruncated) return;
        for (var i = 0; i < userData.Count; i++)
        {
            if (!string.Equals(userData[i].Uuid, uuid, StringComparison.Ordinal)) continue;
            stagedSeen |= 1 << i;
            return;
        }
        if (stagedUuidOverflow || stagedUuids.Contains(uuid)) return;
        if (userData.Count + stagedUuids.Count >= MaxUuids)
        {
            stagedUuidOverflow = true;
            return;
        }
        stagedUuids.Add(uuid);
    }

    /// <summary>
    /// Stages what the finished walk says about colour and the parameter-set generation, and reserves the state for everything the sample
    /// would start. Call it before the sample is recorded.
    /// </summary>
    /// <returns>False when the state budget refuses: nothing of the sample is kept and the scan has to stop.</returns>
    public bool Reserve(int epoch, AvcSampleResult result)
    {
        walking = false;
        if (!result.Unresolved && result.Sps is { } sps)
        {
            if (!ReferenceEquals(sps, keySps))
            {
                keySps = sps;
                key = AvcColourKey.Of(sps);
            }
            Colour.Offer(stretch, sample, segment, key);
        }
        Epochs.Offer(stretch, sample, segment, epoch);

        var cost = Colour.StagedCost + Epochs.StagedCost + Mastering.StagedCost + ContentLight.StagedCost + PreferredTransfer.StagedCost
            + EncoderTexts.StagedCost + (long)stagedUuids.Count * UuidStateBytes;
        if (cost > 0 && !budget.TryReserveState(cost))
        {
            DiscardStaged();
            return false;
        }
        reservedForSample = cost;
        return true;
    }

    /// <summary>The sample could not be recorded after all: gives back what <see cref="Reserve"/> took and keeps nothing.</summary>
    public void Abandon()
    {
        if (reservedForSample > 0) budget.ReleaseState(reservedForSample);
        DiscardStaged();
    }

    /// <summary>The sample is recorded: its values join the lists.</summary>
    public void Commit(AvcSampleResult result, bool seiCut, bool seiMalformed, bool seiOverLimit)
    {
        Colour.Commit(entry, stretch, sample, segment);
        Epochs.Commit(entry, stretch, sample, segment);
        Mastering.Commit(entry, stretch, sample, segment);
        ContentLight.Commit(entry, stretch, sample, segment);
        PreferredTransfer.Commit(entry, stretch, sample, segment);
        EncoderTexts.Commit(entry, stretch, sample, segment);

        for (var i = 0; i < userData.Count; i++)
        {
            if ((stagedSeen & (1 << i)) == 0) continue;
            userData[i].Samples++;
            if (sample < userData[i].FirstSample) userData[i].FirstSample = sample;
        }
        foreach (var uuid in stagedUuids) userData.Add(new AvcUserDataId(uuid, sample));
        if (stagedUuidOverflow)
        {
            UserDataTruncated = true;
            UserDataStopSample = sample;
        }

        if (result.Unresolved) UnresolvedSamples++;
        if (seiCut) SeiCutSamples++;
        if (seiMalformed) SeiMalformedSamples++;
        if (seiOverLimit) SeiOverLimitSamples++;
        if (seiCut || seiMalformed || seiOverLimit) SeiUnparsedSamples++;
        if (result.Sps is { VuiTruncated: true } sps) NoteCutVui(sps);

        reservedForSample = 0;
        stagedUuids.Clear();
        stagedSeen = 0;
        stagedUuidOverflow = false;
    }

    /// <summary>
    /// Notes an SPS whose VUI ends early and whose fields after the cut some consumer had to leave unread: a sample that uses it, or a
    /// check of the track that walks every SPS the track holds. Coverage counts each such SPS once.
    /// </summary>
    public void NoteCutVui(AvcSps sps)
    {
        if (!sps.VuiTruncated || ReferenceEquals(sps, lastCutChecked)) return;
        lastCutChecked = sps;
        var raw = sps.Raw ?? [];
        foreach (var known in cutVui)
            if (ReferenceEquals(known, sps) || (known.Raw ?? []).AsSpan().SequenceEqual(raw)) return;
        if (cutVui.Count < MaxCutVuiSps) cutVui.Add(sps);
        else CutVuiSpsOverflow = true;
    }

    private void DiscardStaged()
    {
        Colour.Discard();
        Epochs.Discard();
        Mastering.Discard();
        ContentLight.Discard();
        PreferredTransfer.Discard();
        EncoderTexts.Discard();
        stagedUuids.Clear();
        stagedSeen = 0;
        stagedUuidOverflow = false;
        reservedForSample = 0;
        walking = false;
    }

    /// <summary>The names of the lists that stopped at their limit, as coverage words them, and the earliest sample at which one stopped; null when none did.</summary>
    public (string Names, int StopSample)? Stopped()
    {
        var names = new List<string>(7);
        var stop = int.MaxValue;

        void Note(bool truncated, string name, int at)
        {
            if (!truncated) return;
            names.Add(name);
            if (at >= 0 && at < stop) stop = at;
        }

        Note(Colour.Truncated, Colour.Name, Colour.StopSample);
        Note(Epochs.Truncated, Epochs.Name, Epochs.StopSample);
        Note(Mastering.Truncated, Mastering.Name, Mastering.StopSample);
        Note(ContentLight.Truncated, ContentLight.Name, ContentLight.StopSample);
        Note(PreferredTransfer.Truncated, PreferredTransfer.Name, PreferredTransfer.StopSample);
        Note(EncoderTexts.Truncated, EncoderTexts.Name, EncoderTexts.StopSample);
        Note(UserDataTruncated, $"user data identifiers ({MaxUuids} identifiers)", UserDataStopSample);
        return names.Count == 0 ? null : (string.Join(", ", names), stop == int.MaxValue ? 0 : stop);
    }

    /// <summary>The colour and HDR declarations with the samples they apply to, for the colour stage.</summary>
    /// <param name="scanComplete">The coverage of the sample scan is Complete.</param>
    /// <param name="hypothesisedEntries">Description indexes of the sample entries parsed with an undeclared NAL length size.</param>
    public BitstreamColorEvidence ToEvidence(bool scanComplete, IReadOnlyList<int> hypothesisedEntries)
    {
        var colour = new List<ColourRun>();
        foreach (var run in Colour.Runs())
            colour.Add(new ColourRun(run.Entry, run.Span, run.Value.Vui, run.Value.BitDepthLuma, run.Value.BitDepthChroma, run.Value.ChromaFormatIdc));
        return new BitstreamColorEvidence
        {
            Colour = colour,
            Mastering = Convert(Mastering),
            ContentLight = Convert(ContentLight),
            PreferredTransfer = Convert(PreferredTransfer),
            ScanComplete = scanComplete,
            UnresolvedSamples = UnresolvedSamples,
            SeiUnparsedSamples = SeiUnparsedSamples,
            RunsTruncated = ColourRunsTruncated,
            HypothesisedEntries = hypothesisedEntries
        };
    }

    private static List<SeiRun<T>> Convert<T>(AvcRunList<T> list)
    {
        var runs = new List<SeiRun<T>>();
        foreach (var run in list.Runs()) runs.Add(new SeiRun<T>(run.Entry, run.Span, run.Value));
        return runs;
    }
}
