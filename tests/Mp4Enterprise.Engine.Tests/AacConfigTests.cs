using Mp4Enterprise.Engine.Codecs.Aac;
using Mp4Enterprise.Engine.Fields;
using static Mp4Enterprise.Engine.Tests.AacKit;

namespace Mp4Enterprise.Engine.Tests;

public sealed class AacConfigTests
{
    private const long Base = 1000;
    private static readonly byte[] FixtureAsc = [0x12, 0x08, 0x56, 0xE5, 0x00];

    private static AudioSpecificConfig Parse(byte[] asc) => AudioSpecificConfig.Parse(asc);

    private static byte[] Bits(params (long Value, int Count)[] fields) => PackBits(fields);

    private static (AudioSpecificConfig Config, List<FieldRow> Rows) ParseWithRows(byte[] asc)
    {
        var recorder = new FieldRecorder("asc");
        var config = AudioSpecificConfig.Parse(asc, Base, recorder);
        return (config, recorder.Complete().Rows.ToList());
    }

    [Fact]
    public void FixtureConfigIsLowComplexityWithTheExtensionSignalledAbsent()
    {
        var c = Parse(FixtureAsc);
        Assert.Equal(AscStatus.Ok, c.Status);
        Assert.Null(c.Problem);
        Assert.Equal(2, c.AudioObjectType);
        Assert.Equal(2, c.BaseObjectType);
        Assert.Equal(4, c.SamplingFrequencyIndex);
        Assert.Equal(44100, c.SamplingFrequency);
        Assert.Equal(1, c.ChannelConfiguration);
        Assert.Equal(1, c.ChannelCount);
        Assert.Equal(1024, c.FrameLength);
        Assert.Equal(AacExtensionSignalling.BackwardCompatible, c.Signalling);
        Assert.False(c.SbrPresent);
        Assert.Null(c.PsPresent);
        Assert.Equal(5, c.ExtensionObjectType);
        Assert.Equal(44100, c.OutputSamplingFrequency);
        Assert.Equal(1, c.OutputChannelCount);
        Assert.Equal("AAC-LC", c.ShortName);
        Assert.Equal("AAC-LC (extension signalled, SBR absent)", c.ProfileName);
        Assert.True(c.HasCoreParameters);
    }

    [Fact]
    public void RowsCarryTheExactBitPositionsOfTheFixtureConfig()
    {
        var (_, rows) = ParseWithRows(FixtureAsc);
        var type = rows.Single(r => r.Path == "audio_object_type");
        Assert.Equal((Base, 1, 0, 5), (type.Offset, type.Length, type.BitStart, type.BitLength));
        Assert.Equal("2", type.Raw);
        var index = rows.Single(r => r.Path == "sampling_frequency_index");
        Assert.Equal((Base, 2, 5, 4), (index.Offset, index.Length, index.BitStart, index.BitLength));
        Assert.Equal("4", index.Raw);
        Assert.Equal("44.1 kHz", index.Meaning);
        var channels = rows.Single(r => r.Path == "channel_configuration");
        Assert.Equal((Base + 1, 1, 1, 4), (channels.Offset, channels.Length, channels.BitStart, channels.BitLength));
        var sync = rows.Single(r => r.Path == "sync_extension.sync_extension_type");
        Assert.Equal("695", sync.Raw);
        Assert.Equal((Base + 2, 2), (sync.Offset, sync.Length));
        var sbr = rows.Single(r => r.Path == "sync_extension.sbr_present_flag");
        Assert.Equal((Base + 4, 0), (sbr.Offset, sbr.BitStart));
        Assert.Equal("no SBR", sbr.Meaning);
        Assert.Equal("7 bits", rows.Single(r => r.Path == "unused_bits").Raw);
        Assert.All(rows, r => Assert.InRange(r.Offset, Base, Base + FixtureAsc.Length));
    }

    [Theory]
    [InlineData(0, 96000)]
    [InlineData(1, 88200)]
    [InlineData(2, 64000)]
    [InlineData(3, 48000)]
    [InlineData(4, 44100)]
    [InlineData(5, 32000)]
    [InlineData(6, 24000)]
    [InlineData(7, 22050)]
    [InlineData(8, 16000)]
    [InlineData(9, 12000)]
    [InlineData(10, 11025)]
    [InlineData(11, 8000)]
    [InlineData(12, 7350)]
    public void SamplingFrequencyIndexTable(int index, int hertz)
    {
        var c = Parse(LcAsc(index));
        Assert.Equal(AscStatus.Ok, c.Status);
        Assert.Equal(hertz, c.SamplingFrequency);
        Assert.Equal(index, c.SamplingFrequencyIndex);
    }

