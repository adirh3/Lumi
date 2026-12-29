using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Lumi.ViewModels;
using StrataTheme.Animation;
using StrataTheme.Controls;

namespace Lumi.Views.Controls;

// UIA's ItemsControl peer otherwise creates native wrappers even for transient leaf rows.
// Prune at the stable viewport/timeline, before automation can pin a discarded visual tree.
internal sealed class TranscriptLeafPeer(Control owner) : ControlAutomationPeer(owner)
{
    protected override IReadOnlyList<AutomationPeer> GetChildrenCore() => [];
}

// A run is one continuous turn inside the run page's own scroller.
public sealed class SubagentRunTimeline : ItemsControl
{
    protected override Type StyleKeyOverride => typeof(ItemsControl);
    protected override AutomationPeer OnCreateAutomationPeer() => new TranscriptLeafPeer(this);
}

internal readonly record struct TranscriptTurnControlDiagnosticsSnapshot(
    int ControlCreateCount, int ItemHostCreateCount, int ActiveRealizedHostCount, int PeakActiveRealizedHostCount);

/// <summary>A mounted turn is its own item panel. Only this visual owns its views and subscriptions.</summary>
public sealed class TranscriptTurnControl : StackPanel
{
    public static readonly StyledProperty<TranscriptTurn?> TurnProperty =
        AvaloniaProperty.Register<TranscriptTurnControl, TranscriptTurn?>(nameof(Turn));

    private static readonly AttachedProperty<IDisposable?> ItemVisibilityBindingProperty =
        AvaloniaProperty.RegisterAttached<TranscriptTurnControl, Control, IDisposable?>("ItemVisibilityBinding");

    // Distinguish the root of a built item from descendants inheriting the same data context.
    private static readonly AttachedProperty<TranscriptItem?> HostedItemProperty =
        AvaloniaProperty.RegisterAttached<TranscriptTurnControl, Control, TranscriptItem?>("HostedItem");

    private static int _controlCreateCount;
    private static int _itemHostCreateCount;
    private static int _activeHosts;
    private static int _peakHosts;
    private TranscriptTurn? _mounted;
    private TranscriptTextContent? _preparingBody;

    static TranscriptTurnControl()
    {
        ClipToBoundsProperty.OverrideDefaultValue<TranscriptTurnControl>(true);
        TurnProperty.Changed.AddClassHandler<TranscriptTurnControl>((control, _) =>
        {
            if (control.IsAttachedToVisualTree()) control.Mount(control.Turn);
        });
    }

    public TranscriptTurnControl()
    {
        Spacing = TranscriptLayoutMetrics.TurnSpacing;
        Interlocked.Increment(ref _controlCreateCount);
    }

    public TranscriptTurn? Turn
    {
        get => GetValue(TurnProperty);
        set => SetValue(TurnProperty, value);
    }

    internal static int ReboundCount { get; private set; }
    internal bool IsPreparing { get; set; }
    internal bool ShowsContent => _mounted is not null && !IsPreparing;
    internal static TranscriptItem? GetHostedItem(Control host) => host.GetValue(HostedItemProperty);

    internal static TranscriptTurnControlDiagnosticsSnapshot CaptureDiagnostics() => new(
        Volatile.Read(ref _controlCreateCount), Volatile.Read(ref _itemHostCreateCount),
        Volatile.Read(ref _activeHosts), Volatile.Read(ref _peakHosts));

