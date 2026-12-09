using System.Collections.Specialized;
using System.Collections.ObjectModel;
#if DEBUG || LUMI_MOBILE_SMOOTHNESS
using System.Diagnostics;
#endif
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.ViewModels;
using StrataTheme.Animation;

namespace Lumi.Mobile.Views;

/// <summary>
/// Keeps a stable height for offscreen turns and defers their heavy content until it is near
/// the viewport. Built turns stay attached but hidden so returning does not reapply their styles.
/// </summary>
/// <remarks>
/// Turns about to be seen are built at once. Turns further out are prepared ahead of the viewport,
/// one per frame and nearest first (see <see cref="ChatDetailView.RequestRealization"/>), so a
/// fling meets built turns instead of building several in one frame. Content is hidden well past
/// the band it is built in, and released when its bounded transcript page leaves the tree.
/// </remarks>
internal sealed class TranscriptTurnView : Decorator
{
    // In viewport heights beyond each edge of the viewport.
    private const double EntranceBand = 0.5;
    private const double RealizeBand = 1;
    private const double RetainBand = 1.5;

    private TranscriptTurnViewModel? _turn;
    private ItemsControl? _items;
    private ScrollViewer? _scroll;
    private ChatDetailView? _chat;
    private ItemsControl? _transcript;
    private Rect _viewport;
    private double _reservedHeight;
    private bool _attached;
    private bool _updateQueued;
    private bool _itemsDirty;
    private bool _registeredAnchor;
    private int _version;
    private Action? _updateAction;

    internal bool IsRealized => _items?.IsVisible == true;

    /// <summary>
    /// This turn belongs to a chat kept for reopening while another one is shown. Its viewport is the visible
    /// chat's, so it neither builds, hides nor anchors anything until its chat is shown again.
    /// </summary>
    internal bool IsInHiddenTranscript => _transcript is { IsVisible: false };
#if DEBUG || LUMI_MOBILE_SMOOTHNESS
    internal static event Action<TranscriptTurnView, string, double>? PresentationMeasured;
#endif

    internal bool IsReadyForEntrance =>
        !_updateQueued && (!IsNearViewport || _turn?.DisplayItems.Count == 0
            || (IsRealized && IsMeasureValid && IsArrangeValid));

    private bool HasViewport =>
        _viewport.Width > 0 && _viewport.Height > 0 && double.IsFinite(_viewport.Height);

    private bool IsNearViewport => IsWithin(EntranceBand);

    /// <summary>How far this turn is from the viewport, for building the nearest turns first.</summary>
    internal double ViewportDistance
    {
        get
        {
            if (!HasViewport)
                return double.MaxValue;
            var bounds = new Rect(Bounds.Size);
            return bounds.Bottom < _viewport.Top ? _viewport.Top - bounds.Bottom
                : bounds.Top > _viewport.Bottom ? bounds.Top - _viewport.Bottom
                : 0;
        }
    }

    public TranscriptTurnView()
    {
        EffectiveViewportChanged += (_, e) =>
        {
            _viewport = e.EffectiveViewport;
            OnGeometryChanged();
        };
        SizeChanged += (_, _) => OnGeometryChanged();
    }