    [Theory]
    [InlineData(13)]
    [InlineData(14)]
    public void ReservedSamplingFrequencyIndexIsInvalid(int index)
    {
        var c = Parse(LcAsc(index));
        Assert.Equal(AscStatus.Invalid, c.Status);
        Assert.Contains("reserved", c.Problem);
        Assert.False(c.HasCoreParameters);
        Assert.Equal(0, c.SamplingFrequency);
    }

    [Fact]
    public void ExplicitSamplingFrequencyIsReadFrom24Bits()
    {
        var c = Parse(Bits((2, 5), (15, 4), (44100, 24), (2, 4), (0, 3)));
        Assert.Equal(AscStatus.Ok, c.Status);
        Assert.Equal(15, c.SamplingFrequencyIndex);
        Assert.Equal(44100, c.SamplingFrequency);
        Assert.Equal(2, c.ChannelCount);

        var odd = Parse(Bits((2, 5), (15, 4), (12345, 24), (1, 4), (0, 3)));
        Assert.Equal(12345, odd.SamplingFrequency);

        var zero = Parse(Bits((2, 5), (15, 4), (0, 24), (1, 4), (0, 3)));
        Assert.Equal(AscStatus.Invalid, zero.Status);
    }

    [Theory]
    [InlineData(1, 1, "mono (1/0)")]
    [InlineData(2, 2, "stereo (2/0)")]
    [InlineData(3, 3, "3.0 (3/0)")]
    [InlineData(4, 4, "4.0 (3/1)")]
    [InlineData(5, 5, "5.0 (3/2)")]
    [InlineData(6, 6, "5.1 (3/2.1)")]
    [InlineData(7, 8, "7.1 (5/2.1)")]
    [InlineData(11, 7, "6.1 (3/3.1)")]
    [InlineData(12, 8, "7.1 (3/2/2.1)")]
    [InlineData(13, 24, "22.2 (24 channels)")]
    [InlineData(14, 8, "7.1 (3/2.1 with 2/0 height)")]
    public void ChannelConfigurations(int config, int channels, string layout)
    {
        var (c, rows) = ParseWithRows(LcAsc(4, config));
        Assert.Equal(AscStatus.Ok, c.Status);
        Assert.Equal(channels, c.ChannelCount);
        Assert.Equal(config, c.ChannelConfiguration);
        Assert.Contains(layout, rows.Single(r => r.Path == "channel_configuration").Meaning);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(15)]
    public void ReservedChannelConfigurationIsInvalid(int config)
    {
        var c = Parse(LcAsc(4, config));
        Assert.Equal(AscStatus.Invalid, c.Status);
        Assert.Equal(0, c.ChannelCount);
        Assert.False(c.HasCoreParameters);
    }

    [Fact]
    public void ObjectTypeZeroIsInvalid()
    {
        var c = Parse(LcAsc(4, 2, audioObjectType: 0));
        Assert.Equal(AscStatus.Invalid, c.Status);
        Assert.Contains("Null", c.Problem);
    }

    [Theory]
    [InlineData(1, "AAC Main")]
    [InlineData(2, "AAC-LC")]
    [InlineData(3, "AAC SSR")]
    [InlineData(4, "AAC LTP")]
    public void ClassicObjectTypesAreFullyRead(int objectType, string name)
    {
        var c = Parse(LcAsc(3, 2, objectType));
        Assert.Equal(AscStatus.Ok, c.Status);
        Assert.Equal(name, c.ShortName);
        Assert.Equal(1024, c.FrameLength);
    }

    [Theory]
    [InlineData(33, "MPEG-1 Layer 2")]
    [InlineData(42, "USAC")]
    [InlineData(36, "ALS")]
    public void EscapedObjectTypesAreHeaderParsedOnly(int objectType, string name)
    {
        var c = Parse(Bits((31, 5), (objectType - 32, 6), (3, 4), (2, 4), (0, 16)));
        Assert.Equal(AscStatus.Unsupported, c.Status);
        Assert.Equal(objectType, c.BaseObjectType);
        Assert.Equal(48000, c.SamplingFrequency);
        Assert.Equal(name, c.ShortName);
        Assert.True(c.HasCoreParameters);
        Assert.Contains("not read", c.Problem);
    }

