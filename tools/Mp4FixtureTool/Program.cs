using System.Buffers.Binary;
using Mp4Enterprise.TestSupport;

namespace Mp4Enterprise.FixtureTool;

/// <summary>
/// Container surgery the FFmpeg muxers cannot do. Everything here is built on the shared test builder/mutation code
/// (tests\Shared\Mp4*.cs) so the fixtures and the unit tests agree on what a well-formed file looks like.
/// </summary>
internal static class Program
{
    private const string Usage = """
        usage:
          Mp4FixtureTool multi-mdat <in.mp4> <out.mp4>
          Mp4FixtureTool resolution-change <WxH> <first.h264> <WxH> <second.h264> <out.mp4>
          Mp4FixtureTool he-aac <in.adts> <out.mp4>
          Mp4FixtureTool check-hdr <in.mp4>
        """;

    private static int Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["multi-mdat", var input, var output]:
                    File.WriteAllBytes(output, MultiMdat(File.ReadAllBytes(input)));
                    return 0;
                case ["resolution-change", var firstSize, var first, var secondSize, var second, var output]:
                    File.WriteAllBytes(output, ResolutionChange(ParseSize(firstSize), File.ReadAllBytes(first), ParseSize(secondSize), File.ReadAllBytes(second)));
                    return 0;
                case ["he-aac", var input, var output]:
                    File.WriteAllBytes(output, HeAac(File.ReadAllBytes(input)));
                    return 0;
                case ["check-hdr", var input]:
                    return CheckHdr(File.ReadAllBytes(input));
                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or ArgumentException or KeyNotFoundException or FormatException)
        {
            Console.Error.WriteLine("error: " + e.Message);
            return 1;
        }
    }

    /// <summary>Splits the single mdat of a real file at a chunk boundary near its middle and puts a free box in the gap; every sample keeps its bytes.</summary>
    private static byte[] MultiMdat(byte[] file)
    {
        var layout = Mp4Mutations.Relayout(file);
        var mdat = layout.TopLevel.Single(b => b.Type == "mdat");
        var samples = Mp4TableReader.Read(file, layout);
        var chunkStarts = samples
            .GroupBy(s => (s.Track, s.Chunk))
            .Select(g => g.Min(s => s.Offset))
            .Where(offset => offset > mdat.PayloadOffset)
            .ToArray();
        var middle = mdat.PayloadOffset + (mdat.PayloadSize / 2);
        var split = chunkStarts.MinBy(offset => Math.Abs(offset - middle));
        var result = Mp4Mutations.SplitMdat(file, layout, mdat.Path, split, Mp4Mutations.MakeBox("free", new byte[24]));

        var rebuilt = Mp4TableReader.Read(result);
        if (rebuilt.Count != samples.Count) throw new InvalidOperationException("The sample count changed.");
        for (var i = 0; i < samples.Count; i++)
        {
            var same = samples[i].Size == rebuilt[i].Size
                && file.AsSpan((int)samples[i].Offset, (int)samples[i].Size).SequenceEqual(result.AsSpan((int)rebuilt[i].Offset, (int)rebuilt[i].Size));
            if (!same) throw new InvalidOperationException($"Sample {samples[i].Track}/{samples[i].Index} changed.");
        }

        Console.WriteLine($"mdat split at {split}: {samples.Count(s => s.Offset < split)} samples in the first mdat, {samples.Count(s => s.Offset >= split)} in the second");
        return result;
    }

    /// <summary>One video track whose stsd has two avc1 entries (different SPS and size); the stsc runs reference entry 1, then entry 2. Samples are the real x264 pictures.</summary>
    private static byte[] ResolutionChange((int Width, int Height) firstSize, byte[] first, (int Width, int Height) secondSize, byte[] second)
    {
        var a = AnnexB.Parse(first);
        var b = AnnexB.Parse(second);
        var track = new Mp4TrackSpec { Handler = "vide", Timescale = 12800, SamplesPerChunk = 10 };
        track.Entries.Add(new Mp4AvcEntry("avc1", firstSize.Width, firstSize.Height) { Sps = a.Sps, Pps = a.Pps, Pasp = (1, 1) });
        track.Entries.Add(new Mp4AvcEntry("avc1", secondSize.Width, secondSize.Height) { Sps = b.Sps, Pps = b.Pps, Pasp = (1, 1) });
        foreach (var (units, entry) in new[] { (a.Units, 1), (b.Units, 2) })
        {
            foreach (var unit in units)
            {
                track.Samples.Add(new Mp4SampleSpec { Data = unit.ToSample(), Duration = 512, IsSync = unit.IsSync, EntryIndex = entry });
            }
        }

        var spec = new Mp4Spec { Brand = "isom" };
        spec.Tracks.Add(track);
        var built = Mp4Builder.Build(spec);
        Console.WriteLine($"{track.Samples.Count} samples ({a.Units.Count} + {b.Units.Count}), 2 sample entries");
        return built.Bytes;
    }

    /// <summary>
    /// Wraps real AAC-LC access units (core rate from the ADTS header) in an mp4a/esds whose AudioSpecificConfig signals explicit hierarchical SBR
    /// (AOT 5, extension rate = twice the core rate). The access units carry no SBR payload, so the file is a structural stand-in for HE-AAC.
    /// </summary>
    private static byte[] HeAac(byte[] adtsStream)
    {
        var adts = Adts.Parse(adtsStream);
        if (adts.ObjectType != 2) throw new InvalidDataException($"Expected AAC-LC (object type 2) in the ADTS stream, found {adts.ObjectType}.");
        var extension = adts.SamplingFrequencyIndex switch
        {
            7 => 4, // 22050 -> 44100
            6 => 3, // 24000 -> 48000
            _ => throw new InvalidDataException("Only 22.05 and 24 kHz core streams are supported."),
        };
        var outputRate = extension == 4 ? 44100u : 48000u;

        var entry = new Mp4AacEntry
        {
            Asc = Mp4Presets.AscExplicitSbr(adts.SamplingFrequencyIndex, adts.Channels, extension),
            ChannelCount = adts.Channels,
            SampleRate = outputRate,
        };
        var track = new Mp4TrackSpec { Handler = "soun", Timescale = outputRate, SamplesPerChunk = 8 };
        track.Entries.Add(entry);
        foreach (var frame in adts.Frames) track.Samples.Add(new Mp4SampleSpec { Data = frame, Duration = 2048 });

        var spec = new Mp4Spec { Brand = "isom" };
        spec.Tracks.Add(track);
        Console.WriteLine($"{adts.Frames.Count} AAC-LC frames, ASC {Convert.ToHexString(entry.Asc)}");
        return Mp4Builder.Build(spec).Bytes;
    }

    private const string MasteringDisplayHex = "33C286C41D4C0BB884D03E803D13404200989680" + "00000001"; // G(13250,34500) B(7500,3000) R(34000,16000) WP(15635,16450) max 10000000 min 1
    private const string ContentLightHex = "03E80190"; // MaxCLL 1000, MaxFALL 400

    /// <summary>
    /// Independent post-condition of the HDR10 fixture, read straight from the bytes: container colr (nclx 9/16/9, limited range), mdcv and clli in the
    /// first avc1 entry, and SEI 137 / SEI 144 with the same values in the first access unit of the first track. Returns 1 when anything is missing.
    /// </summary>
    private static int CheckHdr(byte[] file)
    {
        var layout = Mp4Mutations.Relayout(file);
        const string entry = "moov/trak/mdia/minf/stbl/stsd/avc1";
        var problems = new List<string>();

        void ExpectBox(string child, string expectedHex)
        {
            var box = layout.Find($"{entry}/{child}");
            var actual = box is null ? "(missing)" : Convert.ToHexString(file.AsSpan((int)box.PayloadOffset, (int)box.PayloadSize));
            if (actual != expectedHex) problems.Add($"{child}: expected {expectedHex}, found {actual}");
        }

        ExpectBox("colr", "6E636C78" + "0009" + "0010" + "0009" + "00");
        ExpectBox("mdcv", MasteringDisplayHex);
        ExpectBox("clli", ContentLightHex);

        var lengthSize = (file[layout.Box($"{entry}/avcC").PayloadOffset + 4] & 3) + 1;
        var first = Mp4TableReader.Read(file, layout).First(s => s.Track == 0 && s.Index == 0);
        var unit = file.AsSpan((int)first.Offset, (int)first.Size);
        var nalTypes = new List<int>();
        var seis = new Dictionary<int, string>();
        for (var at = 0; at < unit.Length;)
        {
            var length = 0;
            for (var k = 0; k < lengthSize; k++) length = (length << 8) | unit[at + k];
            at += lengthSize;
            var nal = unit.Slice(at, length);
            at += length;
            nalTypes.Add(nal[0] & 0x1F);
            if ((nal[0] & 0x1F) != 6) continue;

            var rbsp = RemoveEmulationPrevention(nal[1..]);
            for (var i = 0; i < rbsp.Length - 1;)
            {
                var type = 0;
                while (rbsp[i] == 0xFF) { type += 255; i++; }
                type += rbsp[i++];
                var size = 0;
                while (rbsp[i] == 0xFF) { size += 255; i++; }
                size += rbsp[i++];
                seis[type] = Convert.ToHexString(rbsp, i, size);
                i += size;
            }
        }

        foreach (var (type, expected) in new[] { (137, MasteringDisplayHex), (144, ContentLightHex) })
        {
            if (!seis.TryGetValue(type, out var actual)) problems.Add($"SEI {type} is missing from the first access unit");
            else if (actual != expected) problems.Add($"SEI {type}: expected {expected}, found {actual}");
        }

        Console.WriteLine($"first access unit: {first.Size} bytes, NAL types {string.Join(' ', nalTypes)}, SEI payload types {string.Join(' ', seis.Keys)}");
        foreach (var problem in problems) Console.Error.WriteLine("HDR check failed: " + problem);
        if (problems.Count == 0) Console.WriteLine("HDR check ok: colr nclx 9/16/9 limited, mdcv, clli, SEI 137 and SEI 144 carry the expected values");
        return problems.Count == 0 ? 0 : 1;
    }

    private static byte[] RemoveEmulationPrevention(ReadOnlySpan<byte> nalPayload)
    {
        var result = new List<byte>(nalPayload.Length);
        var zeros = 0;
        foreach (var b in nalPayload)
        {
            if (zeros >= 2 && b == 3) { zeros = 0; continue; }
            result.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }

        return [.. result];
    }

    private static (int Width, int Height) ParseSize(string text)
    {
        var parts = text.Split('x');
        if (parts.Length != 2) throw new FormatException($"'{text}' is not WxH.");
        return (int.Parse(parts[0]), int.Parse(parts[1]));
    }
}
