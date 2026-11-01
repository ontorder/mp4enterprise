using System.Buffers.Binary;
using Mp4Enterprise.Engine.Fields;
using Mp4Enterprise.Engine.Formats.IsoBmff;

namespace Mp4Enterprise.Engine.Details;

/// <summary>
/// The stsd box and the sample entries inside it (avc1, mp4a, ...). A sample entry starts with a fixed part whose layout
/// depends on the kind of media (visual, audio, anything else) and is followed by child boxes (avcC, esds, colr, pasp ...)
/// that are listed so that each can be selected on its own. QuickTime sound descriptions of versions 1 and 2 carry extra
/// fields that ISO files do not have; the layout is chosen the same way the scan chooses it.
/// </summary>
internal sealed class SampleEntryDescriber : IBoxDescriber
{
    private const int HeadBytes = 80;

    public bool TryDescribe(BoxFieldRequest request)
    {
        if (request.Node.TypeCode == Fcc.Stsd)
        {
            DescribeStsd(request);
            return true;
        }
        if (request.ParentType != Fcc.Stsd) return false;
        DescribeEntry(request);
        return true;
    }

    private static void DescribeStsd(BoxFieldRequest request)
    {
        var node = request.Node;
        var recorder = request.Recorder;
        recorder.Section("Fields");
        var r = new FieldReader(request.Prefix(8), node.PayloadOffset, recorder);
        r.Enter("stsd", "Sample description");
        r.U8("version", "Version", "must be 0");
        r.U24("flags", "Flags", "no flags are defined");
        var declared = r.U32("entry_count", "Entry count", "the number of sample entries: one per codec configuration the track uses");
        if (r.Failed)
        {
            recorder.Note("The box is shorter than the 8 bytes its fields need.");
            return;
        }

        var found = request.Snapshot.Tree.ChildCount(node.Index);
        recorder.Note(found == declared
            ? "The entries follow as child boxes; select one to see its fields."
            : $"The box declares {Fmt.Dec(declared)} entries but holds {Fmt.Dec(found)} child box(es); select one to see its fields.");
        recorder.Section("Sample entries");
        ContainerDescriber.RecordChildren(request);
    }

    private static void DescribeEntry(BoxFieldRequest request)
    {
        var node = request.Node;
        var recorder = request.Recorder;
        var kind = SampleEntryKinds.Of(node.TypeCode);
        if (kind == SampleEntryKind.Unknown && request.Track is { } track)
            kind = SampleEntryKinds.OfHandler(track.Handler?.HandlerCode ?? 0);

        recorder.Section("Fields");
        var head = request.Prefix(HeadBytes);
        var r = new FieldReader(head, node.PayloadOffset, recorder);
        var needed = 0;
        switch (kind)
        {
            case SampleEntryKind.Visual:
                needed = SampleEntryKinds.VisualPrefix;
                Visual(ref r);
                break;
            case SampleEntryKind.Audio:
                needed = Audio(ref r, head, node.PayloadSize);
                break;
            default:
                needed = 8;
                Generic(ref r, node.Type);
                break;
        }
        if (r.Failed)
            recorder.Note($"The entry holds {Fmt.Dec(node.PayloadSize)} payload byte(s); its fixed fields need {Fmt.Dec(needed)}, so the rest cannot be shown.");

        if (request.Snapshot.Tree.ChildCount(node.Index) > 0)
        {
            recorder.Section("Child boxes");
            ContainerDescriber.RecordChildren(request);
        }
    }

    private static void Visual(ref FieldReader r)
    {
        r.Enter("visual_sample_entry", "Visual sample entry");
        r.Skip(6, "reserved", "Reserved", "must be 0");
        r.U16("data_reference_index", "Data reference index", DataReference(r.PeekU16()));
        r.U16("pre_defined", "Pre-defined", r.PeekU16() == 0 ? "must be 0" : "not 0: QuickTime stores the version of the video description here");
        r.U16("reserved2", "Reserved", r.PeekU16() == 0 ? "must be 0" : "not 0: QuickTime stores a revision level here");
        r.Skip(12, "pre_defined2", "Pre-defined", "must be 0 (QuickTime stores a vendor code and quality values here)");
        r.U16("width", "Width", "the coded width in pixels; the track header gives the display size");
        r.U16("height", "Height", "the coded height in pixels");
        r.U32("horizresolution", "Horizontal resolution", Fmt.Fixed16_16(r.PeekU32()) + " pixels per inch (16.16 fixed point; 72 is the usual value and nothing depends on it)");
        r.U32("vertresolution", "Vertical resolution", Fmt.Fixed16_16(r.PeekU32()) + " pixels per inch (16.16 fixed point)");
        r.U32("reserved3", "Reserved", r.PeekU32() == 0 ? "must be 0" : "not 0: QuickTime stores a data size here");
        r.U16("frame_count", "Frame count", r.PeekU16() == 1 ? "one frame per sample, as required" : "must be 1");
        r.CountedText(32, "compressorname", "Compressor name", "free text, at most 31 characters; encoders often put their own name here");
        r.U16("depth", "Depth", DepthMeaning(r.PeekU16()));
        r.S16("pre_defined3", "Pre-defined", r.Recording && r.PeekU16() == 0xFFFF ? "-1: no colour table, as required" : "must be -1 (QuickTime: colour table ID)");
        r.Leave();
    }

