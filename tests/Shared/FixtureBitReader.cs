namespace Mp4Enterprise.TestSupport;

/// <summary>MSB-first bit reader with Exp-Golomb codes, for the handful of bitstream structures the fixture tests inspect (SPS, AudioSpecificConfig). Throws <see cref="InvalidDataException"/> past the end.</summary>
internal sealed class FixtureBitReader(byte[] data)
{
    private int position;

    public int BitsRead => position;

    public uint Bits(int count)
    {
        uint value = 0;
        for (var i = 0; i < count; i++)
        {
            if (position >= data.Length * 8) throw new InvalidDataException("The bitstream ended inside a field.");
            value = value << 1 | (uint)(data[position >> 3] >> (7 - (position & 7)) & 1);
            position++;
        }

        return value;
    }

    /// <summary>Unsigned Exp-Golomb code, ue(v).</summary>
    public uint Ue()
    {
        var zeros = 0;
        while (Bits(1) == 0)
        {
            if (++zeros > 31) throw new InvalidDataException("Exp-Golomb code longer than 32 bits.");
        }

        return (1u << zeros) - 1 + (zeros == 0 ? 0 : Bits(zeros));
    }

    /// <summary>Signed Exp-Golomb code, se(v).</summary>
    public int Se()
    {
        var k = Ue();
        return (k & 1) == 1 ? (int)((k + 1) >> 1) : -(int)(k >> 1);
    }
}
