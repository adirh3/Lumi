using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Threading;
using Avalonia.Utilities;
using Lumi.Mobile.ViewModels;

namespace Lumi.Mobile.Views;

/// <summary>
/// The rows of a conversation. Those of a chat being left are gone from the screen at once but taken apart only when the
/// next chat is on it, because that is the longest thing a tap on another chat does.
/// </summary>
internal sealed class TranscriptList : ItemsControl, IWeakEventSubscriber<NotifyCollectionChangedEventArgs>
{
    public static readonly StyledProperty<ObservableCollection<TranscriptTurnViewModel>?> TurnsProperty =
        AvaloniaProperty.Register<TranscriptList, ObservableCollection<TranscriptTurnViewModel>?>(nameof(Turns));

    // Longer than a chat the phone has takes to open, and than one takes to come in.
    private static readonly TimeSpan OpeningTime = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan EntranceTime = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan FrameTime = TimeSpan.FromMilliseconds(16);
    private const double ReleaseBudgetMs = 4;

    // The rows that are leaving come first, so the end of the list is always the end of the conversation.
    private readonly AvaloniaList<TranscriptTurnViewModel> _rows = [];
    private readonly DispatcherTimer _release = new(DispatcherPriority.Background);

    public TranscriptList()
    {
        ItemsSource = _rows;
        _release.Tick += (_, _) => ReleaseSome();
    }

    protected override Type StyleKeyOverride => typeof(ItemsControl);

    public ObservableCollection<TranscriptTurnViewModel>? Turns
    {
        get => GetValue(TurnsProperty);
        set => SetValue(TurnsProperty, value);
    }

    /// <summary>How many rows at the start are of the chat that was left. They are hidden, and keep the bounds they had.</summary>
    internal int LeavingRows { get; private set; }

    /// <summary>The next chat is coming in. What is left of the last one goes after that.</summary>
    internal void ReleaseAfterEntrance()
    {
        if (LeavingRows > 0)
            ReleaseAfter(EntranceTime);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != TurnsProperty)
            return;

        var (before, now) = change.GetOldAndNewValue<ObservableCollection<TranscriptTurnViewModel>?>();
        // Weakly, like every other list: a chat can outlive the page that shows it.
        if (before is not null)
            WeakEvents.CollectionChanged.Unsubscribe(before, this);
        LeaveRows();
        if (now is null)
            return;
        WeakEvents.CollectionChanged.Subscribe(now, this);
        _rows.AddRange(now);
    }

    void IWeakEventSubscriber<NotifyCollectionChangedEventArgs>.OnEvent(object? sender, WeakEvent ev, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                _rows.InsertRange(LeavingRows + e.NewStartingIndex, e.NewItems!.Cast<TranscriptTurnViewModel>());
                break;
            case NotifyCollectionChangedAction.Remove:
                _rows.RemoveRange(LeavingRows + e.OldStartingIndex, e.OldItems!.Count);
                break;
            case NotifyCollectionChangedAction.Replace:
                _rows[LeavingRows + e.NewStartingIndex] = (TranscriptTurnViewModel)e.NewItems![0]!;
                break;
            case NotifyCollectionChangedAction.Move:
                _rows.Move(LeavingRows + e.OldStartingIndex, LeavingRows + e.NewStartingIndex);
                break;
            default:
                LeaveRows();
                break;
        }
    }

    private void LeaveRows()
    {
        if (_rows.Count == LeavingRows)
            return;

        // Only one chat's rows ever wait.
        _rows.RemoveRange(0, LeavingRows);
        LeavingRows = 0;
        if (ItemsPanelRoot is not { } panel)
        {
            _rows.Clear();
            return;
        }

        LeavingRows = _rows.Count;
        foreach (var row in panel.Children)
        {
            if (row is ContentPresenter { Child: TranscriptTurnView turn })
                turn.Leave();
            row.IsVisible = false;
        }
        ReleaseAfter(OpeningTime);
    }

    private void ReleaseAfter(TimeSpan time)
    {
        _release.Stop();
        _release.Interval = time;
        _release.Start();
    }

    private void ReleaseSome()
    {
        // A little in each frame, so nothing else has to wait for all of it.
        var started = Stopwatch.GetTimestamp();
        while (LeavingRows > 0 && Stopwatch.GetElapsedTime(started).TotalMilliseconds < ReleaseBudgetMs)
            _rows.RemoveAt(--LeavingRows);
        if (LeavingRows > 0)
            _release.Interval = FrameTime;
        else
            _release.Stop();
    }
}
