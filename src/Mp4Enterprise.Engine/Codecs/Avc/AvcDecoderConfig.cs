using System.Buffers.Binary;
using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>A problem found in the avcC record or in a parameter set, in a form both the box scanner and the track analyzer can report.</summary>
/// <param name="Severity">Null means the rule's default severity.</param>
internal sealed record AvcIssue(RuleInfo Rule, string Message, long? Offset, string? FieldPath, Severity? Severity = null);

/// <summary>A parameter-set NAL unit as stored in avcC: the whole NAL (header byte and escaped payload), where it sits in the file and what it parsed to.</summary>
internal sealed record AvcConfigNal(byte[] Nal, long Offset, AvcSps? Sps = null, AvcPps? Pps = null);

/// <summary>Turns the problems an SPS/PPS parse collected into reportable issues (shared by avcC and in-band parameter sets).</summary>
internal static class AvcParameterSetIssues
{
    public static void Collect(AvcSps sps, string what, string pathPrefix, long offset, List<AvcIssue> into)
    {
        if (sps.Status == AvcParseStatus.Incomplete)
        {
            var size = sps.Raw?.Length ?? 0;
            into.Add(new AvcIssue(AvcRules.SpsParseFailed,
                $"{what} ({size} bytes) ends before its mandatory fields do, or contains a code that cannot be decoded", offset, pathPrefix + "profile_idc"));
            return;
        }
        foreach (var problem in sps.Problems)
        {
            var path = pathPrefix + problem.FieldPath;
            if (problem.Kind == AvcProblemKind.Vui)
                into.Add(new AvcIssue(AvcRules.VuiInvalid, $"{what}: {problem.Message}", offset, path));
            else
                into.Add(new AvcIssue(AvcRules.SpsValueInvalid, $"{what}: {problem.Message}", offset, path, problem.Severity));
        }
    }

    public static void Collect(AvcPps pps, string what, string pathPrefix, long offset, List<AvcIssue> into)
    {
        if (pps.Status == AvcParseStatus.Incomplete)
        {
            var size = pps.Raw?.Length ?? 0;
            into.Add(new AvcIssue(AvcRules.PpsParseFailed,
                $"{what} ({size} bytes) ends before its mandatory fields do, or contains a code that cannot be decoded", offset, pathPrefix + "pic_parameter_set_id"));
            return;
        }
        foreach (var problem in pps.Problems)
            into.Add(new AvcIssue(AvcRules.PpsParseFailed, $"{what}: {problem.Message}", offset, pathPrefix + problem.FieldPath));
    }
}

/// <summary>
/// The AVCDecoderConfigurationRecord inside an avcC box (ISO/IEC 14496-15): profile, level, NAL length size and the parameter sets.
/// Parsing never throws; everything that is wrong with the record is collected in <see cref="Issues"/> and, when a
/// <see cref="BoxContext"/> with a finding sink is given, reported against the box.
/// </summary>
internal sealed class AvcDecoderConfig
{
    private readonly List<AvcConfigNal> spsList = [];
    private readonly List<AvcConfigNal> ppsList = [];
    private readonly List<AvcConfigNal> extensionList = [];
    private readonly List<AvcIssue> issues = [];
    private bool structureBroken;

    public int ConfigurationVersion { get; private set; }
    public int ProfileIndication { get; private set; }
    public int ProfileCompatibility { get; private set; }
    public int LevelIndication { get; private set; }
    /// <summary>The two bits read as lengthSizeMinusOne; meaningful only when <see cref="DeclaresLengthSize"/> is true.</summary>
    public int LengthSizeMinusOne { get; private set; }
    /// <summary>The record states a NAL length size: its configurationVersion is 1 and the byte that holds lengthSizeMinusOne was read.</summary>
    public bool DeclaresLengthSize { get; private set; }
    /// <summary>Bytes of the NAL length prefix the record declares; 0 when it declares none. There is no default.</summary>
    public int LengthSize => DeclaresLengthSize ? LengthSizeMinusOne + 1 : 0;
    public int DeclaredSpsCount { get; private set; }
    public int DeclaredPpsCount { get; private set; }
    public IReadOnlyList<AvcConfigNal> SpsList => spsList;
    public IReadOnlyList<AvcConfigNal> PpsList => ppsList;
    public IReadOnlyList<AvcConfigNal> SpsExtensionList => extensionList;
    /// <summary>The optional chroma_format / bit depth / SPS-extension block of High profiles was present.</summary>
    public bool HasExtension { get; private set; }
    public int ExtensionChromaFormat { get; private set; }
    public int ExtensionBitDepthLuma { get; private set; } = 8;
    public int ExtensionBitDepthChroma { get; private set; } = 8;
    /// <summary>The record ended before its declared content did.</summary>
    public bool Truncated { get; private set; }
    /// <summary>Usable parameter sets of the record, ready to decode slices with.</summary>
    public AvcParameterSets Sets { get; } = new();
    public IReadOnlyList<AvcIssue> Issues => issues;

