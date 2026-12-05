using Mp4Enterprise.Engine.Bits;
using Mp4Enterprise.Engine.Fields;

namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>
/// The parameter sets a decoder would hold at one moment: up to 32 SPS and 256 PPS, each replaced when a new one with the same id arrives.
/// The stored objects are immutable after parsing, so <see cref="Clone"/> is a cheap shallow copy.
/// </summary>
internal sealed class AvcParameterSets
{
    private readonly AvcSps?[] sps = new AvcSps?[32];
    private readonly AvcPps?[] pps = new AvcPps?[256];

    public AvcSps? Sps(uint id) => id < (uint)sps.Length ? sps[id] : null;
    public AvcPps? Pps(uint id) => id < (uint)pps.Length ? pps[id] : null;

    /// <summary>The SPS the given PPS refers to.</summary>
    public AvcSps? SpsOf(AvcPps picture) => Sps(picture.SpsId);

    public int SpsCount
    {
        get
        {
            var count = 0;
            foreach (var item in sps) if (item is not null) count++;
            return count;
        }
    }

    public int PpsCount
    {
        get
        {
            var count = 0;
            foreach (var item in pps) if (item is not null) count++;
            return count;
        }
    }

    public IEnumerable<AvcSps> AllSps()
    {
        foreach (var item in sps) if (item is not null) yield return item;
    }

    public IEnumerable<AvcPps> AllPps()
    {
        foreach (var item in pps) if (item is not null) yield return item;
    }

    /// <summary>Stores a usable SPS. Returns true when it changes what was stored under that id (a new id, or different bytes).</summary>
    public bool Set(AvcSps value)
    {
        if (!value.IsUsable || value.Id >= (uint)sps.Length) return false;
        var previous = sps[value.Id];
        sps[value.Id] = value;
        return previous is null || !SameContent(previous.Raw, value.Raw);
    }

    /// <summary>Stores a usable PPS. Returns true when it changes what was stored under that id (a new id, or different bytes).</summary>
    public bool Set(AvcPps value)
    {
        if (!value.IsUsable || value.Id >= (uint)pps.Length) return false;
        var previous = pps[value.Id];
        pps[value.Id] = value;
        return previous is null || !SameContent(previous.Raw, value.Raw);
    }

    public void Clear()
    {
        Array.Clear(sps);
        Array.Clear(pps);
    }

    /// <summary>The id of a stored SPS (or PPS) that has exactly the payload of this NAL unit, so that parsing it again would change nothing; -1 when there is none.</summary>
    public int FindSame(ReadOnlySpan<byte> nal, bool isSps)
    {
        if (nal.Length < 2) return -1;
        var wanted = nal[1..].TrimEnd((byte)0);
        if (isSps)
        {
            foreach (var item in sps)
                if (item?.Raw is { Length: > 1 } raw && raw.AsSpan(1).TrimEnd((byte)0).SequenceEqual(wanted)) return (int)item.Id;
        }
        else
        {
            foreach (var item in pps)
                if (item?.Raw is { Length: > 1 } raw && raw.AsSpan(1).TrimEnd((byte)0).SequenceEqual(wanted)) return (int)item.Id;
        }
        return -1;
    }

    public AvcParameterSets Clone()
    {
        var copy = new AvcParameterSets();
        Array.Copy(sps, copy.sps, sps.Length);
        Array.Copy(pps, copy.pps, pps.Length);
        return copy;
    }

    /// <summary>Compares the payload after the NAL header byte, ignoring trailing zero bytes (stuffing does not change a parameter set).</summary>
    private static bool SameContent(byte[]? left, byte[]? right)
    {
        if (left is null || right is null) return false;
        var a = left.AsSpan(Math.Min(1, left.Length)).TrimEnd((byte)0);
        var b = right.AsSpan(Math.Min(1, right.Length)).TrimEnd((byte)0);
        return a.SequenceEqual(b);
    }
}

/// <summary>Turns a NAL unit (header byte plus escaped payload) into a parsed SPS or PPS that remembers its own bytes and file offset.</summary>
internal static class AvcParameterSetParser
{
    private const int StackBytes = 512;

    /// <param name="nal">The whole NAL unit including its header byte.</param>
    /// <param name="nalOffset">File offset of <paramref name="nal"/>[0], or -1 when unknown.</param>
    public static AvcSps ParseSps(ReadOnlySpan<byte> nal, long nalOffset, FieldRecorder? recorder = null)
    {
        var payload = nal.Length > 1 ? nal[1..] : default;
        Span<byte> rbsp = payload.Length <= StackBytes ? stackalloc byte[StackBytes] : new byte[payload.Length];
        Span<int> removals = payload.Length <= StackBytes ? stackalloc int[StackBytes / 2] : new int[recorder is null ? 0 : payload.Length / 2 + 1];
        var length = AvcNal.Unescape(payload, rbsp, removals, out var recorded);
        var sps = AvcSps.Parse(rbsp[..length], recorder, nalOffset >= 0 ? nalOffset + 1 : -1, removals[..recorded]);
        sps.Raw = nal.ToArray();
        sps.Offset = nalOffset;
        return sps;
    }

    /// <param name="sets">The parameter sets known so far; the SPS the PPS refers to supplies the scaling-list count of the PPS tail.</param>
    public static AvcPps ParsePps(ReadOnlySpan<byte> nal, long nalOffset, AvcParameterSets? sets, FieldRecorder? recorder = null)
    {
        var payload = nal.Length > 1 ? nal[1..] : default;
        Span<byte> rbsp = payload.Length <= StackBytes ? stackalloc byte[StackBytes] : new byte[payload.Length];
        Span<int> removals = payload.Length <= StackBytes ? stackalloc int[StackBytes / 2] : new int[recorder is null ? 0 : payload.Length / 2 + 1];
        var length = AvcNal.Unescape(payload, rbsp, removals, out var recorded);

        AvcSps? sps = null;
        if (sets is not null)
        {
            var peek = new BitReader(rbsp[..length]);
            peek.ReadUe();
            var spsId = peek.ReadUe();
            if (!peek.Failed) sps = sets.Sps(spsId);
        }

        var pps = AvcPps.Parse(rbsp[..length], sps, recorder, nalOffset >= 0 ? nalOffset + 1 : -1, removals[..recorded]);
        pps.Raw = nal.ToArray();
        pps.Offset = nalOffset;
        return pps;
    }
}
