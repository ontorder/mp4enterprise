using System.Text;
using Mp4Enterprise.Engine.Bits;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>
/// MSB-first reader over an RBSP (emulation-prevention bytes already removed) that records one row per syntax
/// element when a <see cref="FieldRecorder"/> is attached. The map of removed emulation-prevention bytes lets every row
/// carry the exact file offset of the raw bytes it came from. Without a recorder it is a thin, allocation-free wrapper
/// over <see cref="BitReader"/> and no meaning string is ever built.
/// </summary>
internal ref struct AvcBits
{
    private BitReader reader;
    private readonly FieldRecorder? recorder;
    private readonly long baseOffset;
    private readonly ReadOnlySpan<int> removals;

    /// <param name="rbsp">The unescaped payload to read.</param>
    /// <param name="recorder">Optional row recorder.</param>
    /// <param name="baseOffset">File offset of the first raw byte that produced <paramref name="rbsp"/>[0], or -1 when unknown.</param>
    /// <param name="removals">For every removed emulation-prevention byte, the index of the RBSP byte that followed it (ascending).</param>
    public AvcBits(ReadOnlySpan<byte> rbsp, FieldRecorder? recorder = null, long baseOffset = -1, ReadOnlySpan<int> removals = default)
    {
        reader = new BitReader(rbsp);
        this.recorder = recorder;
        this.baseOffset = baseOffset;
        this.removals = removals;
    }

    public readonly bool Recording => recorder is not null;
    public readonly FieldRecorder? Recorder => recorder;
    public bool Failed => reader.Failed;
    public long BitPosition => reader.BitPosition;
    public long BitsRemaining => reader.BitsRemaining;
    public bool MoreRbspData() => reader.MoreRbspData();

    public void Enter(string id, string name, string? meaning = null) => recorder?.Enter(id, name, meaning: meaning);
    public void Leave() => recorder?.Leave();
    public void Note(string text) => recorder?.Note(text);

    public uint U(int count, string id, string name, Func<long, string?>? meaning = null)
    {
        var start = reader.BitPosition;
        var value = reader.ReadBits(count);
        if (recorder is not null && count > 0 && !reader.Failed)
            Record(id, name, Fmt.Dec((long)value), start, count, meaning?.Invoke(value));
        return value;
    }

    public bool Flag(string id, string name, Func<long, string?>? meaning = null)
    {
        var start = reader.BitPosition;
        var value = reader.ReadBit();
        if (recorder is not null && !reader.Failed)
            Record(id, name, value ? "1" : "0", start, 1, meaning?.Invoke(value ? 1 : 0));
        return value;
    }

    public uint Ue(string id, string name, Func<long, string?>? meaning = null)
    {
        var start = reader.BitPosition;
        var value = reader.ReadUe();
        if (recorder is not null && !reader.Failed)
            Record(id, name, Fmt.Dec((long)value), start, (int)(reader.BitPosition - start), meaning?.Invoke(value));
        return value;
    }

    public int Se(string id, string name, Func<long, string?>? meaning = null)
    {
        var start = reader.BitPosition;
        var value = reader.ReadSe();
        if (recorder is not null && !reader.Failed)
            Record(id, name, Fmt.Dec((long)value), start, (int)(reader.BitPosition - start), meaning?.Invoke(value));
        return value;
    }

    /// <summary>Reads without recording (for elements whose rows would be noise, for example every weight of a table).</summary>
    public uint Bits(int count) => reader.ReadBits(count);
    public bool Bit() => reader.ReadBit();
    public uint UeQuiet() => reader.ReadUe();
    public int SeQuiet() => reader.ReadSe();

    public void Skip(long bits) => reader.Skip(Math.Max(0, bits));

    /// <summary>Records one row covering the bits consumed since <paramref name="startBit"/> (a compound element such as a scaling list).</summary>
    public void RecordSince(long startBit, string id, string name, string raw, string? meaning = null)
    {
        var length = (int)Math.Min(int.MaxValue, reader.BitPosition - startBit);
        if (recorder is not null && length > 0 && !reader.Failed) Record(id, name, raw, startBit, length, meaning);
    }

    /// <summary>Reads <paramref name="count"/> whole bytes as text (Latin-1, so every byte value is representable).</summary>
    public string Text(int count, string id, string name)
    {
        var start = reader.BitPosition;
        if (count < 0 || (long)count * 8 > reader.BitsRemaining)
        {
            reader.Skip(reader.BitsRemaining + 1);
            return "";
        }
        var builder = new StringBuilder(count);
        for (var i = 0; i < count; i++)
        {
            var b = (byte)reader.ReadBits(8);
            builder.Append(b is >= 0x20 and < 0x7F ? (char)b : b == 0 ? '\0' : '?');
        }
        var text = builder.ToString();
        if (recorder is not null && count > 0 && !reader.Failed)
            Record(id, name, text.TrimEnd('\0'), start, count * 8, null);
        return text;
    }

    private void Record(string id, string name, string raw, long startBit, int bitLength, string? meaning)
    {
        long offset = -1;
        var length = 0;
        if (baseOffset >= 0)
        {
            offset = RawByte(startBit >> 3);
            length = (int)Math.Max(1, RawByte((startBit + bitLength - 1) >> 3) - offset + 1);
        }
        recorder!.Field(id, name, raw, meaning, offset, length, (int)(startBit & 7), bitLength);
    }

    private long RawByte(long rbspIndex)
    {
        var skipped = 0;
        foreach (var removal in removals)
        {
            if (removal > rbspIndex) break;
            skipped++;
        }
        return baseOffset + rbspIndex + skipped;
    }
}
