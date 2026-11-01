using System.Numerics;

namespace Mp4Enterprise.Engine.Bits;

/// <summary>
/// MSB-first bit reader over caller-owned bytes. For H.264/H.265 the caller passes an RBSP that is already
/// free of emulation-prevention bytes. Reading past the end never throws: the reader latches
/// <see cref="Failed"/> and returns zero, so a parser can read a whole structure and check once.
/// </summary>
internal ref struct BitReader
{
    private readonly ReadOnlySpan<byte> data;
    private long position;

    public BitReader(ReadOnlySpan<byte> data)
    {
        this.data = data;
        position = 0;
        Failed = false;
    }

    public bool Failed { get; private set; }
    public readonly long BitPosition => position;
    public readonly long BitLength => (long)data.Length * 8;
    public readonly long BitsRemaining => Math.Max(0, BitLength - position);
    public readonly bool IsByteAligned => (position & 7) == 0;

    public bool ReadBit()
    {
        if (position >= BitLength)
        {
            Failed = true;
            return false;
        }
        var bit = (data[(int)(position >> 3)] >> (7 - (int)(position & 7))) & 1;
        position++;
        return bit != 0;
    }

    /// <summary>Reads 0..32 bits as an unsigned value.</summary>
    public uint ReadBits(int count)
    {
        if ((uint)count > 32) throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return 0;
        if (position + count > BitLength)
        {
            Failed = true;
            position = BitLength;
            return 0;
        }
        ulong value = 0;
        var remaining = count;
        while (remaining > 0)
        {
            var bitOffset = (int)(position & 7);
            var available = 8 - bitOffset;
            var take = Math.Min(available, remaining);
            var chunk = (data[(int)(position >> 3)] >> (available - take)) & ((1 << take) - 1);
            value = (value << take) | (uint)chunk;
            position += take;
            remaining -= take;
        }
        return (uint)value;
    }

    public void Skip(long bits)
    {
        if (bits < 0) throw new ArgumentOutOfRangeException(nameof(bits));
        if (position + bits > BitLength)
        {
            Failed = true;
            position = BitLength;
            return;
        }
        position += bits;
    }

    public void AlignToByte()
    {
        if (!IsByteAligned) Skip(8 - (position & 7));
    }

    /// <summary>Unsigned Exp-Golomb ue(v); values above 2^32-2 are malformed and latch failure.</summary>
    public uint ReadUe()
    {
        var zeros = 0;
        while (true)
        {
            var bit = ReadBit();
            if (Failed) return 0;
            if (bit) break;
            if (++zeros > 31)
            {
                Failed = true;
                return 0;
            }
        }
        if (zeros == 0) return 0;
        var suffix = ReadBits(zeros);
        return Failed ? 0 : (uint)((1UL << zeros) - 1 + suffix);
    }

    /// <summary>Signed Exp-Golomb se(v).</summary>
    public int ReadSe()
    {
        var k = ReadUe();
        if (Failed) return 0;
        return (k & 1) == 1 ? (int)((k + 1L) >> 1) : -(int)(k >> 1);
    }

    public void SkipUe() => ReadUe();

    /// <summary>
    /// H.264 7.2 more_rbsp_data(): true while data remains before the rbsp_stop_one_bit.
    /// Trailing zero bytes (cabac_zero_words) are ignored.
    /// </summary>
    public readonly bool MoreRbspData()
    {
        if (Failed) return false;
        var last = data.Length - 1;
        while (last >= 0 && data[last] == 0) last--;
        if (last < 0) return false;
        var stopBit = (long)last * 8 + 7 - BitOperations.TrailingZeroCount((uint)data[last]);
        return position < stopBit;
    }
}
