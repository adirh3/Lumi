using System.Collections.Specialized;
using System.Collections.ObjectModel;
#if DEBUG || LUMI_MOBILE_SMOOTHNESS
using System.Diagnostics;
#endif
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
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
/// one item or Markdown group at a time (see <see cref="ChatDetailView.RequestRealization"/>), so a
/// fling meets built turns instead of building several in one frame. Content is hidden well past
/// the band it is built in, and released when its bounded transcript page leaves the tree.
/// </remarks>
internal sealed class TranscriptTurnView : Decorator
{
    // In viewport heights beyond each edge of the viewport.
    private const double EntranceBand = 0.5;
    private const double RealizeBand = 1;
    private const double RetainBand = 1.5;

    // A turn's rows are as far apart as the desktop's. My Lumi's bubbles space themselves.
    private static readonly FuncTemplate<Panel?> Rows = new(static () => new StackPanel { Spacing = 8 });
    private static readonly FuncTemplate<Panel?> Bubbles = new(static () => new StackPanel());

    private TranscriptTurnViewModel? _turn;
    private ItemsControl? _items;
    private TranscriptMarkdown? _preparingAnswer;
    private ScrollViewer? _scroll;
    private ChatDetailView? _chat;
    private Rect _viewport;
    private double _reservedHeight;
    private bool _attached;
    private bool _updateQueued;
    private bool _itemsDirty;
    private bool _registeredAnchor;
    private int _version;
    private Action? _updateAction;

    internal bool IsPreparing { get; private set; }
    internal bool IsRealized => !IsPreparing && _items?.IsVisible == true;
#if DEBUG || LUMI_MOBILE_SMOOTHNESS
    internal static event Action<TranscriptTurnView, string, double>? PresentationMeasured;
#endif

    internal bool IsReadyForEntrance =>
        !_updateQueued && (!IsNearViewport || _turn?.DisplayItems.Count == 0
            || (IsRealized && IsMeasureValid && IsArrangeValid));

    private bool HasViewport =>
        _viewport.Width > 0 && _viewport.Height > 0 && double.IsFinite(_viewport.Height);

    private bool IsNearViewport => IsWithin(_chat?.IsAwaitingChatEntrance == true ? 0 : EntranceBand);

    internal bool CanWarm(bool readingUp) =>
        (_items is null || IsPreparing) && IsWithin(RetainBand) && !IsWithin(RealizeBand)
        && (readingUp ? _viewport.Top > 0 : _viewport.Bottom < 0);

    internal void PrepareAnswer(TranscriptMarkdown answer)
    {
        if (!IsPreparing || _preparingAnswer is not null)
            return;
        _preparingAnswer = answer;
        answer.PrepareFirstGroupOnly = true;
    }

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
        if (!_attached)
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

        if (IsWithin(RealizeBand) || (IsPreparing && _items?.IsVisible == true && !IsWithin(RetainBand)))
            QueueUpdate();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        _version++;
        _updateAction = null;
        _updateQueued = false;
        _itemsDirty = false;
        IsPreparing = false;
        _preparingAnswer = null;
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
        if (_turn is not null)
            _turn.DisplayItems.CollectionChanged += OnItemsChanged;
        // A local send always reveals the tail. Measure its bubble on the very first
        // layout instead of scrolling to an estimate and correcting it on the next one.
        if (_turn?.Id == MobileChatViewModel.EchoTurnId)
            Realize();
        QueueUpdate();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopUpdating();
        _chat = null;
        _scroll = null;
        Child = null;
        _items = null;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// The turn's chat was left. What it shows leaves the visual tree at once, and whatever is open from it closes. Only the
    /// slow part, letting go of its styles and inherited values, waits until the row is taken out.
    /// </summary>
    internal void Leave()
    {
        StopUpdating();
        VisualChildren.Clear();
    }

    private void StopUpdating()
    {
        _attached = false;
        _version++;
        _updateAction = null;
        _updateQueued = false;
        _itemsDirty = false;
        IsPreparing = false;
        _preparingAnswer = null;
        _chat?.CancelRealization(this);
        if (_turn is not null)
            _turn.DisplayItems.CollectionChanged -= OnItemsChanged;
        SetAnchor(false);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_items?.IsVisible != true)
            return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : 0, _reservedHeight);

#if DEBUG || LUMI_MOBILE_SMOOTHNESS
        var started = PresentationMeasured is null ? 0 : Stopwatch.GetTimestamp();
