using System.Diagnostics;

namespace Lumi.ViewModels;

internal sealed partial class TranscriptDocument
{
    // Positional AVL. A cold exchange occupies one position, not a collection of estimated
    // turns. Split/join changes just the paths at a splice, never renumbering the suffix.
    private sealed class Node(TranscriptRange range, Slot? slot, TranscriptHeight height, TranscriptLandmark marks = default)
    {
        public TranscriptRange Range = range;
        public readonly Slot? Slot = slot;
        public TranscriptHeight Height = height;
        public int MeasuredAt;
        public bool WasExpanded;
        public TranscriptLandmark Marks = marks;
        public TranscriptLandmark SubtreeMarks;

        public Node? Parent, Left, Right;
        public int Depth, Count, Details;
        public TranscriptHeight Sum;
    }

    private Node? _root;
    private const double Gap = TranscriptLayoutMetrics.TurnSpacing;
    private static int CountOf(Node? node) => node?.Count ?? 0;
    private static int DepthOf(Node? node) => node?.Depth ?? 0;
    private static TranscriptHeight SumOf(Node? node) => node?.Sum ?? default;
    private static TranscriptHeight Advance(TranscriptHeight height)
        => height == default ? default : height with { Fixed = height.Fixed + Gap };

    // Count actual walks and aggregate repairs, not just comparisons in the search path.
    internal long IndexVisits { get; private set; }
    [Conditional("DEBUG")]
    private void Visit() => IndexVisits++;

    private void UpdateSum(Node node)
    {
        Visit();
        node.Sum = SumOf(node.Left) + Advance(node.Height) + SumOf(node.Right);
        node.SubtreeMarks = (node.Left?.SubtreeMarks ?? default) | (node.Right?.SubtreeMarks ?? default)
            | (node.Height == default ? default : node.Marks);
    }

    private Node SetChildren(Node node, Node? left, Node? right)
    {
        node.Left = left;
        node.Right = right;
        if (left is not null) left.Parent = node;
        if (right is not null) right.Parent = node;
        node.Depth = 1 + Math.Max(DepthOf(left), DepthOf(right));
        node.Count = 1 + CountOf(left) + CountOf(right);
        node.Details = (node.Slot is null ? 0 : 1) + (left?.Details ?? 0) + (right?.Details ?? 0);
        UpdateSum(node);
        return node;
    }

    private Node RotateLeft(Node root)
    {
        var pivot = root.Right!;
        return SetChildren(pivot, SetChildren(root, root.Left, pivot.Left), pivot.Right);
    }

    private Node RotateRight(Node root)
    {
        var pivot = root.Left!;
        return SetChildren(pivot, pivot.Left, SetChildren(root, pivot.Right, root.Right));
    }

    private Node Balance(Node node)
    {
        var difference = DepthOf(node.Left) - DepthOf(node.Right);
        if (difference > 1)
        {
            var left = node.Left!;
            if (DepthOf(left.Right) > DepthOf(left.Left))
                node.Left = RotateLeft(left);
            return RotateRight(node);
        }
        if (difference < -1)
        {
            var right = node.Right!;
            if (DepthOf(right.Left) > DepthOf(right.Right))
                node.Right = RotateRight(right);
            return RotateLeft(node);
        }
        return node;
    }

    private Node Join(Node? left, Node middle, Node? right)
    {
        if (DepthOf(left) > DepthOf(right) + 1)
            return Balance(SetChildren(left!, left!.Left, Join(left.Right, middle, right)));
        if (DepthOf(right) > DepthOf(left) + 1)
            return Balance(SetChildren(right!, Join(left, middle, right!.Left), right.Right));
        return SetChildren(middle, left, right);
    }

    private (Node? Before, Node? After) Split(Node? node, int count)
    {
        if (count == 0) return (null, node);
        if (count == CountOf(node)) return (node, null);
        var leftCount = CountOf(node!.Left);
        if (count <= leftCount)
        {
            var (before, rest) = Split(node.Left, count);
            return (before, Join(rest, node, node.Right));
        }
        else
        {
            var (rest, after) = Split(node.Right, count - leftCount - 1);
            return (Join(node.Left, node, rest), after);
        }
    }

    private Node? Concat(Node? left, Node? right)
    {
        if (left is null) return right;
        if (right is null) return left;
        var (first, rest) = Split(right, 1);
        return Join(left, first!, rest);
    }

    private Node? Build(int first, int count, Func<int, Node> create)
    {
        if (count == 0) return null;
        var half = count / 2;
        return SetChildren(create(first + half), Build(first, half, create),
            Build(first + half + 1, count - half - 1, create));
    }

    private void Replace(int index, int count, Node? replacement)
    {
        var (before, rest) = Split(_root, index);
        var (removed, after) = Split(rest, count);
        Forget(removed);
        _root = Concat(Concat(before, replacement), after);
        if (_root is not null) _root.Parent = null;
    }

    private void Forget(Node? node)
    {
        if (node is not { Details: > 0 }) return;
        Visit();
        if (node.Slot is { } slot) _slots.Remove(slot);
        Forget(node.Left);
        Forget(node.Right);
    }

    private void SetHeight(Node node, TranscriptHeight height)
    {
        if (node.Height == height) return;
        node.Height = height;
        for (Node? current = node; current is not null; current = current.Parent)
            UpdateSum(current);
    }

    public void SetLandmarks(Slot slot, TranscriptLandmark marks)
    {
        if (!_slots.TryGetValue(slot, out var node) || node.Marks == marks) return;
        node.Marks = marks;
        for (Node? current = node; current is not null; current = current.Parent)
        {
            var previous = current.SubtreeMarks;
            UpdateSum(current);
            if (previous == current.SubtreeMarks) break;
        }
    }

