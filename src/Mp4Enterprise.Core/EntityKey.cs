using System.Globalization;

namespace Mp4Enterprise.Core;

public enum EntityKind : byte { File, Box, Track, Second, Chunk, Sample, Gap, Finding, Gop }

/// <summary>
/// Stable address of anything the tool can point at. One grammar serves findings, view rows, locate and details;
/// clients treat the text form as opaque and never compose it. Tracks are addressed by their 1-based position
/// in the movie header (not by track_ID, which broken files repeat or zero); samples and chunks use the
/// 1-based ISO/IEC 14496-12 numbering; seconds are whole seconds of decode time starting at 0; a group of
/// pictures is the 1-based run of samples that starts at a sync sample. Seconds and groups are list structure,
/// not objects of the file.
/// </summary>
public readonly record struct EntityKey(EntityKind Kind, long A = 0, long B = 0)
{
    public static EntityKey File => default;
    public static EntityKey Box(long index) => new(EntityKind.Box, index);
    public static EntityKey Track(int ordinal) => new(EntityKind.Track, ordinal);
    public static EntityKey Second(int track, long second) => new(EntityKind.Second, track, second);
    public static EntityKey Chunk(int track, long chunk) => new(EntityKind.Chunk, track, chunk);
    public static EntityKey Sample(int track, long sample) => new(EntityKind.Sample, track, sample);
    public static EntityKey Gap(long offset) => new(EntityKind.Gap, offset);
    public static EntityKey FindingRow(long index) => new(EntityKind.Finding, index);
    public static EntityKey Gop(int track, long group) => new(EntityKind.Gop, track, group);

    /// <summary>1-based track ordinal for keys that live inside a track; 0 otherwise.</summary>
    public int TrackOrdinal => Kind is EntityKind.Track or EntityKind.Second or EntityKind.Chunk or EntityKind.Sample or EntityKind.Gop
        && A is >= 1 and <= int.MaxValue ? (int)A : 0;

    public override string ToString() => Kind switch
    {
        EntityKind.File => "file",
        EntityKind.Box => $"box:{A.ToString(CultureInfo.InvariantCulture)}",
        EntityKind.Track => $"trk:{A.ToString(CultureInfo.InvariantCulture)}",
        EntityKind.Second => $"sec:{A.ToString(CultureInfo.InvariantCulture)}:{B.ToString(CultureInfo.InvariantCulture)}",
        EntityKind.Chunk => $"chk:{A.ToString(CultureInfo.InvariantCulture)}:{B.ToString(CultureInfo.InvariantCulture)}",
        EntityKind.Sample => $"smp:{A.ToString(CultureInfo.InvariantCulture)}:{B.ToString(CultureInfo.InvariantCulture)}",
        EntityKind.Gap => $"gap:{A.ToString(CultureInfo.InvariantCulture)}",
        EntityKind.Finding => $"fnd:{A.ToString(CultureInfo.InvariantCulture)}",
        EntityKind.Gop => $"gop:{A.ToString(CultureInfo.InvariantCulture)}:{B.ToString(CultureInfo.InvariantCulture)}",
        _ => "file"
    };

    /// <summary>Accepts only the canonical text produced by <see cref="ToString"/>.</summary>
    public static bool TryParse(string? text, out EntityKey key)
    {
        key = default;
        if (string.IsNullOrEmpty(text) || text.Length > 64) return false;
        if (text == "file") return true;
        var parts = text.Split(':');
        if (parts.Length is < 2 or > 3) return false;
        var numbers = new long[parts.Length - 1];
        for (var i = 1; i < parts.Length; i++)
            if (!long.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i - 1])) return false;
        var kind = parts[0] switch
        {
            "box" => EntityKind.Box,
            "trk" => EntityKind.Track,
            "sec" => EntityKind.Second,
            "chk" => EntityKind.Chunk,
            "smp" => EntityKind.Sample,
            "gap" => EntityKind.Gap,
            "fnd" => EntityKind.Finding,
            "gop" => EntityKind.Gop,
            _ => (EntityKind?)null
        };
        if (kind is null) return false;
        var arity = kind is EntityKind.Second or EntityKind.Chunk or EntityKind.Sample or EntityKind.Gop ? 2 : 1;
        if (numbers.Length != arity) return false;
        var candidate = new EntityKey(kind.Value, numbers[0], arity == 2 ? numbers[1] : 0);
        if (candidate.ToString() != text) return false;
        key = candidate;
        return true;
    }
}
