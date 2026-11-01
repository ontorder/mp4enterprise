using System.Buffers.Binary;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Formats.IsoBmff;

/// <summary>One child box located inside a byte span (a parent's payload or a sample-entry tail).</summary>
internal readonly ref struct BoxSpan
{
    public BoxSpan(uint typeCode, int offset, int headerSize, long declaredSize, ReadOnlySpan<byte> payload,
        bool truncated, ReadOnlySpan<byte> userType)
    {
        TypeCode = typeCode;
        Offset = offset;
        HeaderSize = headerSize;
        DeclaredSize = declaredSize;
        Payload = payload;
        Truncated = truncated;
        UserType = userType;
    }

    public uint TypeCode { get; }
    public string Type => Fmt.FourCc(TypeCode);
    /// <summary>Position of the box header within the span being enumerated.</summary>
    public int Offset { get; }
    public int HeaderSize { get; }
    /// <summary>Size declared in the header (size 0 resolved to "to the end of the span").</summary>
    public long DeclaredSize { get; }
    public int PayloadOffset => Offset + HeaderSize;
    /// <summary>The payload bytes that are actually present (shorter than declared when <see cref="Truncated"/>).</summary>
    public ReadOnlySpan<byte> Payload { get; }
    /// <summary>The declared size runs past the end of the span.</summary>
    public bool Truncated { get; }
    /// <summary>Extended type of a uuid box (16 bytes), otherwise empty.</summary>
    public ReadOnlySpan<byte> UserType { get; }
    public bool Is(string fourCc) => Type == fourCc;
}

/// <summary>
/// Walks the child boxes of a byte span without allocating. A malformed header (size below 8, or not enough
/// bytes for the header itself) stops the walk and sets <see cref="Malformed"/>; a box that merely runs past the
/// end of the span is returned as <see cref="BoxSpan.Truncated"/> with the bytes that are present.
/// Usable directly in <c>foreach</c>.
/// </summary>
internal ref struct BoxEnumerator
{
    private readonly ReadOnlySpan<byte> data;
    private int position;
    private BoxSpan current;

    public BoxEnumerator(ReadOnlySpan<byte> data)
    {
        this.data = data;
        position = 0;
        current = default;
        Malformed = false;
    }

    public bool Malformed { get; private set; }
    /// <summary>Position just past the last box returned.</summary>
    public readonly int Position => position;
    public readonly BoxSpan Current => current;
    public readonly BoxEnumerator GetEnumerator() => this;

    public bool MoveNext()
    {
        if (Malformed || position >= data.Length) return false;
        var remaining = data.Length - position;
        if (remaining < 8)
        {
            Malformed = true;
            return false;
        }
        var size32 = BinaryPrimitives.ReadUInt32BigEndian(data[position..]);
        var type = BinaryPrimitives.ReadUInt32BigEndian(data[(position + 4)..]);
        var header = 8;
        long size = size32;
        if (size32 == 1)
        {
            if (remaining < 16)
            {
                Malformed = true;
                return false;
            }
            size = unchecked((long)BinaryPrimitives.ReadUInt64BigEndian(data[(position + 8)..]));
            header = 16;
        }
        else if (size32 == 0) size = remaining;
        var userType = ReadOnlySpan<byte>.Empty;
        if (type == 0x75756964)
        {
            if (remaining < header + 16)
            {
                Malformed = true;
                return false;
            }
            userType = data.Slice(position + header, 16);
            header += 16;
        }
        if (size < header)
        {
            Malformed = true;
            return false;
        }
        var truncated = size > remaining;
        var available = truncated ? remaining : (int)size;
        current = new BoxSpan(type, position, header, size, data.Slice(position + header, available - header), truncated, userType);
        position += available;
        return true;
    }
}