    /// <summary>True when the record is damaged in a way that makes missing parameter sets a consequence rather than a separate problem.</summary>
    public bool SetsUnreliable => Truncated || structureBroken || ConfigurationVersion != 1;

    public AvcSps? FirstSps
    {
        get
        {
            foreach (var item in spsList)
                if (item.Sps is { IsUsable: true } sps) return sps;
            return null;
        }
    }

    /// <summary>
    /// Parses an avcC payload and reports what is wrong with it against <paramref name="context"/>.Subject when a finding sink is attached.
    /// Rows are recorded into <paramref name="context"/>.Fields at the recorder's current path (the caller enters the <c>avcC</c> group).
    /// </summary>
    /// <param name="sampleEntryType">The sample entry's four-character code (avc1, avc3...): only avc3/avc4 may leave the parameter sets out of the record.</param>
    public static AvcDecoderConfig Parse(ReadOnlySpan<byte> payload, in BoxContext context, string? sampleEntryType = null)
    {
        var config = Parse(payload, context.PayloadOffset, context.Fields, sampleEntryType);
        if (context.Findings is { } findings)
            foreach (var issue in config.issues)
                findings.Report(issue.Rule, context.Subject, issue.Message, issue.Offset, issue.Severity, issue.FieldPath);
        return config;
    }

    public static AvcDecoderConfig Parse(ReadOnlySpan<byte> payload, long payloadOffset, FieldRecorder? recorder = null, string? sampleEntryType = null)
    {
        var config = new AvcDecoderConfig();
        config.ParseRecord(payload, payloadOffset, recorder, sampleEntryType);
        return config;
    }

    private void Add(RuleInfo rule, string message, long? offset, string? path, Severity? severity = null) =>
        issues.Add(new AvcIssue(rule, message, offset, path, severity));

    private void Truncate(string message, long offset, string path)
    {
        if (!Truncated) Add(AvcRules.ConfigInvalid, message, offset, path);
        Truncated = true;
    }

    private static byte At(ReadOnlySpan<byte> data, int index) => (uint)index < (uint)data.Length ? data[index] : (byte)0;

    private void ParseRecord(ReadOnlySpan<byte> payload, long payloadOffset, FieldRecorder? recorder, string? entryType)
    {
        var recording = recorder is not null;
        var reader = new FieldReader(payload, payloadOffset, recorder);

        var version = At(payload, 0);
        ConfigurationVersion = reader.U8("configurationVersion", "configurationVersion", recording && version != 1 ? "must be 1" : null);
        var profile = At(payload, 1);
        ProfileIndication = reader.U8("AVCProfileIndication", "AVCProfileIndication", recording ? AvcNames.Profile(profile) : null);
        var compatibility = At(payload, 2);
        ProfileCompatibility = reader.U8("profile_compatibility", "profile_compatibility", recording ? ConstraintMeaning(compatibility) : null);
        var level = At(payload, 3);
        LevelIndication = reader.U8("AVCLevelIndication", "AVCLevelIndication", recording ? AvcNames.LevelIdc(level) : null);
        LengthSizeMinusOne = ReadPacked(ref reader, payload, payloadOffset, recorder,
            "reserved_length_size", 6, "lengthSizeMinusOne", 2, AvcNames.LengthSizeMinusOne);
        // A record shorter than 5 bytes holds no length size, and the layout of a version other than 1 is not defined: neither declares one.
        DeclaresLengthSize = !reader.Failed && ConfigurationVersion == 1;
        var spsCount = ReadPacked(ref reader, payload, payloadOffset, recorder,
            "reserved_sps_count", 3, "numOfSequenceParameterSets", 5, null);
        if (reader.Failed)
        {
            Truncate($"avcC holds {payload.Length} bytes; its fixed part needs at least 7 (version, profile, compatibility, level, length size, two counts)",
                payloadOffset, "avcC.configurationVersion");
            return;
        }

        if (ConfigurationVersion != 1)
            Add(AvcRules.ConfigInvalid, $"configurationVersion is {ConfigurationVersion}; the only defined version is 1", payloadOffset, "avcC.configurationVersion");
        if (DeclaresLengthSize && LengthSizeMinusOne == 2)
            Add(AvcRules.LengthSizeReserved,
                "lengthSizeMinusOne is 2, which would mean 3-byte NAL length prefixes; only 1, 2 or 4 bytes (values 0, 1, 3) are allowed",
                payloadOffset + 4, "avcC.lengthSizeMinusOne");

        DeclaredSpsCount = spsCount;
        if (!ReadParameterSets(ref reader, isSps: true, spsCount, recorder)) return;

        var ppsCount = reader.U8("numOfPictureParameterSets", "numOfPictureParameterSets");
        if (reader.Failed)
        {
            Truncate("avcC ends before numOfPictureParameterSets", reader.Offset, "avcC.numOfPictureParameterSets");
            return;
        }
        DeclaredPpsCount = ppsCount;
        if (!ReadParameterSets(ref reader, isSps: false, ppsCount, recorder)) return;

        if (HasExtensionSyntax(ProfileIndication) && reader.Remaining >= 4) ReadExtension(ref reader, payload, payloadOffset, recorder);

        CheckCompleteness(entryType, payloadOffset);
        CheckAgainstSps(payloadOffset);
    }

