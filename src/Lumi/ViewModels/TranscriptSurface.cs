using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Slot = Lumi.ViewModels.TranscriptDocument.Slot;

namespace Lumi.ViewModels;

/// <summary>Connects one window's index to the shared builder and storage, never to another window's measurements.</summary>
internal sealed class TranscriptSurface : IDisposable
{
    private ObservableCollection<TranscriptTurn> _turns;
    private int _historyGeneration;
    private readonly Dictionary<Slot, TranscriptTurn> _bySlot = [];
    private readonly Dictionary<TranscriptTurn, Slot> _byTurn = [];
    private readonly Dictionary<TranscriptTurn, Action> _hidden = [];
    private readonly Dictionary<ObservableCollection<TranscriptItem>, TranscriptTurn> _live = [];
    private readonly Action _changing;
    private readonly Action<TranscriptTurn> _moved;
    public TranscriptDocument Document { get; private set; } = new();
    public TranscriptHistory History { get; }

    public TranscriptSurface(ChatViewModel vm, Action changing, Action<TranscriptTurn> moved)
    {
        _turns = vm.TranscriptTurns;
        History = vm.TranscriptHistory;
        _changing = changing;
        _moved = moved;
        Reset();
        _turns.CollectionChanged += OnCollectionChanged;
        History.ExchangeChanged += OnExchangeChanged;
    }

    public void Dispose()
    {
        _turns.CollectionChanged -= OnCollectionChanged;
        History.ExchangeChanged -= OnExchangeChanged;
        StopWatchingLiveItems();
        foreach (var unsubscribe in _hidden.Values) unsubscribe();
        _hidden.Clear();
    }

    public TranscriptTurn this[Slot slot] => _bySlot[slot];
    public TranscriptDocument.Row? Locate(TranscriptTurn turn)
        => _byTurn.TryGetValue(turn, out var slot) ? Document.Locate(slot) : null;

    public TranscriptTarget? Address(TranscriptDocument.Row row)
        => row.Slot is { } slot ? new(this[slot])
            : History.FindSegment(row.Range.StartSeq) is { } segment ? new(segment) : null;

    public int? IndexOf(TranscriptTarget target)
        => target.Turn is { } turn ? Locate(turn)?.Index
            : target.Segment is { } segment && History.Contains(segment)
                ? Document.FindExchange(segment.StartSeq)?.Index : null;

    private void StopWatchingLiveItems()
    {
        foreach (var items in _live.Keys) items.CollectionChanged -= OnLiveItemsChanged;
        _live.Clear();
    }