    [Theory]
    [InlineData(0, 512)]
    [InlineData(1, 480)]
    public void EnhancedLowDelayFrameLength(int flag, int frameLength)
    {
        var c = Parse(Bits((31, 5), (7, 6), (4, 4), (1, 4), (flag, 1), (0, 7)));
        Assert.Equal(AscStatus.Unsupported, c.Status);
        Assert.Equal(39, c.BaseObjectType);
        Assert.Equal(frameLength, c.FrameLength);
    }

    [Theory]
    [InlineData(2, 0, 1024)]
    [InlineData(2, 1, 960)]
    [InlineData(1, 1, 960)]
    [InlineData(17, 1, 960)]
    [InlineData(23, 0, 512)]
    [InlineData(23, 1, 480)]
    public void FrameLengthFlag(int objectType, int flag, int frameLength)
    {
        var withEp = objectType is 17 or 23;
        var c = Parse(Bits((objectType, 5), (4, 4), (2, 4), (flag, 1), (0, 1), (0, 1), (0, withEp ? 2 : 0)));
        Assert.Equal(AscStatus.Ok, c.Status);
        Assert.Equal(frameLength, c.FrameLength);
    }

    [Fact]
    public void ErrorResilientConfigurationsReadTheirExtraFlagsAndErrorProtection()
    {
        var withFlags = Parse(Bits((17, 5), (4, 4), (2, 4), (0, 1), (0, 1), (1, 1), (1, 1), (1, 1), (1, 1), (0, 1), (0, 2)));
        Assert.Equal(AscStatus.Ok, withFlags.Status);
        Assert.Equal(0, withFlags.EpConfig);

        var protectedStream = Parse(Bits((17, 5), (4, 4), (2, 4), (0, 1), (0, 1), (0, 1), (2, 2), (0, 8)));
        Assert.Equal(AscStatus.Ok, protectedStream.Status);
        Assert.Equal(2, protectedStream.EpConfig);
        Assert.Equal(AacExtensionSignalling.None, protectedStream.Signalling);
    }

    [Fact]
    public void ExplicitHierarchicalSbr()
    {
        var c = Parse(Bits((5, 5), (6, 4), (2, 4), (3, 4), (2, 5), (0, 1), (0, 1), (0, 1)));
        Assert.Equal(AscStatus.Ok, c.Status);
        Assert.Equal(AacExtensionSignalling.Hierarchical, c.Signalling);
        Assert.Equal(5, c.AudioObjectType);
        Assert.Equal(2, c.BaseObjectType);
        Assert.Equal(24000, c.SamplingFrequency);
        Assert.Equal(48000, c.ExtensionSamplingFrequency);
        Assert.Equal(48000, c.OutputSamplingFrequency);
        Assert.True(c.SbrPresent);
        Assert.Null(c.PsPresent);
        Assert.Equal(1024, c.FrameLength);
        Assert.Equal("HE-AAC", c.ShortName);
        Assert.Equal("HE-AAC (AAC-LC + SBR)", c.ProfileName);
    }

    [Fact]
    public void ExplicitHierarchicalParametricStereo()
    {
        var c = Parse(Bits((29, 5), (6, 4), (1, 4), (3, 4), (2, 5), (0, 1), (0, 1), (0, 1)));
        Assert.Equal(AscStatus.Ok, c.Status);
        Assert.True(c.SbrPresent);
        Assert.True(c.PsPresent);
        Assert.Equal(1, c.ChannelCount);
        Assert.Equal(2, c.OutputChannelCount);
        Assert.Equal(48000, c.OutputSamplingFrequency);
        Assert.Equal("HE-AACv2", c.ShortName);
        Assert.Equal("HE-AAC v2 (AAC-LC + SBR + PS)", c.ProfileName);
    }

    [Fact]
    public void TheMp3OnMp4DraftLayoutOfObjectType29IsNotMistakenForParametricStereo()
    {
        var c = Parse(Bits((29, 5), (6, 4), (1, 4), (0b010000000, 9), (0, 8)));
        Assert.Equal(AscStatus.Unsupported, c.Status);
        Assert.Contains("MP3", c.Problem);
        Assert.Null(c.PsPresent);
    }

