namespace Lumi.ViewModels;

internal sealed partial class TranscriptDocument
{
    internal readonly record struct Anchor(double Offset, Row? Target, Row? Neighbor, int Ordinal, double WithinExchange);

    /// <summary>
    /// Capture before a batch of geometry changes, using the clipped visible rows, not overscan.
    /// Even an accurately measured turn may have no content on screen any more.
    /// </summary>
    public Anchor Capture(double offset, IReadOnlyList<Row> visible, Func<Slot, bool> showsContent)
    {
        if (visible.Count == 0) return new(offset, null, null, 0, 0);
        var chosen = 0;
        Row? neighbor = null;
        var found = false;
        for (var i = 0; i < visible.Count; i++)
        {
            var row = visible[i];
            if (!row.IsMeasured || row.Slot is not { } slot || !showsContent(slot)) continue;
            if (found)
            {
                neighbor = row;
                break;
            }
            chosen = i;
            found = true;
        }
        var target = visible[chosen];
        if (neighbor is null && chosen + 1 < visible.Count) neighbor = visible[chosen + 1];
        var first = target.Range.IsStored ? FindExchange(target.Range.StartSeq) ?? target : target;
        return new(offset, target, neighbor, target.Index - first.Index, target.Top - first.Top);
    }

    /// <summary>
    /// Apply the change of the turn's top, never the change of its bottom. A turn crossing
    /// the top edge can therefore expand downwards. This calculation knows nothing of follow intent.
    /// </summary>
    public double Restore(Anchor anchor, double viewportHeight)
    {
        var height = double.IsFinite(viewportHeight) ? Math.Max(0, viewportHeight) : 0;
        return Math.Clamp(RestoreOffset(anchor), 0, Math.Max(0, Extent - height));
    }

    // A host with floating chrome clips against the padded extent instead.
    internal double RestoreOffset(Anchor anchor)
    {
        var offset = anchor.Offset;
        if (anchor.Target is { } target)
        {
            var top = Resolve(target, anchor.Ordinal);
            if (top.HasValue)
                offset += top.Value - target.Top;
            else if (anchor.Neighbor is { Slot: { } other } neighbor && Locate(other) is { Height: > 0 } next)
                offset += next.Top - neighbor.Top;
            else if (target.Range.IsStored && FindExchange(target.Range.StartSeq) is { } first && first.Range == target.Range)
                offset += first.Top + anchor.WithinExchange - target.Top;
        }
        return offset;
    }

    private double? Resolve(Row target, int ordinal)
    {
        if (target.Slot is { } slot && Locate(slot) is { Height: > 0 } current) return current.Top;
        if (!target.Range.IsStored || FindExchange(target.Range.StartSeq) is not { } first || first.Range != target.Range)
            return null;
        if (target.Slot is null) return first.Top;
        // An exchange may have been evicted and built again in the same batch. A repeated
        // builder id in a different exchange (or elsewhere in this one) is not the same turn.
        if (first.Index + ordinal >= Count) return null;
        var rebuilt = At(first.Index + ordinal);
        return rebuilt.Range == target.Range && rebuilt.Height > 0 && rebuilt.Slot?.StableId == target.Slot.StableId
            ? rebuilt.Top : null;
    }
}