    /// <summary>Profiles whose record carries chroma_format, bit depths and SPS extensions (absence is tolerated: many muxers omit them).</summary>
    private static bool HasExtensionSyntax(int profile) => profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 144;

    private static string ConstraintMeaning(byte value)
    {
        var parts = new List<string>(6);
        for (var i = 0; i < 6; i++)
            if ((value & (0x80 >> i)) != 0) parts.Add($"constraint_set{i}_flag");
        return parts.Count == 0 ? "no constraint flags set" : string.Join(", ", parts);
    }

    private static int ReadPacked(ref FieldReader reader, ReadOnlySpan<byte> payload, long payloadOffset, FieldRecorder? recorder,
        string reservedId, int reservedBits, string valueId, int valueBits, Func<long, string?>? meaning)
    {
        var at = reader.Position;
        var value = At(payload, at);
        reader.Skip(1);
        if (reader.Failed) return 0;
        var field = value & ((1 << valueBits) - 1);
        if (recorder is not null)
        {
            var reserved = value >> valueBits;
            var expected = (1 << reservedBits) - 1;
            recorder.Bits(reservedId, "reserved", (ulong)reserved, payloadOffset + at, 0, reservedBits, reserved == expected ? null : "should be all ones");
            recorder.Bits(valueId, valueId, (ulong)field, payloadOffset + at, reservedBits, valueBits, meaning?.Invoke(field));
        }
        return field;
    }

    private bool ReadParameterSets(ref FieldReader reader, bool isSps, int count, FieldRecorder? recorder)
    {
        var kind = isSps ? "sequence parameter set" : "picture parameter set";
        var listPath = isSps ? "avcC.sps.sequenceParameterSetLength" : "avcC.pps.pictureParameterSetLength";
        for (var index = 0; index < count; index++)
        {
            if (reader.Remaining < 2)
            {
                Truncate($"avcC ends inside the {kind} list: entry {index + 1} of {count} has no length field", reader.Offset, listPath);
                return false;
            }
            var lengthOffset = reader.Offset;
            var declared = BinaryPrimitives.ReadUInt16BigEndian(reader.Rest);
            var available = reader.Remaining - 2;
            recorder?.Enter(isSps ? "sps" : "pps", $"{(isSps ? "Sequence" : "Picture")} parameter set {index + 1}", lengthOffset, 2 + Math.Min(declared, available));
            reader.U16(isSps ? "sequenceParameterSetLength" : "pictureParameterSetLength", isSps ? "sequenceParameterSetLength" : "pictureParameterSetLength");
            if (declared > available)
            {
                Truncate($"{kind} {index + 1} declares {declared} bytes but only {available} are left in the avcC record", lengthOffset, listPath);
                recorder?.Leave();
                return false;
            }
            var nal = reader.Rest[..declared];
            var nalOffset = reader.Offset;
            if (isSps) AddSps(nal, nalOffset, index, recorder);
            else AddPps(nal, nalOffset, index, recorder);
            reader.Skip(declared);
            recorder?.Leave();
        }
        return true;
    }