    protected override AutomationPeer OnCreateAutomationPeer() => new TranscriptLeafPeer(this);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Mount(Turn);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Mount(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void Mount(TranscriptTurn? turn)
    {
        if (ReferenceEquals(_mounted, turn)) return;
        if (_mounted is not null)
        {
            Unsubscribe(_mounted);
            _mounted = null;
            IsPreparing = false;
            _preparingBody = null;
            ReleaseChildren();
            Interlocked.Decrement(ref _activeHosts);
        }
        if (turn is null) return;
        Subscribe(turn);
        var active = Interlocked.Increment(ref _activeHosts);
        if (active > _peakHosts) _peakHosts = active;
        if (!IsPreparing)
            foreach (var item in turn.Items) Children.Add(CreateItemHost(item));
    }

    private void Subscribe(TranscriptTurn turn)
    {
        _mounted = turn;
        turn.EnterViewport();
        turn.PropertyChanged += OnTurnPropertyChanged;
        turn.Items.CollectionChanged += OnItemsChanged;
        Classes.Set("replaced-by-edit", turn.IsReplacedByEdit);
    }

    private void Unsubscribe(TranscriptTurn turn)
    {
        turn.PropertyChanged -= OnTurnPropertyChanged;
        turn.Items.CollectionChanged -= OnItemsChanged;
        turn.LeaveViewport();
    }

    private void OnTurnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TranscriptTurn.IsReplacedByEdit))
            Classes.Set("replaced-by-edit", _mounted?.IsReplacedByEdit == true);
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        VerifyAccess();
        if (_mounted is not { } turn || sender != turn.Items) return;
        var items = turn.Items;
        if (IsPreparing)
        {
            // A live append during preparation must not restart a partially built answer.
            var keep = 0;
            while (keep < Children.Count && keep < items.Count && ReferenceEquals(GetHostedItem(Children[keep]), items[keep]))
                keep++;
            if (keep < Children.Count) _preparingBody = null;
            while (Children.Count > keep) RemoveItem(Children.Count - 1);
            IsPreparing = _preparingBody is not null || keep < items.Count;
            InvalidateMeasure();
            return;
        }

        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Move:
                Children.Move(e.OldStartingIndex, e.NewStartingIndex);
                break;
            case NotifyCollectionChangedAction.Reset:
                ReleaseChildren();
                foreach (var item in items) Children.Add(CreateItemHost(item));
                break;
            default:
                if (e.OldItems is { } removed)
                    for (var i = 0; i < removed.Count; i++) RemoveItem(e.OldStartingIndex);
                if (e.NewItems is { } added)
                    for (var i = 0; i < added.Count; i++)
                    {
                        var index = e.NewStartingIndex + i;
                        Children.Insert(index, CreateItemHost(items[index]));
                    }
                break;
        }
    }

    private void BeginBody(TranscriptTextContent body)
    {
        _preparingBody = body;
        body.PrepareFirstGroupOnly = true;
    }

    // The viewport owns the entire budget. Never post a second queue from a row.
    internal void PrepareNext(Size constraint)
    {
        if (!IsPreparing || _mounted is not { } turn)
            throw new InvalidOperationException("Only a mounted, unfinished turn can prepare more content.");
        if (_preparingBody is not null)
        {
            if (_preparingBody.Content is StrataMarkdown { HasUnbuiltGroups: true } body && body.IsAttachedToVisualTree())
            {
                body.PrepareNextGroup();
                InvalidatePath(body);
            }
        }
        else
        {
            var item = turn.Items[Children.Count];
            var view = CreateItemHost(item);
            if (item is AssistantMessageItem { IsStreaming: false } or UserMessageItem
                && BodyOf(MessageOf(view)) is { } incoming)
                BeginBody(incoming);
            Children.Add(view);
        }
        Measure(constraint);
        if (_preparingBody is { } current)
        {
            current.PrepareFirstGroupOnly = false;
            if (current.Content is not StrataMarkdown { HasUnbuiltGroups: true } markdown
                || !markdown.IsAttachedToVisualTree()) _preparingBody = null;
        }
        IsPreparing = _preparingBody is not null || Children.Count < turn.Items.Count;
    }

    // Only move a compatible, quiescent shell within one attached viewport.
    private (int From, int To, StrataChatMessage Message, TranscriptTextContent Body)? TransferTo(TranscriptTurn next)
    {
        if (_mounted is not { } turn || IsPreparing || turn.IsReplacedByEdit || next.IsReplacedByEdit
            || IsKeyboardFocusWithin || IsPointerOver || Children.Count != turn.Items.Count)
            return null;

        var from = MessageIndex(turn);
        var to = MessageIndex(next);
        if (from < 0 || to < 0 || !SameTemplate(turn.Items[from], next.Items[to]))
            return null;
        if (from > 0 && Children[0] is not (StrataTurnSummary { DisplayedContent: null, Content: ScrollViewer { Offset.Y: 0 } }
            or StrataThink { DisplayedContent: null, DisplayedPreviewContent: null }))
            return null;
        var shell = Children[from];
        if (SlideFadeEntrance.IsCompositedRunning(shell) || shell.Opacity != 1
            || shell.RenderTransform is { Value.IsIdentity: false }
            || MessageOf(shell) is not { CanRebindTranscriptMessage: true, Opacity: 1 } message
            || message.Classes.Contains("reply-flash") || BodyOf(message) is not { } body
            || body.Content is SelectableTextBlock text && text.SelectionStart != text.SelectionEnd
            || StrataTextSelection.ContainsSelection(this))
            return null;
        // The same expander must never move between two answers with sources.
        if (turn.Items[from] is AssistantMessageItem { HasSources: true }
            && (next.Items[to] is AssistantMessageItem { HasSources: true }
                || message.GetVisualDescendants().OfType<StrataThink>().Any(card => card.IsExpanded)))
            return null;
        return (from, to, message, body);
    }

    internal bool CanRebind(TranscriptTurn next) => TransferTo(next).HasValue;

    internal bool TryRebind(TranscriptTurn next, bool prepare = false)
    {
        if (_mounted is not { } previous || TransferTo(next) is not { } transfer) return false;
        Unsubscribe(previous);
        Subscribe(next);
        transfer.Body.ReleaseMessageContent();
        if (prepare) BeginBody(transfer.Body);
        RebindItems(next, transfer.From, transfer.To);
        transfer.Body.EnsureMessageContent();
        IsPreparing = _preparingBody is not null;
        transfer.Message.RefreshTranscriptMessage();
        Turn = next;
        DataContext = next;
        // Desired size normally propagates upward after measuring a child. The viewport is
        // already measuring top down, so invalidate the rebound path before reading its height.
        InvalidatePath(transfer.Body.Presenter ?? (Visual)transfer.Body);
        ReboundCount++;
        return true;
    }

    private void InvalidatePath(Visual from)
    {
        for (Visual? part = from; part is Layoutable element; part = part.GetVisualParent())
        {
            element.InvalidateMeasure();
            if (ReferenceEquals(element, this)) break;
        }
    }

    private bool SameTemplate(TranscriptItem previous, TranscriptItem next) =>
        previous.GetType() == next.GetType()
        && this.FindDataTemplate(previous) is Avalonia.Markup.Xaml.Templates.DataTemplate template
        && ReferenceEquals(template, this.FindDataTemplate(next));

    // One message, optionally preceded by closed work and followed by a model caption.
    private static int MessageIndex(TranscriptTurn turn)
    {
        var items = turn.Items;
        if (items.Count is < 1 or > 3) return -1;
        var index = items.Count - (items[^1] is TurnModelItem ? 2 : 1);
        if (index is < 0 or > 1 || !items[index].IsItemVisible || items[index].HasPendingEntranceAnimation)
            return -1;
        if (index == 1 && items[0] is not (TurnSummaryItem { IsExpanded: false } or ReasoningItem { IsExpanded: false, IsActive: false }))
            return -1;
        return items[index] switch
        {
            UserMessageItem user when !user.IsBeingEdited && !user.HasSender && !user.HasReply && !user.HasComments && !user.HasAttachments
                && !user.HasSkills && !user.HasReferencedChats && !user.HasRunOptions
                && !user.Source.HasFileRewind && !user.Source.HasSteerBadge => index,
            AssistantMessageItem answer when !answer.IsStreaming && !answer.IsProgress && !answer.IsReplySource
                && answer.CommentHighlights is null && !answer.HasSkills && !answer.HasFileAttachments => index,
            _ => -1,
        };
    }

    private static StrataChatMessage? MessageOf(Control host) => host switch
    {
        StrataChatMessage message => message,
        StackPanel { Children: [StrataChatMessage message, ..] } => message,
        _ => null,
    };

    private static TranscriptTextContent? BodyOf(StrataChatMessage? message) =>
        (message?.Content as Panel)?.Children
            .Select(static child => (child as StrataReadMore)?.Child ?? child)
            .OfType<TranscriptTextContent>().FirstOrDefault();

    private void RebindItems(TranscriptTurn next, int oldMain, int main)
    {
        for (var i = Children.Count - 1; i >= 0; i--)
        {
            if (i == oldMain) continue;
            var at = i - oldMain + main;
            var child = Children[i];
            if (at >= 0 && at < next.Items.Count && GetHostedItem(child) is { } item
                && SameTemplate(item, next.Items[at])
                && child is not StrataThink { Content: TranscriptTextContent { Content: StrataMarkdown } })
                continue;
            RemoveItem(i);
        }
        for (var i = 0; i < next.Items.Count; i++)
        {
            var item = next.Items[i];
            if (i == Children.Count || GetHostedItem(Children[i])?.GetType() != item.GetType())
            {
                Children.Insert(i, CreateItemHost(item));
                continue;
            }
            var view = Children[i];
            view.DataContext = item;
            view.SetValue(HostedItemProperty, item);
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Internal item visibility on the non-trimmed desktop host.")]
    private Control CreateItemHost(TranscriptItem item)
    {
        Interlocked.Increment(ref _itemHostCreateCount);
        var host = this.FindDataTemplate(item)?.Build(item)
            ?? new ContentPresenter { Content = item, HorizontalAlignment = HorizontalAlignment.Stretch };
        host.DataContext = item;
        host.SetValue(HostedItemProperty, item);
        host.SetValue(ItemVisibilityBindingProperty, host.Bind(IsVisibleProperty,
            new Binding(nameof(TranscriptItem.IsItemVisible)) { Mode = BindingMode.OneWay }));

        if (item.HasPendingEntranceAnimation)
        {
            host.SetCurrentValue(OpacityProperty, 0d);
            host.Loaded += OnMessageHostLoaded;
            host.PropertyChanged += OnMessageHostVisibilityChanged;
        }
        return host;
    }

    private static void OnMessageHostLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Control { IsVisible: true } host)
            RevealMessageHost(host);
    }

    private static void OnMessageHostVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty && sender is Control { IsVisible: true, IsLoaded: true } host)
            RevealMessageHost(host);
    }

    private static void RevealMessageHost(Control host)
    {
        host.Loaded -= OnMessageHostLoaded;
        host.PropertyChanged -= OnMessageHostVisibilityChanged;
        host.SetCurrentValue(OpacityProperty, 1d);
        var item = GetHostedItem(host);
        if (item?.TryConsumeEntranceAnimation() != true || host.FindAncestorOfType<StrataChatShell>()?.IsFollowingTail == false)
            return;
        if (item is UserMessageItem)
            SlideFadeEntrance.PlayComposited(
                host, offsetY: 26, TimeSpan.FromMilliseconds(340), fromScale: 0.94, scaleOrigin: new Point(1, 1));
        else
            SlideFadeEntrance.Play(host);
    }

    private void ReleaseChildren()
    {
        while (Children.Count > 0) RemoveItem(Children.Count - 1);
    }

    private void RemoveItem(int index)
    {
        var host = Children[index];
        Children.RemoveAt(index);
        host.Loaded -= OnMessageHostLoaded;
        host.PropertyChanged -= OnMessageHostVisibilityChanged;
        host.GetValue(ItemVisibilityBindingProperty)?.Dispose();
        host.ClearValue(ItemVisibilityBindingProperty);
        host.ClearValue(HostedItemProperty);
        if (host is ContentPresenter presenter) presenter.Content = null;
        host.DataContext = null;
    }
}
