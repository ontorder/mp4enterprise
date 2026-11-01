using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Assessment;
using Mp4Enterprise.Engine.Features.OpenMedia;

namespace Mp4Enterprise.Engine.Navigation;

/// <summary>
/// The worst severity of the findings that concern each box. <see cref="Own"/> counts findings about the box itself,
/// <see cref="Inside"/> also those about anything beneath it, so a collapsed container can still show that something
/// inside is wrong. A finding about a track marks that track's <c>trak</c> box. The marks come from the findings that
/// were kept as individual examples; the per-rule counts stay exact elsewhere, but which box an occurrence beyond the
/// example limit belonged to is not recorded.
/// </summary>
internal sealed class BoxMarks
{
    private readonly sbyte[] own;
    private readonly sbyte[] inside;

    private BoxMarks(sbyte[] own, sbyte[] inside)
    {
        this.own = own;
        this.inside = inside;
    }

    public static BoxMarks Build(MediaSnapshot snapshot)
    {
        var tree = snapshot.Tree;
        var own = new sbyte[tree.Count];
        var inside = new sbyte[tree.Count];
        Array.Fill(own, (sbyte)-1);
        Array.Fill(inside, (sbyte)-1);

        foreach (var finding in snapshot.Listed)
        {
            var box = BoxOf(snapshot, finding.Subject);
            if (box >= 0) own[box] = Math.Max(own[box], (sbyte)finding.Severity);
        }
        for (var i = 0; i < own.Length; i++)
        {
            if (own[i] < 0) continue;
            for (var j = i; ; )
            {
                inside[j] = Math.Max(inside[j], own[i]);
                var parent = tree[j].ParentIndex;
                if (parent < 0 || parent >= j) break;
                j = parent;
            }
        }
        return new BoxMarks(own, inside);
    }

    public Severity? Own(int box) => Mark(own, box);
    public Severity? Inside(int box) => Mark(inside, box);

    private static Severity? Mark(sbyte[] marks, int box) => box >= 0 && box < marks.Length && marks[box] >= 0 ? (Severity)marks[box] : null;

    private static int BoxOf(MediaSnapshot snapshot, EntityKey subject)
    {
        if (subject.Kind == EntityKind.Box) return subject.A >= 0 && subject.A < snapshot.Tree.Count ? (int)subject.A : -1;
        if (subject.Kind == EntityKind.Track) return snapshot.TrackAt((int)Math.Clamp(subject.A, 0, int.MaxValue))?.TrakBoxIndex ?? -1;
        return -1;
    }
}
