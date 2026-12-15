namespace Lumi.ViewModels;

internal static class TranscriptLayoutMetrics
{
    public const double TurnSpacing = 8d;
    public const double MinimumEstimatedTurnHeight = 72d;
    public const double ReferenceColumnWidth = 900d;
}

/// <summary>Half-open SQLite exchange. The default range denotes the live tail.</summary>
internal readonly record struct TranscriptRange(long StartSeq, long EndSeq)
{
    public bool IsStored => StartSeq < EndSeq;
}

/// <summary>Fixed chrome and the extra height of wrapping text at the reference column width.</summary>
internal readonly record struct TranscriptHeight(double Fixed, double Wrapping = 0)
{
    public static TranscriptHeight operator +(TranscriptHeight a, TranscriptHeight b)
        => new(a.Fixed + b.Fixed, a.Wrapping + b.Wrapping);

    public double AtReferenceWidth => Fixed + Wrapping;
    public TranscriptHeight Scale(double factor) => new(Fixed * factor, Wrapping * factor);

    public void Validate()
    {
        if (Fixed < 0 || Wrapping < 0 || !double.IsFinite(Fixed + Wrapping))
            throw new ArgumentOutOfRangeException(nameof(TranscriptHeight));
    }
}

[Flags]
internal enum TranscriptLandmark : byte { None = 0, User = 1, Receipt = 2, Card = 4, All = User | Receipt | Card }

internal readonly record struct TranscriptSummary(TranscriptRange Range, TranscriptHeight Height, TranscriptLandmark Marks = default);
internal readonly record struct TranscriptTurnEstimate(string StableId, TranscriptHeight Height, TranscriptLandmark Marks = default);

/// <summary>
/// One surface's geometry. Each stored range is represented by one summary or its contiguous
/// turns; the remaining turns are live. No view models, controls or message bodies live here.
/// </summary>
internal sealed partial class TranscriptDocument
{
    // A builder id (e.g. turn:turn-model) may recur. Slot identity survives order changes and
    // promotion to history, but never resolves to a different turn or in another window.
    internal sealed class Slot(string stableId)
    {
        public string StableId { get; } = stableId;
    }

    internal readonly record struct Row(int Index, TranscriptRange Range, Slot? Slot, double Top, double Height, bool IsMeasured);

    private readonly Dictionary<Slot, Node> _slots = [];
    private double _wrapScale = 1;
    public int WidthVersion { get; private set; } = 1;
    public int Count => CountOf(_root);
    public int LiveCount { get; private set; }
    public int DetailedCount => _slots.Count;
    public double Extent => Math.Max(0, Pixels(SumOf(_root)) - Gap);

    private double Pixels(TranscriptHeight height) => height.Fixed + height.Wrapping * _wrapScale;

    // A hidden surface has no new reading width. Never walk the document to invalidate a layout:
    // a measurement remains an informed estimate until a new measurement at this width arrives.
    public void SetColumnWidth(double width)
    {
        if (!double.IsFinite(width) || width <= 0) return;
        var scale = TranscriptLayoutMetrics.ReferenceColumnWidth / Math.Max(1, width);
        if (_wrapScale == scale) return;
        _wrapScale = scale;
        WidthVersion++;
    }

    public Row At(int index)
    {
        var node = ByIndex(index, out var prefix);
        return Describe(node, index, prefix);
    }

    public Row? Locate(Slot slot) => _slots.TryGetValue(slot, out var node) ? Position(node) : null;

    /// <summary>First entry of the stored exchange containing seq, including a zero-height one.</summary>
    public Row? FindExchange(long seq)
    {
        var index = LowerBound(seq);
        if (index == Count - LiveCount) return null;
        var row = At(index);
        return row.Range.StartSeq <= seq ? row : null;
    }

    public bool Measure(Slot slot, int widthVersion, double height)
    {
        if (widthVersion != WidthVersion || !double.IsFinite(height) || height < 0 || !_slots.TryGetValue(slot, out var node))
            return false;
        node.MeasuredAt = WidthVersion;
        var previous = Pixels(node.Height);
        if (height != previous)
            SetHeight(node, node.Height.Wrapping == 0 ? new(height) : node.Height.Scale(height / previous));
        return true;
    }

    public void Reestimate(Slot slot, TranscriptHeight height)
    {
        height.Validate();
        var node = _slots[slot];
        node.MeasuredAt = 0;
        SetHeight(node, height);
    }