    private void AddSps(ReadOnlySpan<byte> nal, long nalOffset, int index, FieldRecorder? recorder)
    {
        var what = $"SPS {index + 1} in avcC";
        if (nal.Length == 0)
        {
            Add(AvcRules.ConfigInvalid, $"{what} has length 0", nalOffset - 2, "avcC.sps.sequenceParameterSetLength");
            structureBroken = true;
            spsList.Add(new AvcConfigNal([], nalOffset));
            return;
        }
        AvcNal.RecordHeader(recorder, nal[0], nalOffset);
        if (AvcNal.ForbiddenBit(nal[0]) || AvcNal.TypeOf(nal[0]) != AvcNal.Sps)
        {
            Add(AvcRules.SpsParseFailed,
                $"{what} starts with NAL header 0x{nal[0]:X2} (type {AvcNal.TypeOf(nal[0])}), which is not an SPS (type 7)", nalOffset, "avcC.sps.nal_unit_type");
            structureBroken = true;
            spsList.Add(new AvcConfigNal(nal.ToArray(), nalOffset));
            return;
        }
        var sps = AvcParameterSetParser.ParseSps(nal, nalOffset, recorder);
        spsList.Add(new AvcConfigNal(sps.Raw!, nalOffset, sps));
        Sets.Set(sps);
        AvcParameterSetIssues.Collect(sps, what, "avcC.sps.", nalOffset, issues);
        if (!sps.IsUsable) structureBroken = true;
    }

    private void AddPps(ReadOnlySpan<byte> nal, long nalOffset, int index, FieldRecorder? recorder)
    {
        var what = $"PPS {index + 1} in avcC";
        if (nal.Length == 0)
        {
            Add(AvcRules.ConfigInvalid, $"{what} has length 0", nalOffset - 2, "avcC.pps.pictureParameterSetLength");
            structureBroken = true;
            ppsList.Add(new AvcConfigNal([], nalOffset));
            return;
        }
        AvcNal.RecordHeader(recorder, nal[0], nalOffset);
        if (AvcNal.ForbiddenBit(nal[0]) || AvcNal.TypeOf(nal[0]) != AvcNal.Pps)
        {
            Add(AvcRules.PpsParseFailed,
                $"{what} starts with NAL header 0x{nal[0]:X2} (type {AvcNal.TypeOf(nal[0])}), which is not a PPS (type 8)", nalOffset, "avcC.pps.nal_unit_type");
            structureBroken = true;
            ppsList.Add(new AvcConfigNal(nal.ToArray(), nalOffset));
            return;
        }
        var pps = AvcParameterSetParser.ParsePps(nal, nalOffset, Sets, recorder);
        ppsList.Add(new AvcConfigNal(pps.Raw!, nalOffset, Pps: pps));
        Sets.Set(pps);
        AvcParameterSetIssues.Collect(pps, what, "avcC.pps.", nalOffset, issues);
        if (!pps.IsUsable) structureBroken = true;
    }

    private void ReadExtension(ref FieldReader reader, ReadOnlySpan<byte> payload, long payloadOffset, FieldRecorder? recorder)
    {
        HasExtension = true;
        ExtensionChromaFormat = ReadPacked(ref reader, payload, payloadOffset, recorder,
            "reserved_chroma_format", 6, "chroma_format", 2, AvcNames.ChromaFormat);
        ExtensionBitDepthLuma = ReadPacked(ref reader, payload, payloadOffset, recorder,
            "reserved_bit_depth_luma", 5, "bit_depth_luma_minus8", 3, null) + 8;
        ExtensionBitDepthChroma = ReadPacked(ref reader, payload, payloadOffset, recorder,
            "reserved_bit_depth_chroma", 5, "bit_depth_chroma_minus8", 3, null) + 8;
        var count = reader.U8("numOfSequenceParameterSetExt", "numOfSequenceParameterSetExt");
        if (reader.Failed)
        {
            Truncate("avcC ends inside the High-profile extension", reader.Offset, "avcC.numOfSequenceParameterSetExt");
            return;
        }
        for (var index = 0; index < count; index++)
        {
            if (reader.Remaining < 2)
            {
                Truncate($"avcC ends inside the SPS extension list: entry {index + 1} of {count} has no length field", reader.Offset,
                    "avcC.sps_ext.sequenceParameterSetExtLength");
                return;
            }
            var lengthOffset = reader.Offset;
            var declared = BinaryPrimitives.ReadUInt16BigEndian(reader.Rest);
            var available = reader.Remaining - 2;
            recorder?.Enter("sps_ext", $"Sequence parameter set extension {index + 1}", lengthOffset, 2 + Math.Min(declared, available));
            reader.U16("sequenceParameterSetExtLength", "sequenceParameterSetExtLength");
            if (declared > available)
            {
                Truncate($"SPS extension {index + 1} declares {declared} bytes but only {available} are left in the avcC record", lengthOffset,
                    "avcC.sps_ext.sequenceParameterSetExtLength");
                recorder?.Leave();
                return;
            }
            var nal = reader.Rest[..declared];
            var nalOffset = reader.Offset;
            if (nal.Length > 0)
            {
                AvcNal.RecordHeader(recorder, nal[0], nalOffset);
                if (nal.Length > 1 && recorder is not null)
                    recorder.Field("sequence_parameter_set_extension", "sequence_parameter_set_extension", Fmt.Bytes(nal[1..]), null, nalOffset + 1, nal.Length - 1);
            }
            extensionList.Add(new AvcConfigNal(nal.ToArray(), nalOffset));
            reader.Skip(declared);
            recorder?.Leave();
        }
    }