    private void OnGeometryChanged()
    {
        if (!_attached || IsInHiddenTranscript)
            return;

        var chat = _chat;
        if (chat?.IsAwaitingChatEntrance == true || _itemsDirty || IsWithin(0) != _registeredAnchor)
        {
            QueueUpdate();
            return;
        }

        // Fast path during scrolling: already-realized turns inside the retention band and offscreen turns
        // well outside the realization band need no dispatcher post or collection synchronization.
        if (IsRealized)
        {
            if (chat?.ShouldDeferTranscriptRealization == true || !IsWithin(RetainBand))
                QueueUpdate();
            return;
        }

        if (IsWithin(RealizeBand))
            QueueUpdate();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        _version++;
        _updateAction = null;
        _updateQueued = false;
        _itemsDirty = false;
        _chat?.CancelRealization(this);
        if (_attached && _turn is not null)
            _turn.DisplayItems.CollectionChanged -= OnItemsChanged;
        Child = null;
        _items = null;
        _turn = DataContext as TranscriptTurnViewModel;
        _reservedHeight = EstimateHeight(_turn);
        if (_attached && _turn is not null)
            _turn.DisplayItems.CollectionChanged += OnItemsChanged;
        base.OnDataContextChanged(e);
        InvalidateMeasure();
        QueueUpdate();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        _scroll = this.FindAncestorOfType<ScrollViewer>();
        _chat = this.FindAncestorOfType<ChatDetailView>();
        _transcript = this.FindAncestorOfType<ItemsControl>();
        if (_turn is not null)
            _turn.DisplayItems.CollectionChanged += OnItemsChanged;
        QueueUpdate();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _version++;
        _updateAction = null;
        _updateQueued = false;
        _itemsDirty = false;
        _chat?.CancelRealization(this);
        _chat = null;
        if (_turn is not null)
            _turn.DisplayItems.CollectionChanged -= OnItemsChanged;
        SetAnchor(false);
        _scroll = null;
        _transcript = null;
        Child = null;
        _items = null;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// Its chat is being hidden to show another: stop anchoring the shared scroll and leave the build queue.
    /// The built content stays, so showing the chat again needs no rebuild.
    /// </summary>
    internal void SuspendHidden()
    {
        _chat?.CancelRealization(this);
        SetAnchor(false);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!IsRealized)
            return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : 0, _reservedHeight);

#if DEBUG || LUMI_MOBILE_SMOOTHNESS
        var started = PresentationMeasured is null ? 0 : Stopwatch.GetTimestamp();
#endif
        var measured = base.MeasureOverride(availableSize);
        _reservedHeight = measured.Height;
#if DEBUG || LUMI_MOBILE_SMOOTHNESS
        if (started != 0)
            PresentationMeasured?.Invoke(this, "measure", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
#endif
        return measured;
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _itemsDirty = true;
        if (IsRealized)
            QueueUpdate();
    }

    internal void QueueUpdate()
    {
        if (!_attached || _updateQueued || IsInHiddenTranscript)
            return;
        _updateQueued = true;
        if (_updateAction is null)
        {
            var version = _version;
            _updateAction = () => ApplyQueuedUpdate(version);
        }
        Dispatcher.UIThread.Post(_updateAction, HasPendingEntrance()
            ? DispatcherPriority.Loaded : DispatcherPriority.Background);
    }

    private bool HasPendingEntrance()
    {
        if (_turn is null)
            return false;
        for (var i = 0; i < _turn.DisplayItems.Count; i++)
        {
            if (_turn.DisplayItems[i].HasPendingEntranceAnimation)
                return true;
        }
        return false;
    }

    private void ApplyQueuedUpdate(int version)
    {
        if (!_attached || version != _version)
            return;
        _updateQueued = false;
        // Hidden after this update was queued; showing the chat again queues a fresh one.
        if (IsInHiddenTranscript)
            return;
        SetAnchor(IsWithin(0));
        var chat = _chat;
        if (_turn is null || chat?.ShouldDeferTranscriptRealization == true || !IsWithin(RetainBand))
        {
            chat?.CancelRealization(this);
            if (_items is not null)
                _items.IsVisible = false;
        }
        else if (IsRealized)
        {
            if (_itemsDirty)
                RefreshItems();
        }
        else if (chat is null || IsWithin(EntranceBand))
        {
            // Content about to be seen appears at once, never one turn per frame.
            Realize();
        }
        else if (IsWithin(RealizeBand))
        {
            chat.RequestRealization(this);
        }
        chat?.QueueChatEntrance();
    }