    /// <summary>Records the fixed part of an audio entry and returns how many bytes that part needs.</summary>
    private static int Audio(ref FieldReader r, ReadOnlySpan<byte> head, long payloadSize)
    {
        var prefix = SampleEntryKinds.AudioPrefix(head, payloadSize);
        var version = head.Length >= 10 ? BinaryPrimitives.ReadUInt16BigEndian(head[8..]) : 0;
        r.Enter("audio_sample_entry", "Audio sample entry");
        r.Skip(6, "reserved", "Reserved", "must be 0");
        r.U16("data_reference_index", "Data reference index", DataReference(r.PeekU16()));
        r.U16("version", "Version", version switch
        {
            0 => "0: the common layout of ISO files and QuickTime",
            1 => prefix == 44 ? "1: QuickTime sound description with four extra fields" : "1: ISO audio sample entry version 1 (the extra information is in child boxes)",
            2 => "2: QuickTime sound description with 64-bit float sample rate",
            _ => "not a defined version"
        });

        if (version == 2 && prefix == 64)
        {
            r.U16("revision", "Revision level", "QuickTime; 0");
            r.U32("vendor", "Vendor", null);
            r.U16("always3", "Always 3", "QuickTime constant: 3");
            r.U16("always16", "Always 16", "QuickTime constant: 16");
            r.S16("alwaysminus2", "Always -2", "QuickTime constant: -2");
            r.U16("always0", "Always 0", "QuickTime constant: 0");
            r.U32("always65536", "Always 65536", "QuickTime constant: 65536");
            r.U32("sizeofstructonly", "Size of the structure", "bytes of this description without its child boxes");
            r.F64("audio_sample_rate", "Sample rate", "samples per second, stored as a 64-bit float");
            r.U32("channelcount", "Channel count", null);
            r.U32("always7f000000", "Always 0x7F000000", "QuickTime constant");
            r.U32("constbitsperchannel", "Bits per channel", "0 when the format has no fixed bit depth");
            r.U32("formatspecificflags", "Format-specific flags", null);
            r.U32("constbytesperaudiopacket", "Bytes per packet", "0 when packets vary in size");
            r.U32("constlpcmframesperaudiopacket", "Frames per packet", "0 when packets vary in length");
            r.Leave();
            return 64;
        }

        r.U16("revision", "Revision level", r.PeekU16() == 0 ? "0 (reserved in ISO files)" : "QuickTime revision level");
        r.U32("vendor", "Vendor", r.PeekU32() == 0 ? "0 (reserved in ISO files)" : "QuickTime vendor code " + Fmt.FourCc(r.PeekU32()));
        r.U16("channelcount", "Channel count", ChannelMeaning(r.PeekU16()));
        r.U16("samplesize", "Sample size", "bits per uncompressed sample; compressed formats such as AAC conventionally write 16");
        r.U16("pre_defined", "Pre-defined", r.PeekU16() == 0 ? "0 (QuickTime: compression ID, 0 for none)" : "QuickTime compression ID");
        r.U16("reserved2", "Reserved", r.PeekU16() == 0 ? "0 (QuickTime: packet size)" : "QuickTime packet size");
        r.U32("samplerate", "Sample rate", Fmt.Fixed16_16(r.PeekU32()) + " Hz (16.16 fixed point; the codec configuration is authoritative for AAC)");
        if (prefix == 44)
        {
            r.U32("samples_per_packet", "Samples per packet", "QuickTime sound description version 1");
            r.U32("bytes_per_packet", "Bytes per packet", "QuickTime sound description version 1");
            r.U32("bytes_per_frame", "Bytes per frame", "QuickTime sound description version 1");
            r.U32("bytes_per_sample", "Bytes per sample", "QuickTime sound description version 1");
        }
        r.Leave();
        return prefix;
    }

    private static void Generic(ref FieldReader r, string type)
    {
        r.Enter("sample_entry", "Sample entry");
        r.Skip(6, "reserved", "Reserved", "must be 0");
        r.U16("data_reference_index", "Data reference index", DataReference(r.PeekU16()));
        r.Recorder?.Note($"The fields that follow depend on the format ({type}); this tool does not decode them.");
        r.Leave();
    }

    private static string DataReference(ushort index) =>
        index == 0 ? "0 is not valid: 1 is the first entry of the data reference box (dref)" : $"entry {Fmt.Dec(index)} of the data reference box (dref); 1 means the samples are in this file";

    private static string DepthMeaning(ushort depth) => depth switch
    {
        0x18 => "24: colour without transparency",
        0x20 => "32: colour with transparency",
        > 32 and <= 64 => $"{Fmt.Dec(depth)}: QuickTime greyscale of {Fmt.Dec(depth - 32)} bits",
        _ => $"{Fmt.Dec(depth)} bits per pixel (0x18 is the usual value)"
    };

    private static string ChannelMeaning(ushort channels) => channels switch
    {
        0 => "0: no channel count; the codec configuration says",
        1 => "mono",
        2 => "stereo",
        6 => "6 channels (5.1)",
        8 => "8 channels (7.1)",
        _ => Fmt.Dec(channels) + " channels"
    };
}