    // Inclusive predecessor/successor. Skip whole runs of non-user work, even in a cold chat.
    public Row? FindLandmark(int start, int direction, TranscriptLandmark kinds = TranscriptLandmark.All)
    {
        return Find(_root, 0, default);

        Row? Find(Node? node, int index, TranscriptHeight prefix)
        {
            if (node is null || (node.SubtreeMarks & kinds) == 0) return null;
            Visit();
            var at = index + CountOf(node.Left);
            var top = prefix + SumOf(node.Left);
            var after = top + Advance(node.Height);
            if (direction > 0 && start < at && Find(node.Left, index, prefix) is { } previous) return previous;
            if (direction < 0 && start > at && Find(node.Right, at + 1, after) is { } next) return next;
            if ((direction > 0 ? at >= start : at <= start) && node.Height != default && (node.Marks & kinds) != 0)
                return Describe(node, at, top);
            return direction > 0 ? Find(node.Right, at + 1, after) : Find(node.Left, index, prefix);
        }
    }

    // Inside the rail's linear middle, coalesce marks covered by the preceding tick of the
    // same kind. End regions map inside the thumb at a different scale; keep those exact.
    public void GetLandmarks(double spacing, double start, double end, List<Row> rows)
    {
        rows.Clear();
        var through = double.NegativeInfinity;
        var shown = TranscriptLandmark.None;
        CollectMarks(_root, 0, default);

        void CollectMarks(Node? node, int index, TranscriptHeight prefix)
        {
            if (node is null || node.SubtreeMarks == default) return;
            Visit();
            if ((node.SubtreeMarks & ~shown) == 0 && Pixels(prefix + node.Sum) <= through) return;
            CollectMarks(node.Left, index, prefix);
            index += CountOf(node.Left);
            prefix += SumOf(node.Left);
            var after = prefix + Advance(node.Height);
            if (node.Marks != default && node.Height != default)
            {
                var top = Pixels(prefix);
                if (top >= through)
                {
                    shown = default;
                    through = top < start ? top : Math.Min(top + spacing, end);
                }
                if ((node.Marks & ~shown) != 0 || Pixels(after) > through)
                {
                    rows.Add(Describe(node, index, prefix));
                    shown |= node.Marks;
                }
            }
            CollectMarks(node.Right, index + 1, after);
        }
    }

    // Stored ranges are ordered and disjoint; all the turns in one range have the same bounds.
    // The first entry whose range hasn't ended also gives the insertion point before the live tail.
    private int LowerBound(long seq)
    {
        var index = 0;
        var node = _root;
        while (node is not null)
        {
            Visit();
            if (node.Range.IsStored && node.Range.EndSeq <= seq)
            {
                index += CountOf(node.Left) + 1;
                node = node.Right;
            }
            else node = node.Left;
        }
        return index;
    }

    private Node ByIndex(int index, out TranscriptHeight prefix)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
        prefix = default;
        var node = _root!;
        while (true)
        {
            Visit();
            var leftCount = CountOf(node.Left);
            if (index < leftCount)
            {
                node = node.Left!;
                continue;
            }
            prefix += SumOf(node.Left);
            if (index == leftCount) return node;
            prefix += Advance(node.Height);
            index -= leftCount + 1;
            node = node.Right!;
        }
    }

    private Row Position(Node node)
    {
        var index = CountOf(node.Left);
        var prefix = SumOf(node.Left);
        for (var child = node; child.Parent is { } parent; child = parent)
        {
            Visit();
            if (child != parent.Right) continue;
            index += CountOf(parent.Left) + 1;
            prefix += SumOf(parent.Left) + Advance(parent.Height);
        }
        return Describe(node, index, prefix);
    }

    private Row Describe(Node node, int index, TranscriptHeight prefix) =>
        new(index, node.Range, node.Slot, Pixels(prefix), Pixels(node.Height), node.MeasuredAt == WidthVersion);

    /// <summary>First band whose bottom is beyond y. A gap belongs to the next band.</summary>
    public Row? AtOffset(double y)
    {
        if (!double.IsFinite(y) || y >= Extent || Extent == 0) return null;
        y = Math.Max(0, y);
        var node = _root;
        var index = 0;
        TranscriptHeight prefix = default;
        while (node is not null)
        {
            Visit();
            var afterLeft = prefix + SumOf(node.Left);
            if (Pixels(afterLeft) - Gap > y)
            {
                node = node.Left;
                continue;
            }
            index += CountOf(node.Left);
            prefix = afterLeft + Advance(node.Height);
            if (Pixels(prefix) - Gap > y) return Describe(node, index, afterLeft);
            index++;
            node = node.Right;
        }
        return null;
    }

    /// <summary>Only intersecting bands, in order. The caller reuses the buffer across frames.</summary>
    public void GetVisible(double offset, double height, List<Row> rows)
    {
        rows.Clear();
        if (!double.IsFinite(offset) || !double.IsFinite(height) || height <= 0) return;
        Collect(_root, 0, default, offset, offset + height, rows);
    }

    private void Collect(Node? node, int index, TranscriptHeight prefix, double start, double end, List<Row> rows)
    {
        if (node is null || node.Sum == default) return;
        Visit();
        if (Pixels(prefix) >= end || Pixels(prefix + node.Sum) - Gap <= start) return;
        Collect(node.Left, index, prefix, start, end, rows);
        index += CountOf(node.Left);
        prefix += SumOf(node.Left);
        var after = prefix + Advance(node.Height);
        if (node.Height != default && Pixels(prefix) < end && Pixels(after) - Gap > start)
            rows.Add(Describe(node, index, prefix));
        Collect(node.Right, index + 1, after, start, end, rows);
    }
}