    /// <summary>Insert, remove or replace a run of whole exchanges, without touching the live suffix.</summary>
    public void ReplaceHistory(long from, long to, IReadOnlyList<TranscriptSummary> summaries)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(to, from);
        var next = from;
        foreach (var summary in summaries)
        {
            if (!summary.Range.IsStored || summary.Range.StartSeq < next || summary.Range.EndSeq > to)
                throw new ArgumentException("Expected ordered, disjoint exchanges inside the replacement range.", nameof(summaries));
            summary.Height.Validate();
            next = summary.Range.EndSeq;
        }
        var first = Boundary(from);
        var last = Boundary(to);
        Replace(first, last - first, Build(0, summaries.Count, i => new(summaries[i].Range, null, summaries[i].Height, summaries[i].Marks)));
    }

    private int Boundary(long seq)
    {
        var index = LowerBound(seq);
        if (index < Count - LiveCount && ByIndex(index, out _).Range.StartSeq < seq)
            throw new ArgumentException("Cannot split a stored exchange.", nameof(seq));
        return index;
    }

    public void SpliceTail(int index, int remove, IReadOnlyList<TranscriptTurnEstimate> turns)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfNegative(remove);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(remove, LiveCount - index);
        Replace(Count - LiveCount + index, remove, BuildTurns(default, turns));
        LiveCount += turns.Count - remove;
    }

    public void MoveLiveTurn(int from, int to)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(from);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(from, LiveCount);
        ArgumentOutOfRangeException.ThrowIfNegative(to);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(to, LiveCount);
        if (from == to) return;
        var prefix = Count - LiveCount;
        var (before, rest) = Split(_root, prefix + from);
        var (moved, after) = Split(rest, 1);
        var (left, right) = Split(Concat(before, after), prefix + to);
        _root = Join(left, moved!, right);
        _root.Parent = null;
    }

    private Node? BuildTurns(TranscriptRange range, IReadOnlyList<TranscriptTurnEstimate> turns, double? previousHeight = null)
    {
        var total = 0d;
        var visible = 0;
        foreach (var turn in turns)
        {
            turn.Height.Validate();
            if (turn.Height == default) continue;
            total += Pixels(turn.Height);
            visible++;
        }
        // On a return visit distribute the one retained height, excluding the invariant gaps.
        // These are still estimates, never evidence that any of the rows have been shown.
        var available = previousHeight - Math.Max(0, visible - 1) * Gap;
        var scale = available > 0 && total > 0 ? available.Value / total : 1;
        return Build(0, turns.Count, i =>
        {
            var slot = new Slot(turns[i].StableId);
            var node = new Node(range, slot, turns[i].Height.Scale(scale), turns[i].Marks);
            _slots.Add(slot, node);
            return node;
        });
    }

    public void Hydrate(TranscriptRange range, IReadOnlyList<TranscriptTurnEstimate> turns)
    {
        var index = LowerBound(range.StartSeq);
        var summary = ByIndex(index, out _);
        if (!range.IsStored || summary.Range != range || summary.Slot is not null)
            throw new InvalidOperationException("Expected a cold exchange.");
        if (turns.Count == 0)
        {
            // Hidden cues and quiet runs can build to nothing. Keep their sequence address, not a gap.
            SetHeight(summary, default);
            return;
        }
        Replace(index, 1, BuildTurns(range, turns, summary.WasExpanded ? Pixels(summary.Height) : null));
    }

    public void Evict(TranscriptRange range, TranscriptLandmark marks = default)
    {
        var index = LowerBound(range.StartSeq);
        var first = ByIndex(index, out _);
        if (!range.IsStored || first.Range != range) throw new InvalidOperationException("Unknown exchange.");
        if (first.Slot is null) return;
        var count = LowerBound(range.EndSeq) - index;
        var (before, rest) = Split(_root, index);
        var (details, after) = Split(rest, count);
        var sum = details!.Sum;
        var height = sum == default ? default : sum with { Fixed = sum.Fixed - Gap };
        var summary = new Node(range, null, height, marks) { WasExpanded = true };
        Forget(details);
        _root = Join(before, summary, after);
        _root.Parent = null;
    }

    /// <summary>Promote the first live turns as grouped by the builder. No splice or height change.</summary>
    public void Roll(TranscriptRange range, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, LiveCount);
        var first = Count - LiveCount;
        if (!range.IsStored || (first > 0 && ByIndex(first - 1, out _).Range.EndSeq > range.StartSeq))
            throw new ArgumentException("The rolled exchange must follow stored history.", nameof(range));
        if (count == 0)
            Replace(first, 0, SetChildren(new Node(range, null, default), null, null));
        else
            Promote(_root!, first, first + count, range);
        LiveCount -= count;
    }

    private void Promote(Node node, int first, int end, TranscriptRange range)
    {
        Visit();
        var left = CountOf(node.Left);
        if (first < left) Promote(node.Left!, first, Math.Min(left, end), range);
        if (first <= left && left < end) node.Range = range;
        if (end > left + 1) Promote(node.Right!, Math.Max(0, first - left - 1), end - left - 1, range);
    }
}