#endif
        var measured = base.MeasureOverride(availableSize);
        // ItemCount can include a newly appended answer before its template attaches.
        // Don't end the turn's preparation on that earlier layout.
        var waitingForAnswer = IsPreparing && _preparingAnswer is null
            && _turn?.DisplayItems.LastOrDefault() is AssistantItemViewModel { IsStreaming: false };
        if (_preparingAnswer is { IsMeasureValid: true } answer)
        {
            answer.PrepareFirstGroupOnly = false;
            if (!answer.HasUnbuiltGroups)
                _preparingAnswer = null;
        }
        if (IsPreparing && !waitingForAnswer && !_itemsDirty && _preparingAnswer is null
            && _items.ItemCount == _turn?.DisplayItems.Count)
            IsPreparing = false;
        // Keep one reservation until the whole turn is ready. A partial measurement
        // above the reader must not pull the page up and down between slices.
        if (!IsPreparing)
            _reservedHeight = measured.Height;
#if DEBUG || LUMI_MOBILE_SMOOTHNESS
        if (started != 0)
            PresentationMeasured?.Invoke(this, "measure", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
#endif
        return measured.WithHeight(_reservedHeight);
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _itemsDirty = true;
        if (_items?.IsVisible != true)
            return;
        QueueUpdate();
        // Disposal clears the rows before their logical parent goes away. Hide the snapshot
        // now so inherited theme changes on detach don't reparse/highlight the outgoing chat.
        if (e.Action == NotifyCollectionChangedAction.Reset && _turn?.DisplayItems.Count == 0)
            _items.IsVisible = false;
    }

    internal void QueueUpdate()
    {
        if (!_attached || _updateQueued)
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
        else if (chat is null || IsNearViewport)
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
    internal bool Realize(bool ahead = false, bool anywhere = false)
    {
        if (!_attached || _turn is null || IsRealized
            || (!anywhere && _turn.Id != MobileChatViewModel.EchoTurnId && !IsWithin(RealizeBand)
                && !(ahead && _chat?.CanWarm(this) == true))
            || _chat?.ShouldDeferTranscriptRealization == true)
            return false;

#if DEBUG || LUMI_MOBILE_SMOOTHNESS
        var started = PresentationMeasured is null ? 0 : Stopwatch.GetTimestamp();
        var phase = _items is null ? "cold" : IsPreparing ? "slice" : "retained";
#endif
        if (_items is null)
        {
            IsPreparing = ahead && _turn.DisplayItems.Count > 0;
            _items = new ItemsControl
            {
                DataContext = _turn,
                ItemsPanel = _turn.IsCompanion ? Bubbles : Rows,
                ItemsSource = IsPreparing
                    ? new ObservableCollection<TranscriptItemViewModel> { _turn.DisplayItems[0] }
                    : new ObservableCollection<TranscriptItemViewModel>(_turn.DisplayItems),
                IsVisible = false,
                // A message rises in from below its place, whole. The transcript's viewport clips what leaves it.
                ClipToBounds = false
            };
            _items.ContainerPrepared += OnContainerPrepared;
            Child = _items;
            _itemsDirty = false;
        }
        else if (IsPreparing && ahead && !_itemsDirty
                 && _items.ItemsSource is ObservableCollection<TranscriptItemViewModel> snapshot)
        {
            if (_preparingAnswer is { HasUnbuiltGroups: true } answer)
                answer.PrepareNextGroup();
            else if (snapshot.Count < _turn.DisplayItems.Count)
                snapshot.Add(_turn.DisplayItems[snapshot.Count]);
            else
                IsPreparing = false;
            InvalidateMeasure();
        }
        else if (_itemsDirty || IsPreparing)
            RefreshItems();
        _items.IsVisible = true;
        _chat?.QueueChatEntrance();
#if DEBUG || LUMI_MOBILE_SMOOTHNESS
        if (started != 0)
            PresentationMeasured?.Invoke(this, phase,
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
        IsPreparing = false;
        if (_preparingAnswer is { } answer)
        {
            // A fling reached the turn between slices. The next layout must show it whole.
            answer.PrepareFirstGroupOnly = false;
            while (answer.HasUnbuiltGroups && answer.IsAttachedToVisualTree())
                answer.PrepareNextGroup();
            _preparingAnswer = null;
            InvalidateMeasure();
        }
        if (_items is null || _turn is null)
            return;

        // A hidden host keeps its last item snapshot; collection changes are applied on return.
        // Existing item properties remain live, while retained markdown defers offscreen rebuilding.
        if (_items.ItemsSource is ObservableCollection<TranscriptItemViewModel> snapshot)
            TranscriptTurnViewModel.Synchronize(snapshot, _turn.DisplayItems);
        InvalidateMeasure();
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

    internal void SetAnchor(bool active)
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
                                                + (answer.ShowsActions ? 40 : 0),
            UserTurnItemViewModel user => 66 + (user.HasSender ? 48 : 0) + ((Math.Ceiling(user.Text.Length / 42d) * 24) switch
            {
                var text when user.IsExpanded || text <= user.CollapsedTextHeight + 64 => text,
                _ => user.CollapsedTextHeight + 40
            }),
            WorkCardViewModel or FileChangesItemViewModel => 48,
            _ => 64d
        });
    }
}