    private void OnLiveItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        static bool HasMark(System.Collections.IList? items) => items?[0] is UserMessageItem or CompanionBubbleItem
            or InteractionReceiptItem or QuestionItem or InputRequestItem or ApprovalItem or TurnSummaryItem;
        if (e.Action != NotifyCollectionChangedAction.Reset && !HasMark(e.NewItems) && !HasMark(e.OldItems)) return;
        if (sender is not ObservableCollection<TranscriptItem> source || !_live.TryGetValue(source, out var turn)) return;
        Document.SetLandmarks(_byTurn[turn], TranscriptRailMarks.Kinds(turn));
        _changing();
    }

    private void Reset()
    {
        StopWatchingLiveItems();
        foreach (var unsubscribe in _hidden.Values) unsubscribe();
        _hidden.Clear();
        _bySlot.Clear();
        _byTurn.Clear();
        Document = new();
        _historyGeneration = History.Generation;
        if (History.Segments.Count > 0)
        {
            var bands = History.Segments.Select(static s => new TranscriptSummary(s.Range, s.Estimate, TranscriptRailMarks.Kinds(s))).ToArray();
            Document.ReplaceHistory(bands[0].Range.StartSeq, bands[^1].Range.EndSeq, bands);
            foreach (var segment in History.Segments)
                if (segment.IsHydrated) Hydrate(segment);
        }
        SetTail();
    }

    // A job status refresh can rebuild the live collection without replacing the
    // stored outline. Its measured rows, controls and anchor still belong here.
    internal bool TryReplaceTail(ObservableCollection<TranscriptTurn> turns)
    {
        if (!History.HasHistory || _historyGeneration != History.Generation) return false;
        _changing();
        _turns.CollectionChanged -= OnCollectionChanged;
        foreach (var turn in _live.Values.ToArray()) Forget(turn);
        _turns = turns;
        SetTail();
        _turns.CollectionChanged += OnCollectionChanged;
        return true;
    }

    private void SetTail()
    {
        var tail = _turns.Where(static t => t.HistorySegment is null).ToArray();
        Document.SpliceTail(0, Document.LiveCount, tail.Select(TranscriptEstimates.Turn).ToArray());
        Register(Document.Count - tail.Length, tail);
    }

    private void Register(int first, IReadOnlyList<TranscriptTurn> turns)
    {
        for (var i = 0; i < turns.Count; i++)
        {
            var row = Document.At(first + i);
            var turn = turns[i];
            _bySlot.Add(row.Slot!, turn);
            _byTurn.Add(turn, row.Slot!);
            if (!row.Range.IsStored)
            {
                _live.Add(turn.Items, turn);
                turn.Items.CollectionChanged += OnLiveItemsChanged;
            }
            if (row.Height == 0) WatchHidden(turn);
        }
    }

    private void StopWatching(TranscriptTurn turn)
    {
        if (_live.Remove(turn.Items)) turn.Items.CollectionChanged -= OnLiveItemsChanged;
    }

    private void Forget(TranscriptTurn turn)
    {
        StopWatching(turn);
        if (_hidden.Remove(turn, out var unsubscribe)) unsubscribe();
        if (_byTurn.Remove(turn, out var slot)) _bySlot.Remove(slot);
    }

    // A hidden typing bubble has no viewport intersection, so no view can report when it becomes visible.
    internal void WatchHidden(TranscriptTurn turn)
    {
        if (_hidden.ContainsKey(turn)) return;
        var items = turn.Items.ToArray();
        foreach (var item in items) item.PropertyChanged += Changed;
        turn.Items.CollectionChanged += Recheck;
        _hidden.Add(turn, () =>
        {
            foreach (var item in items) item.PropertyChanged -= Changed;
            turn.Items.CollectionChanged -= Recheck;
        });

        void Changed(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(TranscriptItem.IsItemVisible)) Recheck(sender, e);
        }

        void Recheck(object? sender, EventArgs e)
        {
            if (!_hidden.Remove(turn, out var unsubscribe)) return;
            unsubscribe();
            var height = TranscriptEstimates.Turn(turn).Height;
            if (height == default) WatchHidden(turn);
            else
            {
                _changing();
                Document.Reestimate(_byTurn[turn], height);
            }
        }
    }

    private void Hydrate(TranscriptHistorySegment segment)
    {
        var turns = segment.Turns!;
        Document.Hydrate(segment.Range, turns.Select(TranscriptEstimates.Turn).ToArray());
        Register(Document.FindExchange(segment.StartSeq)!.Value.Index, turns);
    }

    private void OnExchangeChanged(TranscriptHistorySegment segment, TranscriptHistory.Mutation change)
    {
        _changing();
        switch (change)
        {
            case TranscriptHistory.Mutation.Roll:
                Document.Roll(segment.Range, segment.Turns!.Count);
                foreach (var turn in segment.Turns) StopWatching(turn);
                break;
            case TranscriptHistory.Mutation.Hydrate:
                Hydrate(segment);
                break;
            case TranscriptHistory.Mutation.Evict:
                foreach (var turn in segment.Turns!) Forget(turn);
                Document.Evict(segment.Range, TranscriptRailMarks.Kinds(segment));
                break;
            case TranscriptHistory.Mutation.Remove:
                if (segment.Turns is { } removed)
                    foreach (var turn in removed) Forget(turn);
                Document.ReplaceHistory(segment.StartSeq, segment.EndSeq, []);
                break;
        }
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Storage publishes one atomic range change, not each individual insert/remove in its built prefix.
        if ((e.OldItems?[0] ?? e.NewItems?[0]) is TranscriptTurn { HistorySegment: not null }) return;
        _changing();
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            Reset();
            return;
        }

        var remove = e.OldItems?.Count ?? 0;
        var add = e.NewItems?.Count ?? 0;
        var prefix = _turns.Count - (Document.LiveCount - remove + add);
        if (e.Action == NotifyCollectionChangedAction.Move)
        {
            Document.MoveLiveTurn(e.OldStartingIndex - prefix, e.NewStartingIndex - prefix);
            _moved(_turns[e.NewStartingIndex]);
            return;
        }
        if (e.OldItems is not null)
        {
            foreach (TranscriptTurn turn in e.OldItems) Forget(turn);
            Document.SpliceTail(e.OldStartingIndex - prefix, remove, []);
        }
        if (add == 0) return;
        var index = e.NewStartingIndex - prefix;
        var added = e.NewItems!.Cast<TranscriptTurn>().ToArray();
        Document.SpliceTail(index, 0, added.Select(TranscriptEstimates.Turn).ToArray());
        Register(Document.Count - Document.LiveCount + index, added);
    }
}
