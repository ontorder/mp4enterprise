using Mp4Enterprise.Engine.Formats.IsoBmff;

namespace Mp4Enterprise.Engine.Tests;

public sealed class BoxEnumeratorTests
{
    private static byte[] Box(string type, byte[] payload)
    {
        var data = new byte[8 + payload.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(data, (uint)data.Length);
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(data, 4);
        payload.CopyTo(data, 8);
        return data;
    }

    [Fact]
    public void WalksSiblingBoxesAndExposesPayloads()
    {
        var data = Box("free", [1, 2, 3]).Concat(Box("skip", [])).Concat(Box("wide", [9])).ToArray();
        var types = new List<string>();
        var payloads = new List<int>();
        var offsets = new List<int>();
        var walker = new BoxEnumerator(data);
        foreach (var box in walker)
        {
            types.Add(box.Type);
            payloads.Add(box.Payload.Length);
            offsets.Add(box.Offset);
        }
        Assert.Equal(["free", "skip", "wide"], types);
        Assert.Equal([3, 0, 1], payloads);
        Assert.Equal([0, 11, 19], offsets);
    }

    [Fact]
    public void ReturnsTruncatedBoxesWithThePresentBytesAndStopsOnMalformedHeaders()
    {
        var truncated = Box("free", new byte[20]).Take(15).ToArray();
        var walker = new BoxEnumerator(truncated);
        Assert.True(walker.MoveNext());
        Assert.True(walker.Current.Truncated);
        Assert.Equal(7, walker.Current.Payload.Length);
        Assert.Equal(28, walker.Current.DeclaredSize);
        Assert.False(walker.MoveNext());
        Assert.False(walker.Malformed);

        byte[] tooSmall = [0, 0, 0, 4, (byte)'f', (byte)'r', (byte)'e', (byte)'e'];
        var bad = new BoxEnumerator(tooSmall);
        Assert.False(bad.MoveNext());
        Assert.True(bad.Malformed);

        var stray = new BoxEnumerator(new byte[5]);
        Assert.False(stray.MoveNext());
        Assert.True(stray.Malformed);
    }

    [Fact]
    public void HandlesSizeZeroLargeSizeAndUuidHeaders()
    {
        var toEnd = Box("mdat", [1, 2, 3, 4]);
        toEnd[3] = 0;
        var walker = new BoxEnumerator(toEnd);
        Assert.True(walker.MoveNext());
        Assert.Equal(4, walker.Current.Payload.Length);

        var large = new byte[16 + 3];
        large[3] = 1;
        "free"u8.CopyTo(large.AsSpan(4));
        large[15] = 19;
        var largeWalker = new BoxEnumerator(large);
        Assert.True(largeWalker.MoveNext());
        Assert.Equal(16, largeWalker.Current.HeaderSize);
        Assert.Equal(3, largeWalker.Current.Payload.Length);

        var uuid = new byte[8 + 16 + 2];
        uuid[3] = (byte)uuid.Length;
        "uuid"u8.CopyTo(uuid.AsSpan(4));
        for (var i = 0; i < 16; i++) uuid[8 + i] = (byte)(0xA0 + i);
        var uuidWalker = new BoxEnumerator(uuid);
        Assert.True(uuidWalker.MoveNext());
        Assert.Equal(24, uuidWalker.Current.HeaderSize);
        Assert.Equal(16, uuidWalker.Current.UserType.Length);
        Assert.Equal(2, uuidWalker.Current.Payload.Length);
    }
}
