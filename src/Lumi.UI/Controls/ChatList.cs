using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.UI;
using StrataTheme;
using StrataTheme.Animation;

namespace Lumi.Views.Controls;

/// <summary>What a list of chats asks of the window that shows it. How the list looks and moves is the list's own.</summary>
public interface IChatListHost
{
    /// <summary>The chat the list marks.</summary>
    Guid? OpenChatId { get; }

    /// <summary>Something lies over the chats, so keys in the list do nothing.</summary>
    bool IsCovered { get; }

    bool IsSelectingChats => false;
    bool IsChatSelected(Guid id) => false;
    bool SelectChat(IChatRow chat, bool range, bool additive) => false;
    void SelectAllMatchingChats() { }
    void CancelChatSelection() { }

    void Open(IChatRow chat);

    /// <summary>Enter on the chat that is open already.</summary>
    void Enter(IChatRow chat);

    /// <summary>A press on the open parent folds its sub-chats, or brings them back. False for any other chat.</summary>
    bool TryToggleOpenParent(IChatRow chat);

    /// <summary>A click or tap on the chat that is open already, which something may lie over.</summary>
    void Revisit(IChatRow chat) { }

    void SetSubChatsExpanded(IChatRow chat, bool isExpanded);

    /// <summary>False where a chat can't have a window of its own.</summary>
    bool OpenInNewWindow(IChatRow chat);
}

/// <summary>
/// The chats of a sidebar as one list, across headings and independently scrolling families: which row is marked,
/// what a press, a double-click and the keys do, and how rows come in.
/// </summary>
public sealed class ChatList
{
    private static readonly TimeSpan DoubleClickThreshold = TimeSpan.FromMilliseconds(500);
    private const double DoubleClickMaxDistance = 8;
    private const double DragDistance = 10;
    private static readonly TimeSpan SubChatRevealDuration = TimeSpan.FromMilliseconds(240);
    private static readonly TimeSpan SubChatRevealStagger = TimeSpan.FromMilliseconds(35);
    private const double SubChatRevealRise = -6;
    private const int RevealDelayMs = 40;
    private const int RevealDurationMs = 285;
    private const int RevealStaggerMs = 21;
    private const int RevealMaxDelayMs = 360;
    private const double RevealOffsetY = 10.0;

    private readonly ScrollViewer _scroller;
    private readonly IChatListHost _host;
    private bool _isSyncing;
    private bool _isSyncQueued;
    private bool _revealsAfterSync;
    private bool _isRevealArmed;
    private bool _isRevealQueued;
    private int _revealVersion;
    private CancellationTokenSource? _reveal;
    private CancellationTokenSource? _title;
    private Guid? _lastPressed;
    private DateTimeOffset _lastPressedAt;
    private Point _lastPressedPosition;
    // The chat that was open as the press began.
    private IChatRow? _pressedOpen;
    private IChatRow? _touchSelection;
    private IPointer? _finger;
    private Point _fingerDown;
    private bool _isScrollOrHold;
    // The open parent a click just folded or unfolded, so a double-click can put it back.
    private IChatRow? _toggled;

    /// <param name="scroller">Holds the <see cref="ChatGroups"/>, of which there can be several.</param>
    public ChatList(ScrollViewer scroller, IChatListHost host)
    {
        _scroller = scroller;
        _host = host;
        scroller.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        scroller.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        scroller.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        scroller.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        scroller.AddHandler(Control.ContextRequestedEvent, (_, _) => _isScrollOrHold |= _finger is not null, handledEventsToo: true);
        scroller.AddHandler(InputElement.TappedEvent, OnTapped);
        scroller.AddHandler(SelectingItemsControl.SelectionChangedEvent, OnSelectionChanged);
        // A heading's rows can come long after its chats did: a phone's list is laid out once it is first shown.
        foreach (var groups in scroller.GetLogicalDescendants().OfType<ChatGroups>())
            groups.ListAttached += () => QueueSync();
    }

    // Only the visible rows of the sidebar are walked, never the transcript and pages beside it.
    private IEnumerable<ListBox> Boxes => _scroller.GetVisualDescendants().OfType<ListBox>().Where(static box => box.Classes.Contains("chat-list"));