    [Fact]
    public void ImplicitSbrAndParametricStereoSignalling()
    {
        var sbrOnly = Parse(Bits((2, 5), (6, 4), (2, 4), (0, 3), (0x2B7, 11), (5, 5), (1, 1), (3, 4)));
        Assert.Equal(AscStatus.Ok, sbrOnly.Status);
        Assert.Equal(AacExtensionSignalling.BackwardCompatible, sbrOnly.Signalling);
        Assert.True(sbrOnly.SbrPresent);
        Assert.Null(sbrOnly.PsPresent);
        Assert.Equal(24000, sbrOnly.SamplingFrequency);
        Assert.Equal(48000, sbrOnly.OutputSamplingFrequency);
        Assert.Equal("HE-AAC", sbrOnly.ShortName);

        var withPs = Parse(Bits((2, 5), (6, 4), (1, 4), (0, 3), (0x2B7, 11), (5, 5), (1, 1), (3, 4), (0x548, 11), (1, 1)));
        Assert.True(withPs.SbrPresent);
        Assert.True(withPs.PsPresent);
        Assert.Equal(2, withPs.OutputChannelCount);
        Assert.Equal("HE-AACv2", withPs.ShortName);

        var psAbsent = Parse(Bits((2, 5), (6, 4), (1, 4), (0, 3), (0x2B7, 11), (5, 5), (1, 1), (3, 4), (0x548, 11), (0, 1)));
        Assert.True(psAbsent.SbrPresent);
        Assert.False(psAbsent.PsPresent);
    }

    [Fact]
    public void ExplicitExtensionRateUsesTheEscapeIndex()
    {
        var c = Parse(Bits((2, 5), (6, 4), (2, 4), (0, 3), (0x2B7, 11), (5, 5), (1, 1), (15, 4), (48000, 24)));
        Assert.Equal(48000, c.ExtensionSamplingFrequency);
    }

    [Fact]
    public void ExtensionOfAnotherTypeLeavesSbrUnknown()
    {
        var c = Parse(Bits((2, 5), (4, 4), (2, 4), (0, 3), (0x2B7, 11), (22, 5), (0, 8)));
        Assert.Equal(22, c.ExtensionObjectType);
        Assert.Null(c.SbrPresent);
        Assert.Contains("extension type 22", c.SignallingText);
    }

    [Fact]
    public void BitsThatAreNotTheSyncMarkerAreNotAnExtension()
    {
        var c = Parse(Bits((2, 5), (4, 4), (2, 4), (0, 3), (0x123, 11), (0, 8)));
        Assert.Equal(AscStatus.Ok, c.Status);
        Assert.Equal(AacExtensionSignalling.None, c.Signalling);
        Assert.Null(c.SbrPresent);
    }

    [Fact]
    public void MinimalProgramConfigElementGivesTheChannelCount()
    {
        var mono = Parse(Bits((2, 5), (4, 4), (0, 4), (0, 3),
            (0, 4), (1, 2), (4, 4), (1, 4), (0, 4), (0, 4), (0, 2), (0, 3), (0, 4), (0, 1), (0, 1), (0, 1),
            (0, 1), (0, 4), (0, 1), (0, 8)));
        Assert.Equal(AscStatus.Ok, mono.Status);
        Assert.True(mono.HasProgramConfig);
        Assert.Equal(0, mono.ChannelConfiguration);
        Assert.Equal(1, mono.ChannelCount);

        var surround = Parse(SurroundProgramConfig);
        Assert.Equal(AscStatus.Ok, surround.Status);
        Assert.Equal(6, surround.ChannelCount);
    }

    // centre SCE + front CPE + back CPE + one LFE, with the padding that byte-aligns the comment length
    private static readonly byte[] SurroundProgramConfig = Bits((2, 5), (4, 4), (0, 4), (0, 3),
        (0, 4), (1, 2), (4, 4), (2, 4), (0, 4), (1, 4), (1, 2), (0, 3), (0, 4), (0, 1), (0, 1), (0, 1),
        (0, 1), (0, 4), (1, 1), (0, 4), (1, 1), (1, 4), (0, 4), (0, 3), (0, 8));

    [Fact]
    public void ProgramConfigElementRowsAreRecorded()
    {
        var asc = Bits((2, 5), (4, 4), (0, 4), (0, 3),
            (0, 4), (1, 2), (4, 4), (1, 4), (0, 4), (0, 4), (0, 2), (0, 3), (0, 4), (0, 1), (0, 1), (0, 1),
            (1, 1), (0, 4), (0, 1), (0, 8));
        var (c, rows) = ParseWithRows(asc);
        Assert.Equal(2, c.ChannelCount);
        Assert.Equal("CPE 0", rows.Single(r => r.Path == "ga_specific_config.program_config_element.front_channel_elements").Raw);
        Assert.True(rows.Single(r => r.Path == "ga_specific_config.program_config_element").IsGroup);
    }

