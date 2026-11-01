namespace Mp4Enterprise.FixtureTool;

/// <summary>Reads an ADTS stream (as written by <c>ffmpeg -f adts</c>) into raw AAC access units.</summary>
internal static class Adts
{
    public sealed record AdtsStream(int ObjectType, int SamplingFrequencyIndex, int Channels, List<byte[]> Frames);

    public static AdtsStream Parse(byte[] data)
    {
        var frames = new List<byte[]>();
        var position = 0;
        int objectType = -1, frequencyIndex = -1, channels = -1;
        while (position + 7 <= data.Length)
        {
            if (data[position] != 0xFF || (data[position + 1] & 0xF0) != 0xF0) throw new InvalidDataException($"No ADTS sync word at offset {position}.");
            var headerSize = (data[position + 1] & 1) != 0 ? 7 : 9;
            var o = ((data[position + 2] >> 6) & 3) + 1;
            var f = (data[position + 2] >> 2) & 0xF;
            var c = ((data[position + 2] & 1) << 2) | (data[position + 3] >> 6);
            var length = ((data[position + 3] & 3) << 11) | (data[position + 4] << 3) | (data[position + 5] >> 5);
            if ((data[position + 6] & 3) != 0) throw new InvalidDataException("ADTS frames with several raw data blocks are not supported.");
            if (length < headerSize || position + length > data.Length) throw new InvalidDataException($"Bad ADTS frame length {length} at offset {position}.");
            if (objectType < 0) (objectType, frequencyIndex, channels) = (o, f, c);
            else if ((o, f, c) != (objectType, frequencyIndex, channels)) throw new InvalidDataException("The ADTS stream changes its configuration.");
            frames.Add(data[(position + headerSize)..(position + length)]);
            position += length;
        }

        if (position != data.Length || frames.Count == 0) throw new InvalidDataException("The ADTS stream is empty or has trailing bytes.");
        return new AdtsStream(objectType, frequencyIndex, channels, frames);
    }
}