    // From the top: a virtualizing panel holds its rows in the order it made them.
    private List<ListBoxItem> Rows => _scroller.GetVisualDescendants().OfType<ListBoxItem>()
        .Where(static row => row.IsEffectivelyVisible && IsRow(row))
        .OrderBy(row => row.TranslatePoint(default, _scroller)?.Y ?? row.Bounds.Y)
        .ToList();

    private static bool IsRow(ListBoxItem item) => item.DataContext is IChatRow
        && item.FindAncestorOfType<ListBox>() is { } box && box.Classes.Contains("chat-list");

    // ── The mark ────────────────────────────────────────────────────────────

    /// <summary>Marks the open chat once the rows are laid out, and has them rise in when <paramref name="reveals"/>.</summary>
    public void QueueSync(bool reveals = false)
    {
        _revealsAfterSync |= reveals;
        if (_isSyncQueued)
            return;

        _isSyncQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _isSyncQueued = false;
            var shouldReveal = _revealsAfterSync;
            _revealsAfterSync = false;
            Sync();
            if (shouldReveal)
                QueueReveal();
        }, DispatcherPriority.Loaded);
    }

    public void Sync()
    {
        var open = _host.OpenChatId;
        // Folding can replace a parent row or its child list without a pointer exit or entry.
        var hovered = _scroller.IsPointerOver
            ? _scroller.GetVisualDescendants().OfType<ListBoxItem>().FirstOrDefault(static row => row.IsPointerOver)?.DataContext as IChatRow
            : null;
        _isSyncing = true;
        try
        {
            foreach (var box in Boxes)
            {
                if (box.DataContext is ChatListSection { ParentId: { } parentId })
                    box.Classes.Set("parent-hover", parentId == hovered?.Id);
                box.SelectedItem = _host.IsSelectingChats || open is null ? null
                    : box.Items.OfType<IChatRow>().FirstOrDefault(chat => chat.Id == open);
            }
            foreach (var row in Rows)
            {
                var selected = row.DataContext is IChatRow chat && _host.IsChatSelected(chat.Id);
                row.Classes.Set("bulk-selected", selected);
                if (row.GetVisualDescendants().OfType<ChatRowContent>().FirstOrDefault() is { } content)
                {
                    content.IsSelecting = _host.IsSelectingChats;
                    content.IsBatchSelected = selected;
                }
            }
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing || e.Source is not ListBox { SelectedItem: IChatRow chat } box || !box.Classes.Contains("chat-list"))
            return;
        if (_host.IsSelectingChats)
        {
            Sync();
            return;
        }

        _isSyncing = true;
        foreach (var other in Boxes)
        {
            if (other != box)
                other.SelectedItem = null;
        }
        _isSyncing = false;

        _host.Open(chat);
    }

    // ── Presses ─────────────────────────────────────────────────────────────

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressedOpen = null;
        _touchSelection = null;
        _finger = e.Pointer.Type == PointerType.Mouse ? null : e.Pointer;
        _fingerDown = e.GetPosition(TopLevel.GetTopLevel(_scroller));
        _isScrollOrHold = false;
        if (e.Source is not Visual source || source.FindAncestorOfType<ListBoxItem>() is not { } item || !IsRow(item))
            return;

        var point = e.GetCurrentPoint(item);
        if (point.Properties.IsRightButtonPressed)
        {
            e.Handled = true;
            return;
        }

        if (!point.Properties.IsLeftButtonPressed && point.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;

        // Row actions never select, fold or double-click the chat behind them.
        if (source.FindAncestorOfType<Button>(includeSelf: true) is not null || item.DataContext is not IChatRow chat)
            return;

        if (_finger is not null && _host.IsSelectingChats)
        {
            _touchSelection = chat;
            return;
        }

        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if ((_host.IsSelectingChats || (e.KeyModifiers & (command | KeyModifiers.Shift)) != 0)
            && _host.SelectChat(chat, e.KeyModifiers.HasFlag(KeyModifiers.Shift), e.KeyModifiers.HasFlag(command)))
        {
            _lastPressed = null;
            _toggled = null;
            e.Handled = true;
            item.Focus(NavigationMethod.Tab);
            Sync();
            return;
        }

        if (chat.Id == _host.OpenChatId)
            _pressedOpen = chat;
        if (!IsDoubleClick(chat, point.Position, e))
        {
            // A click on the open parent folds or unfolds its sub-chats. A finger may be about to scroll: its tap does.
            _toggled = _finger is null && _host.TryToggleOpenParent(chat) ? chat : null;
            if (_toggled is not null)
                _pressedOpen = null;
            return;
        }

        // A double-click whose first press folded or unfolded the open parent is that parent's, even when the
        // fold moved another row under the pointer: its family goes back as it was, and it opens.
        if (_toggled is { } toggled)
        {
            _host.TryToggleOpenParent(toggled);
            chat = toggled;
        }
        _toggled = null;
        e.Handled = _host.OpenInNewWindow(chat);
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _finger || _isScrollOrHold)
            return;
        var moved = e.GetPosition(TopLevel.GetTopLevel(_scroller)) - _fingerDown;
        _isScrollOrHold = moved.X * moved.X + moved.Y * moved.Y >= DragDistance * DragDistance;
    }

    // A finger that scrolled the list or held a row for its menu doesn't open the row it lifts from.
    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _finger)
            return;
        OnPointerMoved(sender, e);
        _finger = null;
        e.Handled |= _isScrollOrHold;
        if (_touchSelection is { } selected)
        {
            _touchSelection = null;
            if (!_isScrollOrHold && _host.IsSelectingChats
                && e.Source is Visual target
                && target.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext == selected)
            {
                _host.SelectChat(selected, false, false);
                e.Handled = true;
                Sync();
            }
        }
    }

    private void OnTapped(object? sender, TappedEventArgs e)
    {
        if (_pressedOpen is not { } chat || e.Source is not Visual source
            || source.FindAncestorOfType<Button>(includeSelf: true) is not null
            || source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext != chat)
            return;

        _pressedOpen = null;
        if (e.Pointer.Type == PointerType.Mouse || !_host.TryToggleOpenParent(chat))
            _host.Revisit(chat);
    }

    private bool IsDoubleClick(IChatRow chat, Point position, PointerPressedEventArgs e)
    {
        var now = DateTimeOffset.UtcNow;
        var isRecent = _lastPressed == chat.Id && now - _lastPressedAt <= DoubleClickThreshold;
        var isNearby = Math.Abs(position.X - _lastPressedPosition.X) <= DoubleClickMaxDistance
                       && Math.Abs(position.Y - _lastPressedPosition.Y) <= DoubleClickMaxDistance;
        var isDoubleClick = e.ClickCount >= 2 || (isRecent && isNearby);

        _lastPressed = isDoubleClick ? null : chat.Id;
        _lastPressedAt = now;
        _lastPressedPosition = position;
        return isDoubleClick;
    }

    // ── Keys ────────────────────────────────────────────────────────────────

    // Walk the items, not the visible containers: a long family only realizes the rows around its own viewport.
    private IEnumerable<(ListBox Box, int Index)> Positions()
    {
        foreach (var box in Boxes.Where(static box => box.IsEffectivelyVisible)
                     .OrderBy(box => box.TranslatePoint(default, _scroller)?.Y))
            for (var i = 0; i < box.ItemCount; i++)
                yield return (box, i);
    }

    /// <summary>Focuses the open chat's row, or the first. False while the list has none.</summary>
    public bool TryFocus()
    {
        var open = _host.OpenChatId;
        var rows = Positions().ToList();
        return rows.Count > 0 && FocusRow(rows.FirstOrDefault(
            row => row.Box.Items[row.Index] is IChatRow chat && chat.Id == open, rows[0]));
    }

    private static bool FocusRow((ListBox Box, int Index) position)
    {
        var (box, index) = position;
        if (box.ContainerFromIndex(index) is null)
        {
            box.ScrollIntoView(index);
            box.UpdateLayout();
        }
        // Directional focus would make Avalonia select (and open) the row.
        if (box.ContainerFromIndex(index) is not ListBoxItem row || !row.Focus(NavigationMethod.Tab))
            return false;
        row.BringIntoView();
        return true;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (_host.IsSelectingChats && !_host.IsCovered)
        {
            if (e.Key is Key.Up or Key.Down && e.KeyModifiers == KeyModifiers.Shift
                && e.Source is Visual focused
                && focused.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { } current)
            {
                var candidates = Positions().ToList();
                var currentIndex = candidates.FindIndex(
                    position => position.Box.ContainerFromIndex(position.Index) == current);
                if (currentIndex >= 0)
                {
                    var next = candidates[Math.Clamp(currentIndex + (e.Key == Key.Up ? -1 : 1), 0, candidates.Count - 1)];
                    if (next.Box.Items[next.Index] is IChatRow target)
                    {
                        _host.SelectChat(target, true, false);
                        FocusRow(next);
                        Sync();
                    }
                }
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                _host.CancelChatSelection();
                e.Handled = true;
                Sync();
                return;
            }
            if (e.Key == Key.A && e.KeyModifiers == command)
            {
                _host.SelectAllMatchingChats();
                e.Handled = true;
                Sync();
                return;
            }
            if (e.Key == Key.Space && e.Source is Visual source
                && source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is IChatRow selected)
            {
                _host.SelectChat(selected, e.KeyModifiers.HasFlag(KeyModifiers.Shift), e.KeyModifiers.HasFlag(command));
                e.Handled = true;
                Sync();
                return;
            }
        }
        if (e.Handled || e.KeyModifiers != KeyModifiers.None
            || e.Key is not (Key.Up or Key.Down or Key.Home or Key.End or Key.Enter or Key.Left or Key.Right))
            return;

        var row = e.Source switch
        {
            ListBoxItem item when IsRow(item) => item,
            ListBox box when box.Classes.Contains("chat-list") =>
                box.ContainerFromIndex(Math.Max(0, box.SelectedIndex)) as ListBoxItem,
            _ => null,
        };
        if (row?.DataContext is not IChatRow chat)
            return;

        // Some in-window dialogs leave focus on the row. Don't fall through to ListBox selection.
        e.Handled = true;
        if (_host.IsCovered)
            return;

        if (e.Key == Key.Enter)
        {
            if (_host.IsSelectingChats)
            {
                _host.SelectChat(chat, false, false);
                Sync();
                return;
            }
            if (_host.OpenChatId == chat.Id)
                _host.Enter(chat);
            else
                _host.Open(chat);
            return;
        }

        var rows = Positions().ToList();
        if (e.Key is Key.Left or Key.Right)
        {
            // As in a tree: → unfolds a parent's sub-chats and ← folds them, or from a sub-chat goes to its parent.
            var unfold = (e.Key == Key.Right) != (row.FlowDirection == FlowDirection.RightToLeft);
            if (chat.HasSubChats)
                _host.SetSubChatsExpanded(chat, unfold);
            else if (!unfold && chat.ParentChatId is { } parentId)
            {
                var parentIndex = rows.FindIndex(candidate => candidate.Box.Items[candidate.Index] is IChatRow parent && parent.Id == parentId);
                if (parentIndex >= 0)
                    FocusRow(rows[parentIndex]);
            }
            return;
        }

        var index = rows.FindIndex(candidate => ReferenceEquals(candidate.Box.Items[candidate.Index], chat));
        if (index < 0)
        {
            e.Handled = false;
            return;
        }

        FocusRow(rows[e.Key switch
        {
            Key.Up => Math.Max(0, index - 1),
            Key.Down => Math.Min(rows.Count - 1, index + 1),
            Key.Home => 0,
            _ => rows.Count - 1,
        }]);
    }

    // ── How rows come in ────────────────────────────────────────────────────

    /// <summary>The sub-chats a parent just unfolded slide down into place from under it.</summary>
    public void RevealSubChats(Guid parentId)
    {
        if (UIMotion.GetIsOff(_scroller))
            return;

        // Lay the new rows out now, so they start their entrance hidden instead of showing for a frame first.
        _scroller.UpdateLayout();
        var index = 0;
        foreach (var row in Rows)
        {
            if (row.DataContext is IChatRow { ParentChatId: { } parent } && parent == parentId)
                SlideFadeEntrance.PlayComposited(row, SubChatRevealRise, SubChatRevealDuration, SubChatRevealStagger * index++);
        }
    }

    /// <summary>The next rows the list gets are another project's, so they rise in.</summary>
    public void ArmReveal()
    {
        _isRevealArmed = true;
        _isRevealQueued = false;
    }

    public void OnGroupsChanged()
    {
        var reveals = _isRevealArmed;
        if (reveals)
        {
            _isRevealArmed = false;
            _isRevealQueued = true;
        }

        QueueSync(reveals);
    }

    /// <summary>The list shows another project, whether or not its rows changed with it.</summary>
    public void OnScopeChanged()
    {
        QueueSync();
        if (!_isRevealQueued)
            QueueReveal();
        _isRevealArmed = false;
        _isRevealQueued = false;
    }

    private void QueueReveal()
    {
        if (!_scroller.IsEffectivelyVisible)
            return;

        var cancellation = Replace(ref _reveal);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await Task.Delay(RevealDelayMs, cancellation.Token);
                await RevealAsync(++_revealVersion, cancellation.Token);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        }, DispatcherPriority.Loaded);
    }

    private sealed record RevealTarget(ListBoxItem Item, Vector3D BaseOffset);

    private async Task RevealAsync(int version, CancellationToken cancellation)
    {
        var targets = Rows
            .Select(row => (Item: row, Visual: ElementComposition.GetElementVisual(row)))
            .Where(target => target.Visual is not null)
            .Select(target => new RevealTarget(target.Item, target.Visual!.Offset))
            .ToList();

        foreach (var target in targets)
        {
            if (ElementComposition.GetElementVisual(target.Item) is not { } visual)
                continue;
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Offset");
            visual.Opacity = 0;
            visual.Offset = target.BaseOffset + new Vector3D(0, RevealOffsetY, 0);
        }

        await Task.WhenAll(targets.Select((target, index) =>
            RevealRowAsync(target, version, Math.Min(index * RevealStaggerMs, RevealMaxDelayMs), cancellation)));
    }

    private async Task RevealRowAsync(RevealTarget target, int version, int delayMs, CancellationToken cancellation)
    {
        try
        {
            await Task.Delay(delayMs, cancellation);

            var visual = ElementComposition.GetElementVisual(target.Item);
            if (visual is null)
                return;

            var compositor = visual.Compositor;
            var offset = compositor.CreateStableVector3DKeyFrameAnimation();
            offset.Target = "Offset";
            offset.InsertKeyFrame(0f, target.BaseOffset + new Vector3D(0, RevealOffsetY, 0));
            offset.InsertKeyFrame(0.72f, target.BaseOffset + new Vector3D(0, 1, 0));
            offset.InsertKeyFrame(1f, target.BaseOffset);
            offset.Duration = TimeSpan.FromMilliseconds(RevealDurationMs);

            var opacity = compositor.CreateStableScalarKeyFrameAnimation();
            opacity.Target = "Opacity";
            opacity.InsertKeyFrame(0f, 0f);
            opacity.InsertKeyFrame(0.45f, 0.88f);
            opacity.InsertKeyFrame(1f, 1f);
            opacity.Duration = TimeSpan.FromMilliseconds(RevealDurationMs);

            visual.StartAnimation("Offset", offset);
            visual.StartAnimation("Opacity", opacity);

            await Task.Delay(RevealDurationMs + 20, cancellation);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        finally
        {
            if (version == _revealVersion)
                Settle(target);
        }
    }

    private static void Settle(RevealTarget target)
    {
        try
        {
            if (ElementComposition.GetElementVisual(target.Item) is not { } visual)
                return;

            visual.StopAnimation("Opacity");
            visual.StopAnimation("Offset");
            visual.Opacity = 1;
            visual.Offset = target.BaseOffset;
        }
        catch (InvalidOperationException) { }
    }

    /// <summary>Types a chat's new title out in its row.</summary>
    public async void TypeTitle(Guid chatId, string title)
    {
        var cancellation = Replace(ref _title);
        var text = Rows.Find(row => row.DataContext is IChatRow chat && chat.Id == chatId)?
            .GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(static block => block.Name == "ChatTitleText");
        if (text is null)
            return;

        ToolTip.SetTip(text, title);
        for (var length = 1; length <= title.Length && !cancellation.IsCancellationRequested; length++)
        {
            text.Text = title[..length];
            try { await Task.Delay(30, cancellation.Token); }
            catch (OperationCanceledException) { break; }
        }

        text.Text = title;
    }

    /// <summary>Ends what still moves, as the list leaves.</summary>
    public void Stop()
    {
        Drop(ref _reveal);
        Drop(ref _title);
    }

    private static CancellationTokenSource Replace(ref CancellationTokenSource? source)
    {
        Drop(ref source);
        return source = new CancellationTokenSource();
    }

    private static void Drop(ref CancellationTokenSource? source)
    {
        source?.Cancel();
        source?.Dispose();
        source = null;
    }
}