    [Fact]
    public void ProgramConfigElementThatRunsOutIsTruncated()
    {
        var c = Parse(Bits((2, 5), (4, 4), (0, 4), (0, 3), (0, 4), (1, 2), (4, 4), (1, 4)));
        Assert.Equal(AscStatus.Truncated, c.Status);
        Assert.Contains("program config element", c.Problem);
        Assert.False(c.HasCoreParameters);
    }

    [Theory]
    [InlineData(0, "Truncated")]
    [InlineData(1, "Truncated")]
    [InlineData(2, "Ok")]
    [InlineData(3, "Ok")]
    [InlineData(4, "ExtensionCut")]
    [InlineData(5, "Ok")]
    public void PrefixesOfTheFixtureConfig(int length, string status)
    {
        var c = Parse(FixtureAsc[..length]);
        Assert.Equal(status, c.Status.ToString());
        Assert.Equal(status == "Ok", c.Problem is null);
        if (length >= 2) Assert.Equal(44100, c.SamplingFrequency);
    }

    public static IEnumerable<object[]> ValidConfigs()
    {
        yield return [FixtureAsc];
        yield return [LcAsc(7, 6)];
        yield return [Bits((5, 5), (6, 4), (2, 4), (3, 4), (2, 5), (0, 1), (0, 1), (0, 1))];
        yield return [Bits((29, 5), (6, 4), (1, 4), (3, 4), (2, 5), (0, 1), (0, 1), (0, 1))];
        yield return [Bits((2, 5), (6, 4), (1, 4), (0, 3), (0x2B7, 11), (5, 5), (1, 1), (3, 4), (0x548, 11), (1, 1))];
        yield return [Bits((2, 5), (15, 4), (44100, 24), (2, 4), (0, 3))];
        yield return [SurroundProgramConfig];
        yield return [Bits((17, 5), (4, 4), (2, 4), (0, 1), (0, 1), (1, 1), (1, 1), (1, 1), (1, 1), (0, 1), (0, 2))];
        yield return [Bits((31, 5), (7, 6), (4, 4), (1, 4), (0, 1), (0, 7))];
        yield return [Bits((31, 5), (10, 6), (3, 4), (0, 4), (0, 40))];
    }

    [Theory]
    [MemberData(nameof(ValidConfigs))]
    public void ParsingNeverThrowsAndStaysConsistentOnPrefixesAndBitFlips(byte[] valid)
    {
        for (var length = 0; length <= valid.Length; length++) CheckConsistent(valid[..length]);
        for (var i = 0; i < valid.Length; i++)
        {
            for (var bit = 0; bit < 8; bit++)
            {
                var variant = (byte[])valid.Clone();
                variant[i] ^= (byte)(1 << bit);
                CheckConsistent(variant);
            }
        }
        CheckConsistent(new byte[valid.Length]);
        CheckConsistent(Enumerable.Repeat((byte)0xFF, valid.Length).ToArray());
    }

    private static void CheckConsistent(byte[] data)
    {
        var (config, rows) = ParseWithRows(data);
        var quiet = AudioSpecificConfig.Parse(data);
        Assert.Equal(config.Status, quiet.Status);
        Assert.Equal(config.SamplingFrequency, quiet.SamplingFrequency);
        Assert.Equal(config.ChannelCount, quiet.ChannelCount);
        Assert.Equal(config.Status == AscStatus.Ok, config.Problem is null);
        Assert.InRange(config.ChannelCount, 0, 24);
        Assert.InRange(config.SamplingFrequency, 0, 16_777_215);
        Assert.InRange(config.FrameLength, 0, 1024);
        if (config.Status is AscStatus.Truncated or AscStatus.Invalid) Assert.False(config.HasCoreParameters);
        foreach (var row in rows.Where(r => r.Offset >= 0))
        {
            Assert.InRange(row.Offset, Base, Base + data.Length);
            Assert.InRange(row.Offset + row.Length, Base, Base + data.Length);
        }
    }

    [Fact]
    public void ManyBytesOfGarbageAreCheap()
    {
        var data = new byte[1 << 20];
        new Random(7).NextBytes(data);
        for (var i = 0; i < 200; i++) AudioSpecificConfig.Parse(data.AsSpan(i * 16, 64));
        var all = AudioSpecificConfig.Parse(data);
        Assert.True(all.BitsRead < 4096);
    }
}