    private void CheckCompleteness(string? entryType, long payloadOffset)
    {
        var inband = entryType is "avc3" or "avc4";
        var severity = inband ? Severity.Info : Severity.Warning;
        var suffix = inband
            ? $" ({entryType}: parameter sets may be delivered inside the stream instead)"
            : entryType is null ? "" : $" ({entryType}: all parameter sets belong in the sample entry)";
        if (DeclaredSpsCount == 0)
            Add(AvcRules.ConfigNoSps, "avcC declares no sequence parameter set" + suffix, payloadOffset + 5, "avcC.numOfSequenceParameterSets", severity);
        if (DeclaredPpsCount == 0)
            Add(AvcRules.ConfigNoPps, "avcC declares no picture parameter set" + suffix, payloadOffset + 5, "avcC.numOfPictureParameterSets", severity);
    }

    private void CheckAgainstSps(long payloadOffset)
    {
        var usable = new List<AvcSps>(spsList.Count);
        foreach (var item in spsList)
            if (item.Sps is { IsUsable: true } sps) usable.Add(sps);
        if (usable.Count == 0) return;

        var profileMatches = usable.Exists(s => s.ProfileIdc == ProfileIndication);
        if (!profileMatches)
        {
            var first = usable[0];
            Add(AvcRules.ConfigSpsMismatch,
                $"avcC says profile {ProfileIndication} ({AvcNames.Profile(ProfileIndication)}) but the SPS says profile {first.ProfileIdc} ({AvcNames.Profile(first.ProfileIdc)})",
                payloadOffset + 1, "avcC.AVCProfileIndication", Severity.Warning);
            return;
        }
        if (!usable.Exists(s => s.ConstraintFlags == ProfileCompatibility))
            Add(AvcRules.ConfigSpsMismatch,
                $"avcC profile_compatibility 0x{ProfileCompatibility:X2} differs from the SPS value 0x{usable[0].ConstraintFlags:X2}",
                payloadOffset + 2, "avcC.profile_compatibility", Severity.Info);
        if (!usable.Exists(s => s.LevelIdc == LevelIndication))
        {
            var highest = usable.Max(s => s.LevelIdc);
            Add(AvcRules.ConfigSpsMismatch,
                $"avcC says level_idc {LevelIndication} but the SPS says {highest} (the avcC level should be the highest level of its parameter sets)",
                payloadOffset + 3, "avcC.AVCLevelIndication", Severity.Info);
        }
        if (HasExtension)
        {
            var first = usable[0];
            if (ExtensionChromaFormat != first.ChromaFormatIdc || ExtensionBitDepthLuma != first.BitDepthLuma || ExtensionBitDepthChroma != first.BitDepthChroma)
                Add(AvcRules.ConfigSpsMismatch,
                    $"avcC extension says chroma_format {ExtensionChromaFormat}, bit depths {ExtensionBitDepthLuma}/{ExtensionBitDepthChroma} but the SPS says {first.ChromaFormatIdc}, {first.BitDepthLuma}/{first.BitDepthChroma}",
                    null, "avcC.chroma_format", Severity.Info);
        }
    }
}
