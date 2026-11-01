namespace Mp4Enterprise.FixtureTool;

/// <summary>Minimal Annex B reader for the single-slice-per-picture x264 streams the fixture jobs produce.</summary>
internal static class AnnexB
{
    internal sealed class AccessUnit
    {
        public List<byte[]> Nals { get; } = [];
        public bool HasVcl => Nals.Any(n => (n[0] & 0x1F) is 1 or 5);
        public bool IsSync => Nals.Any(n => (n[0] & 0x1F) == 5);

        /// <summary>The sample as stored in an avc1 track: every NAL unit with a 4-byte length prefix.</summary>
        public byte[] ToSample()
        {
            var sample = new byte[Nals.Sum(n => 4 + n.Length)];
            var at = 0;
            foreach (var nal in Nals)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(sample.AsSpan(at), (uint)nal.Length);
                nal.CopyTo(sample, at + 4);
                at += 4 + nal.Length;
            }

            return sample;
        }
    }

    public static List<byte[]> SplitNalUnits(byte[] stream)
    {
        var nals = new List<byte[]>();
        var start = -1;
        var i = 0;
        while (i + 3 <= stream.Length)
        {
            if (stream[i] == 0 && stream[i + 1] == 0 && stream[i + 2] == 1)
            {
                if (start >= 0) Add(nals, stream, start, i);
                start = i + 3;
                i += 3;
            }
            else
            {
                i++;
            }
        }

        if (start >= 0) Add(nals, stream, start, stream.Length);
        return nals;
    }

    /// <summary>Splits a stream into access units. SPS/PPS (they belong in avcC) and AUD NAL units are dropped from the units; the first SPS and PPS are returned.</summary>
    public static (byte[] Sps, byte[] Pps, List<AccessUnit> Units) Parse(byte[] stream)
    {
        byte[]? sps = null;
        byte[]? pps = null;
        var units = new List<AccessUnit>();
        AccessUnit? current = null;
        foreach (var nal in SplitNalUnits(stream))
        {
            var type = nal[0] & 0x1F;
            switch (type)
            {
                case 7:
                    sps ??= nal;
                    break;
                case 8:
                    pps ??= nal;
                    break;
                case 9:
                    break;
                case 1 or 5:
                    // first_mb_in_slice == 0 is the single bit '1' right after the NAL header.
                    var firstSlice = nal.Length > 1 && (nal[1] & 0x80) != 0;
                    if (current is null || (firstSlice && current.HasVcl))
                    {
                        current = new AccessUnit();
                        units.Add(current);
                    }

                    current.Nals.Add(nal);
                    break;
                case 6:
                    if (current is null || current.HasVcl)
                    {
                        current = new AccessUnit();
                        units.Add(current);
                    }

                    current.Nals.Add(nal);
                    break;
                default:
                    throw new InvalidDataException($"Unexpected NAL unit type {type} in the Annex B stream.");
            }
        }

        if (sps is null || pps is null) throw new InvalidDataException("The Annex B stream has no SPS/PPS.");
        if (units.Count == 0 || !units[0].IsSync) throw new InvalidDataException("The Annex B stream does not start with an IDR picture.");
        return (sps, pps, units);
    }

    private static void Add(List<byte[]> nals, byte[] stream, int from, int to)
    {
        // Zero bytes before a start code are trailing_zero_8bits or the leading zero of a 4-byte start code; an RBSP never ends in 0x00.
        while (to > from && stream[to - 1] == 0) to--;
        if (to > from) nals.Add(stream[from..to]);
    }
}
