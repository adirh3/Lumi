using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Lumi.ViewModels;

public sealed class TranscriptTurn : ObservableObject
{
    public ObservableCollection<TranscriptItem> Items { get; } = [];
    public string StableId { get; }

    public TranscriptTurn(string stableId)
    {
        StableId = stableId;
    }

    private bool _isReplacedByEdit;

    /// <summary>
    /// True while an earlier message is being edited and sending the edit would replace this turn: the
    /// transcript shows it faded back.
    /// </summary>
    public bool IsReplacedByEdit
    {
        get => _isReplacedByEdit;
        set => SetProperty(ref _isReplacedByEdit, value);
    }

    /// <summary>When the message that started this turn's work was sent; "Worked for" counts from here.</summary>
    internal DateTimeOffset? RequestedAt { get; set; }

    /// <summary>The stored exchange this turn renders, when the transcript history owns it.</summary>
    internal TranscriptHistorySegment? HistorySegment { get; set; }

    // Turn controls showing the turn inside their realized viewport band: two windows can show the
    // same surface, and so the same turn.
    private int _viewportHosts;

    /// <summary>True while a control shows the turn inside the realized viewport band.</summary>
    internal bool IsViewportActive => _viewportHosts > 0;

    internal void EnterViewport() => _viewportHosts++;
    internal void LeaveViewport() => _viewportHosts--;

    /// <summary>
    /// True once the run that produced the turn has ended and its work is folded. New work in the turn
    /// clears it, so the end of the next run folds the turn again.
    /// </summary>
    internal bool IsSettled { get; set; }

    /// <summary>The turn's items in order, including those folded into a history row.</summary>
    internal IEnumerable<TranscriptItem> EnumerateItems()
    {
        foreach (var item in Items)
        {
            yield return item;
            if (item is TurnSummaryItem summary)
            {
                foreach (var inner in summary.InnerItems)
                    yield return inner;
            }
        }
    }

    /// <summary>Opens the history row that folds <paramref name="item"/>. Returns false when it was not folded.</summary>
    internal bool RevealFoldedItem(TranscriptItem item)
    {
        // A job's wake keeps its instructions and output folded; search opens them to show its hit.
        if (item is JobWakeItem { IsExpanded: false } wake && Items.Contains(wake))
        {
            wake.IsExpanded = true;
            return true;
        }

        foreach (var summary in Items.OfType<TurnSummaryItem>())
        {
            if (!summary.InnerItems.Contains(item))
                continue;

            summary.IsExpanded = true;
            return true;
        }

        return false;
    }

    public int IndexOf(TranscriptItem item) => Items.IndexOf(item);

    public bool Remove(TranscriptItem item) => Items.Remove(item);
}