    /// <summary>Builds or restores this turn's content; false when there was nothing to do.</summary>
    internal bool Realize()
    {
        if (!_attached || _turn is null || IsRealized || IsInHiddenTranscript || !IsWithin(RealizeBand)
            || _chat?.ShouldDeferTranscriptRealization == true)
            return false;

#if DEBUG || LUMI_MOBILE_SMOOTHNESS
        var started = PresentationMeasured is null ? 0 : Stopwatch.GetTimestamp();
        var cold = _items is null;
#endif
        if (_items is null)
        {
            _items = new ItemsControl
            {
                DataContext = _turn,
                ItemsSource = new ObservableCollection<TranscriptItemViewModel>(_turn.DisplayItems),
                IsVisible = false
            };
            _items.ContainerPrepared += OnContainerPrepared;
            Child = _items;
            _itemsDirty = false;
        }
        else if (_itemsDirty)
            RefreshItems();
        _items.IsVisible = true;
        _chat?.QueueChatEntrance();
#if DEBUG || LUMI_MOBILE_SMOOTHNESS
        if (started != 0)
            PresentationMeasured?.Invoke(this, cold ? "cold" : "retained",
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
#endif
        return true;
    }

    private bool IsWithin(double band) =>
        HasViewport
        && new Rect(Bounds.Size).Intersects(_viewport.Inflate(new Thickness(0, _viewport.Height * band)));

    private void RefreshItems()
    {
        _itemsDirty = false;
        if (_items is null || _turn is null)
            return;

        // A hidden host keeps its last item snapshot; collection changes are applied on return.
        // Existing item properties remain live, while retained markdown defers offscreen rebuilding.
        if (_items.ItemsSource is ObservableCollection<TranscriptItemViewModel> snapshot)
            TranscriptTurnViewModel.SynchronizeDisplayItems(snapshot, _turn.DisplayItems);
    }

    private void OnContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        var version = _version;
        var container = e.Container;
        if (container.DataContext is not TranscriptItemViewModel item
            || !item.TryConsumeEntranceAnimation()
            || _chat?.CanAnimateArrival != true)
            return;

        // Hide before the first paint, not in a background job after the bubble already appeared.
        container.Opacity = 0;
        void Cancel()
        {
            container.LayoutUpdated -= Reveal;
            container.DetachedFromVisualTree -= OnDetached;
            container.Opacity = 1;
        }

        void OnDetached(object? sender, VisualTreeAttachmentEventArgs args) => Cancel();

        void Reveal(object? sender, EventArgs args)
        {
            if (!_attached || version != _version
                || !container.IsAttachedToVisualTree())
            {
                Cancel();
                return;
            }
            if (!container.IsMeasureValid || !container.IsArrangeValid
                || container.Bounds.Width <= 0 || container.Bounds.Height <= 0 || !HasViewport)
                return;

            container.LayoutUpdated -= Reveal;
            container.DetachedFromVisualTree -= OnDetached;
            var position = container.TranslatePoint(default, this);
            if (_chat?.CanAnimateArrival == true
                && position is { } point
                && new Rect(point, container.Bounds.Size).Intersects(_viewport))
            {
                // A message you send rises from the composer and settles into place from its pointed corner.
                if (item is UserTurnItemViewModel)
                    SlideFadeEntrance.PlayComposited(container, offsetY: 22,
                        duration: TimeSpan.FromMilliseconds(320), fromScale: 0.94, scaleOrigin: new Point(1, 1));
                else
                    SlideFadeEntrance.PlayComposited(container, offsetY: 12,
                        duration: TimeSpan.FromMilliseconds(280));
            }
            else
                container.Opacity = 1;
        }

        container.LayoutUpdated += Reveal;
        container.DetachedFromVisualTree += OnDetached;
        Dispatcher.UIThread.Post(() => Reveal(null, EventArgs.Empty), DispatcherPriority.Loaded);
    }

    private void SetAnchor(bool active)
    {
        if (_registeredAnchor == active || _scroll is null)
            return;
        _registeredAnchor = active;
        if (active)
            _scroll.RegisterAnchorCandidate(this);
        else
            _scroll.UnregisterAnchorCandidate(this);
    }

    private static double EstimateHeight(TranscriptTurnViewModel? turn)
    {
        if (turn is null)
            return 0;
        // Measured on a 412 dp phone: a bubble line holds about 42 characters, an answer line 44,
        // and a closing answer adds its footer row.
        return turn.DisplayItems.Sum(item => item switch
        {
            AssistantItemViewModel answer => 10 + Math.Ceiling(answer.Text.Length / 44d) * 25
                                                + (answer.ShowAnswerActions ? 40 : 0),
            UserTurnItemViewModel user => 66 + Math.Ceiling(user.Text.Length / 42d) * 24,
            ActivitySummaryItemViewModel or WorkSummaryItemViewModel => 48,
            _ => 64d
        });
    }
}
