using System.Buffers.Binary;
using System.Text;

namespace Mp4Enterprise.Engine.Fields;

/// <summary>
/// Big-endian byte reader over a box or structure payload that optionally records every value it reads.
/// Running past the end never throws: the reader latches <see cref="Failed"/> and returns zero, so a parser can
/// read a whole structure and check once. When a recorder is attached each read also emits a row carrying the
/// exact file offset (<c>baseOffset</c> + position) and length, so "one parser, optional recorder" needs no
/// second walk. Meanings are plain strings, so for hot paths compute them only when <see cref="Recording"/>.
/// </summary>
internal ref struct FieldReader
{
    private readonly ReadOnlySpan<byte> data;
    private readonly long baseOffset;
    private readonly FieldRecorder? recorder;
    private int position;

    public FieldReader(ReadOnlySpan<byte> data, long baseOffset, FieldRecorder? recorder)
    {
        this.data = data;
        this.baseOffset = baseOffset;
        this.recorder = recorder;
        position = 0;
        Failed = false;
    }

    public bool Failed { get; private set; }
    public readonly bool Recording => recorder is not null;
    public readonly int Position => position;
    public readonly int Remaining => data.Length - position;
    /// <summary>Absolute file offset of the next byte to be read.</summary>
    public readonly long Offset => baseOffset + position;
    public readonly ReadOnlySpan<byte> Rest => data[position..];
    public readonly FieldRecorder? Recorder => recorder;

    /// <summary>Looks at upcoming bytes without consuming them, so a meaning that depends on the value can be computed before the field is read. Returns 0 past the end.</summary>
    public readonly byte PeekU8(int ahead = 0) => position + ahead + 1 <= data.Length ? data[position + ahead] : (byte)0;

    public readonly ushort PeekU16(int ahead = 0) =>
        position + ahead + 2 <= data.Length ? BinaryPrimitives.ReadUInt16BigEndian(data[(position + ahead)..]) : (ushort)0;

    public readonly uint PeekU24(int ahead = 0) =>
        position + ahead + 3 <= data.Length ? (uint)(data[position + ahead] << 16 | data[position + ahead + 1] << 8 | data[position + ahead + 2]) : 0;

    public readonly uint PeekU32(int ahead = 0) =>
        position + ahead + 4 <= data.Length ? BinaryPrimitives.ReadUInt32BigEndian(data[(position + ahead)..]) : 0;

    public readonly ulong PeekU64(int ahead = 0) =>
        position + ahead + 8 <= data.Length ? BinaryPrimitives.ReadUInt64BigEndian(data[(position + ahead)..]) : 0;

    public void Enter(string id, string name, string? meaning = null) =>
        recorder?.Enter(id, name, baseOffset + position, 0, "", meaning);

    public void Leave() => recorder?.Leave();

    public byte U8(string id, string name, string? meaning = null)
    {
        if (!Take(1)) return 0;
        var value = data[position - 1];
        recorder?.Number(id, name, value, baseOffset + position - 1, 1, meaning);
        return value;
    }

    public ushort U16(string id, string name, string? meaning = null)
    {
        if (!Take(2)) return 0;
        var value = BinaryPrimitives.ReadUInt16BigEndian(data[(position - 2)..]);
        recorder?.Number(id, name, value, baseOffset + position - 2, 2, meaning);
        return value;
    }

    public uint U24(string id, string name, string? meaning = null)
    {
        if (!Take(3)) return 0;
        var at = position - 3;
        var value = (uint)(data[at] << 16 | data[at + 1] << 8 | data[at + 2]);
        recorder?.Number(id, name, value, baseOffset + at, 3, meaning);
        return value;
    }

    public uint U32(string id, string name, string? meaning = null)
    {
        if (!Take(4)) return 0;
        var value = BinaryPrimitives.ReadUInt32BigEndian(data[(position - 4)..]);
        recorder?.Number(id, name, value, baseOffset + position - 4, 4, meaning);
        return value;
    }

    public ulong U64(string id, string name, string? meaning = null)
    {
        if (!Take(8)) return 0;
        var value = BinaryPrimitives.ReadUInt64BigEndian(data[(position - 8)..]);
        recorder?.Number(id, name, value, baseOffset + position - 8, 8, meaning);
        return value;
    }

    public short S16(string id, string name, string? meaning = null)
    {
        if (!Take(2)) return 0;
        var value = BinaryPrimitives.ReadInt16BigEndian(data[(position - 2)..]);
        recorder?.Signed(id, name, value, baseOffset + position - 2, 2, meaning);
        return value;
    }

    public int S32(string id, string name, string? meaning = null)
    {
        if (!Take(4)) return 0;
        var value = BinaryPrimitives.ReadInt32BigEndian(data[(position - 4)..]);
        recorder?.Signed(id, name, value, baseOffset + position - 4, 4, meaning);
        return value;
    }

    public long S64(string id, string name, string? meaning = null)
    {
        if (!Take(8)) return 0;
        var value = BinaryPrimitives.ReadInt64BigEndian(data[(position - 8)..]);
        recorder?.Signed(id, name, value, baseOffset + position - 8, 8, meaning);
        return value;
    }

    public double F64(string id, string name, string? meaning = null)
    {
        if (!Take(8)) return 0;
        var value = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(data[(position - 8)..]));
        recorder?.Field(id, name, Fmt.Num(value, "0.######"), meaning, baseOffset + position - 8, 8);
        return value;
    }

    /// <summary>Reads a four-character code, shown as text when printable.</summary>
    public uint FourCc(string id, string name, string? meaning = null)
    {
        if (!Take(4)) return 0;
        var value = BinaryPrimitives.ReadUInt32BigEndian(data[(position - 4)..]);
        recorder?.Field(id, name, Fmt.FourCc(value), meaning, baseOffset + position - 4, 4);
        return value;
    }

    /// <summary>Reads version (1 byte) and flags (3 bytes) of a FullBox.</summary>
    public bool FullBox(out byte version, out uint flags, string? flagsMeaning = null)
    {
        version = U8("version", "Version");
        flags = U24("flags", "Flags", flagsMeaning);
        return !Failed;
    }

    /// <summary>Skips bytes, optionally recording them (for example as reserved fields).</summary>
    public void Skip(int count, string? id = null, string? name = null, string? meaning = null)
    {
        if (!Take(count)) return;
        if (id is not null && recorder is not null)
            recorder.Field(id, name ?? id, Fmt.Bytes(data.Slice(position - count, count)), meaning, baseOffset + position - count, count);
    }

    /// <summary>Reads a run of bytes; the recorded value is a short hex preview.</summary>
    public ReadOnlySpan<byte> Bytes(int count, string id, string name, string? meaning = null)
    {
        if (count < 0 || !Take(count)) return default;
        var span = data.Slice(position - count, count);
        recorder?.Field(id, name, Fmt.Bytes(span), meaning, baseOffset + position - count, count);
        return span;
    }

    /// <summary>Reads UTF-8 text of an exact length.</summary>
    public string Text(int count, string id, string name, string? meaning = null)
    {
        if (count < 0 || !Take(count)) return "";
        var text = Encoding.UTF8.GetString(data.Slice(position - count, count));
        recorder?.Field(id, name, text, meaning, baseOffset + position - count, count);
        return text;
    }

    /// <summary>
    /// Reads a fixed-size field that holds a counted string: one length byte, that many characters, zero padding (the
    /// compressor name of a visual sample entry). The whole field is consumed; the recorded value is the text.
    /// </summary>
    public string CountedText(int fieldLength, string id, string name, string? meaning = null)
    {
        if (fieldLength < 1 || !Take(fieldLength)) return "";
        var field = data.Slice(position - fieldLength, fieldLength);
        var text = field.Slice(1, Math.Min(field[0], fieldLength - 1));
        var end = text.IndexOf((byte)0);
        if (end >= 0) text = text[..end];
        var value = Encoding.UTF8.GetString(text);
        recorder?.Field(id, name, value.Length == 0 ? "(empty)" : value, meaning, baseOffset + position - fieldLength, fieldLength);
        return value;
    }

    /// <summary>Reads UTF-8 text up to a null terminator or the end of the data (the terminator is consumed when present).</summary>
    public string TextZ(string id, string name, string? meaning = null)
    {
        var start = position;
        var rest = data[position..];
        var end = rest.IndexOf((byte)0);
        var length = end < 0 ? rest.Length : end;
        var consumed = end < 0 ? length : length + 1;
        position += consumed;
        var text = Encoding.UTF8.GetString(rest[..length]);
        recorder?.Field(id, name, text, meaning, baseOffset + start, consumed);
        return text;
    }

    public void Jump(int newPosition)
    {
        if ((uint)newPosition > (uint)data.Length) Failed = true;
        else position = newPosition;
    }

    private bool Take(int count)
    {
        if (Failed || count < 0 || data.Length - position < count)
        {
            Failed = true;
            position = data.Length;
            return false;
        }
        position += count;
        return true;
    }
}
