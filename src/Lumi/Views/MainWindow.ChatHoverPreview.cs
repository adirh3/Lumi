using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Models;
using Lumi.ViewModels;
using Microsoft.Data.Sqlite;

namespace Lumi.Views;

/// <summary>
/// The card that opens beside a hovered chat row: what state the chat is in, the words that matter in
/// that state, and what can be done about it. The pointer can travel from the row into the card, so it
/// closes only after a short grace once the pointer has left both.
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan ChatHoverOpenDelay = TimeSpan.FromMilliseconds(450);
    private static readonly TimeSpan ChatHoverCloseGrace = TimeSpan.FromMilliseconds(280);
    private static readonly TimeSpan ChatHoverRetargetDelay = TimeSpan.FromMilliseconds(160);
    private static readonly TimeSpan ChatHoverActivityInterval = TimeSpan.FromSeconds(1.5);

    private ListBoxItem? _chatHoverRow;
    private ListBoxItem? _chatHoverPendingRow;
    private Chat? _chatHoverChat;
    private ChatHoverCardViewModel? _chatHoverCard;
    private CancellationTokenSource? _chatHoverCancellation;
    private DispatcherTimer? _chatHoverCloseTimer;
    private DispatcherTimer? _chatHoverRetargetTimer;
    private DispatcherTimer? _chatHoverActivityTimer;

    private void InitializeChatHoverPreview()
    {
        ChatHoverPreview = this.GetControl<Popup>(nameof(ChatHoverPreview));
        ChatHoverCard = this.GetControl<Border>(nameof(ChatHoverCard));
        ChatHoverPreview.Closed += OnChatHoverPreviewClosed;
        // The card binds to its own view model, never to the window's.
        ChatHoverCard.DataContext = null;
        ChatHoverCard.PointerEntered += (_, _) =>
        {
            CancelChatHoverClose();
            CancelChatHoverRetarget();
        };
        ChatHoverCard.PointerExited += (_, _) => ScheduleChatHoverClose();
    }

    private void OnChatListHoverMoved(object? sender, PointerEventArgs e)
    {
        if (DataContext is MainViewModel { IsSelectingChats: true })
            return;
        if (ProjectSwitchRevealHost.IsOpen || UnreadRevealHost.IsVisible
            || e.Pointer.Type != PointerType.Mouse || e.Source is not Visual source)
            return;

        var row = source.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        var buttons = e.GetCurrentPoint(this).Properties;
        // The pin sits on the path into an open card. Crossing it must not dismiss that card.
        var crossingToCard = ChatHoverPreview.IsOpen && ReferenceEquals(row, _chatHoverRow);
        if (buttons.IsLeftButtonPressed || buttons.IsRightButtonPressed || buttons.IsMiddleButtonPressed
            || DataContext is not MainViewModel { IsSidebarCollapsed: false } vm
            || !crossingToCard && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
        {
            DismissChatHoverPreview();
            return;
        }

        if (row?.DataContext is not Chat chat)
        {
            // Between rows, or on the way to the card.
            ScheduleChatHoverClose();
            return;
        }

        if (ReferenceEquals(row, _chatHoverRow))
        {
            CancelChatHoverClose();
            CancelChatHoverRetarget();
            return;
        }

        if (ChatHoverPreview.IsOpen)
        {
            // The pointer may only be crossing this row on its way into the card: move the card once it rests here.
            ScheduleChatHoverRetarget(row);
            return;
        }

        BeginChatHover(vm, row, chat, delay: true);
    }

    private void OnChatListFocused(object? sender, FocusChangedEventArgs e)
    {
        if (e.NavigationMethod is not (NavigationMethod.Tab or NavigationMethod.Directional)
            || e.Source is not ListBoxItem { DataContext: Chat chat } row
            || DataContext is not MainViewModel { IsCompactDensity: true, IsSelectingChats: false } vm)
            return;

        // Let BringIntoView finish before starting the same preview a resting pointer gets.
        Dispatcher.UIThread.Post(() =>
        {
            if (!vm.IsSelectingChats && row.IsFocused && row.DataContext == chat
                && !ProjectSwitchRevealHost.IsOpen && !vm.IsUnreadPanelOpen)
            {
                BeginChatHover(vm, row, chat, delay: true);
                row.LostFocus += OnChatListHoverExited;
            }
        }, DispatcherPriority.Loaded);
    }

    private void BeginChatHover(MainViewModel vm, ListBoxItem row, Chat chat, bool delay)
    {
        if (vm.IsSelectingChats)
            return;
        DismissChatHoverPreview();
        _chatHoverRow = row;
        _chatHoverChat = chat;
        row.PointerExited += OnChatListHoverExited;
        row.DataContextChanged += OnChatHoverTargetChanged;
        row.DetachedFromVisualTree += OnChatHoverTargetChanged;
        chat.PropertyChanged += OnChatHoverChatChanged;
        _chatHoverCard = new ChatHoverCardViewModel(vm, chat);
        _chatHoverCard.Dismissed += DismissChatHoverPreview;
        LoadChatHoverPreview(vm, row, delay);
    }

    private void ScheduleChatHoverRetarget(ListBoxItem row)
    {
        if (ReferenceEquals(row, _chatHoverPendingRow))
            return;
        _chatHoverPendingRow = row;
        _chatHoverRetargetTimer ??= new DispatcherTimer(ChatHoverRetargetDelay, DispatcherPriority.Normal, (_, _) =>
        {
            _chatHoverRetargetTimer?.Stop();
            var pending = _chatHoverPendingRow;
            _chatHoverPendingRow = null;
            if (pending is { IsPointerOver: true, DataContext: Chat pendingChat } && !ChatHoverCard.IsPointerOver
                && DataContext is MainViewModel { IsSidebarCollapsed: false } current)
                BeginChatHover(current, pending, pendingChat, delay: false);
        });
        _chatHoverRetargetTimer.Stop();
        _chatHoverRetargetTimer.Start();
    }

    private void CancelChatHoverRetarget()
    {
        _chatHoverRetargetTimer?.Stop();
        _chatHoverPendingRow = null;
    }

    private void LoadChatHoverPreview(MainViewModel vm, ListBoxItem row, bool delay)
    {
        if (_chatHoverCard is not { } card)
            return;
        var token = ReplaceCancellationTokenSource(ref _chatHoverCancellation).Token;
        _ = ShowChatHoverPreviewAsync(vm, row, card, delay, token);
    }

    private async Task ShowChatHoverPreviewAsync(
        MainViewModel vm, ListBoxItem row, ChatHoverCardViewModel card, bool delay, CancellationToken token)
    {
        var chat = card.Chat;
        ChatMessage? reply = null;
        ChatMessage? prompt = null;
        var unavailable = false;
        try
        {
            if (delay)
                await Task.Delay(ChatHoverOpenDelay, token);
            if (vm.IsSelectingChats)
                return;
            reply = await vm.DataStore.ReadLatestChatReplyAsync(chat, token);
            if (chat.ListState is ChatListState.Working or ChatListState.NeedsYouNow)
                prompt = await vm.DataStore.ReadLastChatMessageAsync(chat, "user", withText: true, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is SqliteException or JsonException or IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("[Chat hover] Could not read the latest messages of {0}: {1}", chat.Id, ex.Message);
            unavailable = true;
        }

        if (token.IsCancellationRequested || !ReferenceEquals(card, _chatHoverCard))
            return;
        if (!row.IsEffectivelyVisible || !row.IsAttachedToVisualTree()
            || !row.IsPointerOver && !row.IsFocused && !ChatHoverCard.IsPointerOver)
        {
            DismissChatHoverPreview();
            return;
        }

        card.Refresh(reply, unavailable, prompt);
        ChatHoverCard.DataContext = card;
        ChatHoverPreview.PlacementTarget = row;
        ChatHoverPreview.IsOpen = true;
        UpdateChatHoverActivityTimer();
    }

    private void OnChatHoverChatChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, _chatHoverChat) || _chatHoverRow is not { } row || DataContext is not MainViewModel vm)
            return;
        if (e.PropertyName is nameof(Chat.ListState) or nameof(Chat.Title) or nameof(Chat.SidebarDetails))
            LoadChatHoverPreview(vm, row, delay: !ChatHoverPreview.IsOpen);
    }

    /// <summary>While the chat works, keeps the card's "now" line on the step it is taking.</summary>
    private void UpdateChatHoverActivityTimer()
    {
        var live = ChatHoverPreview.IsOpen
                   && _chatHoverCard?.State is ChatListState.Working or ChatListState.Background;
        if (!live)
        {
            _chatHoverActivityTimer?.Stop();
            return;
        }

        _chatHoverActivityTimer ??= new DispatcherTimer(ChatHoverActivityInterval, DispatcherPriority.Background, (_, _) =>
        {
            if (_chatHoverCard is { } card && ChatHoverPreview.IsOpen)
                card.ActivityText = ChatHoverCardViewModel.CurrentActivity(card.Chat);
            else
                _chatHoverActivityTimer?.Stop();
        });
        _chatHoverActivityTimer.Start();
    }

    private void OnChatListHoverExited(object? sender, RoutedEventArgs e) => ScheduleChatHoverClose();
    private void OnChatHoverTargetChanged(object? sender, EventArgs e) => DismissChatHoverPreview();

    private void ScheduleChatHoverClose()
    {
        if (_chatHoverRow is null)
            return;
        if (!ChatHoverPreview.IsOpen)
        {
            // Nothing shows yet, so there is no card to reach: forget the pending one.
            DismissChatHoverPreview();
            return;
        }

        _chatHoverCloseTimer ??= new DispatcherTimer(ChatHoverCloseGrace, DispatcherPriority.Normal, (_, _) =>
        {
            _chatHoverCloseTimer?.Stop();
            if (ChatHoverCard.IsPointerOver || _chatHoverRow?.IsPointerOver == true)
                return;
            DismissChatHoverPreview();
        });
        _chatHoverCloseTimer.Stop();
        _chatHoverCloseTimer.Start();
    }

    private void CancelChatHoverClose() => _chatHoverCloseTimer?.Stop();

    private void DismissChatHoverPreview()
    {
        _chatHoverCloseTimer?.Stop();
        _chatHoverActivityTimer?.Stop();
        CancelChatHoverRetarget();
        if (_chatHoverRow is not { } row)
            return;

        DisposeCancellationTokenSource(ref _chatHoverCancellation);
        row.PointerExited -= OnChatListHoverExited;
        row.LostFocus -= OnChatListHoverExited;
        row.DataContextChanged -= OnChatHoverTargetChanged;
        row.DetachedFromVisualTree -= OnChatHoverTargetChanged;
        if (_chatHoverChat is { } chat)
            chat.PropertyChanged -= OnChatHoverChatChanged;
        if (_chatHoverCard is { } card)
            card.Dismissed -= DismissChatHoverPreview;
        _chatHoverRow = null;
        _chatHoverChat = null;
        _chatHoverCard = null;
        ChatHoverPreview.IsOpen = false;
    }

    private void OnChatHoverPreviewClosed(object? sender, EventArgs e)
    {
        // Retargeting can close the old host while the next preview is being set up.
        Dispatcher.UIThread.Post(() =>
        {
            if (ChatHoverPreview.IsOpen || ChatHoverPreview.Child?.IsAttachedToVisualTree() == true)
                return;

            ChatHoverPreview.PlacementTarget = null;
            ChatHoverCard.DataContext = null;
        }, DispatcherPriority.Background);
    }
}
