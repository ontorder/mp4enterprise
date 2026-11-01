using Mp4Enterprise.Core;
using Mp4Enterprise.Engine.Features.OpenMedia;

namespace Mp4Enterprise.Engine.Navigation;

/// <summary>
/// The file as a timeline: tracks, then runs of samples, then the samples themselves. The runs are whole seconds of decode
/// time (<c>sec</c> keys) or groups of pictures (<c>gop</c> keys); neither exists in the file, they only give a list of
/// hundreds of thousands of samples a structure that can be navigated. A track in which every sample is a sync sample
/// (audio, intra-only video) has no groups of pictures, so in that view its samples hang directly under the track.
/// Nothing is stored per sample: a node is addressed by arithmetic over the track's <see cref="SampleGroups"/>.
/// </summary>
internal sealed class TimelineOutlineSource : IOutlineSource
{
    private readonly SampleGroups[] groups;
    private readonly EntityKind groupKind;

    public TimelineOutlineSource(MediaSnapshot snapshot, bool byGop)
    {
        groupKind = byGop ? EntityKind.Gop : EntityKind.Second;
        groups = new SampleGroups[snapshot.Movie.Tracks.Count];
        for (var i = 0; i < groups.Length; i++)
        {
            var statistics = snapshot.StatisticsOf(i + 1);
            groups[i] = statistics is null ? SampleGroups.Empty : byGop ? statistics.Gops : statistics.Seconds;
        }
    }

    public long RootCount => 1;

    public EntityKey RootAt(long index) => index == 0 ? EntityKey.File : throw new ArgumentOutOfRangeException(nameof(index));

    public long ChildCount(EntityKey node)
    {
        if (node.Kind == EntityKind.File) return groups.Length;
        if (!TryGroups(node, out var track)) return 0;
        if (node.Kind == EntityKind.Track) return track.IsFlat ? track.SampleCount : track.Count;
        if (node.Kind != groupKind) return 0;
        var run = track.IndexOfLabel(node.B);
        return run < 0 ? 0 : track.SamplesIn(run);
    }

    public EntityKey ChildAt(EntityKey parent, long index)
    {
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        if (parent.Kind == EntityKind.File)
            return index < groups.Length ? EntityKey.Track((int)index + 1) : throw new ArgumentOutOfRangeException(nameof(index));
        if (!TryGroups(parent, out var track)) throw new ArgumentException("Not a node of this view.", nameof(parent));

        var ordinal = (int)parent.A;
        if (parent.Kind == EntityKind.Track)
        {
            if (track.IsFlat) return index < track.SampleCount ? EntityKey.Sample(ordinal, index + 1) : throw new ArgumentOutOfRangeException(nameof(index));
            return index < track.Count ? new EntityKey(groupKind, ordinal, track.Label((int)index)) : throw new ArgumentOutOfRangeException(nameof(index));
        }
        if (parent.Kind == groupKind)
        {
            var run = track.IndexOfLabel(parent.B);
            if (run >= 0 && index < track.SamplesIn(run)) return EntityKey.Sample(ordinal, track.First(run) + index + 1);
        }
        throw new ArgumentOutOfRangeException(nameof(index));
    }

    public bool TryGetParent(EntityKey node, out EntityKey parent, out long indexInParent)
    {
        parent = default;
        indexInParent = 0;
        if (node.Kind == EntityKind.Track)
        {
            if (node.A < 1 || node.A > groups.Length) return false;
            parent = EntityKey.File;
            indexInParent = node.A - 1;
            return true;
        }
        if (node.Kind != groupKind && node.Kind != EntityKind.Sample) return false;
        if (!TryGroups(node, out var track)) return false;

        var ordinal = (int)node.A;
        if (node.Kind == groupKind)
        {
            var run = track.IndexOfLabel(node.B);
            if (run < 0) return false;
            parent = EntityKey.Track(ordinal);
            indexInParent = run;
            return true;
        }

        if (node.B < 1 || node.B > track.SampleCount) return false;
        var sample = (int)(node.B - 1);
        if (track.IsFlat)
        {
            parent = EntityKey.Track(ordinal);
            indexInParent = sample;
            return true;
        }
        var containing = track.GroupOf(sample);
        if (containing < 0) return false;
        parent = new EntityKey(groupKind, ordinal, track.Label(containing));
        indexInParent = sample - track.First(containing);
        return true;
    }

    public bool TryGetRootIndex(EntityKey node, out long index)
    {
        index = 0;
        return node.Kind == EntityKind.File;
    }

    /// <summary>The runs of the track a key lives in; false for a key that names no track of this movie.</summary>
    private bool TryGroups(EntityKey node, out SampleGroups track)
    {
        track = SampleGroups.Empty;
        if (node.Kind is not (EntityKind.Track or EntityKind.Second or EntityKind.Gop or EntityKind.Sample)) return false;
        if (node.A < 1 || node.A > groups.Length) return false;
        track = groups[node.A - 1];
        return true;
    }
}
