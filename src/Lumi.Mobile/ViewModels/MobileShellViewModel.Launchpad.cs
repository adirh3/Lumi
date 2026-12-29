using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>The PC's all-project summary, independent of which chat page the phone is showing.</summary>
public sealed class ChatInbox
{
    private readonly RemoteChatInbox _inbox;
    private readonly string _name;

    internal ChatInbox(RemoteChatInbox inbox, string name, Action<LaunchpadChatItem> open)
    {
        _inbox = inbox;
        _name = name;
        var firstUnread = inbox.Chats.FindIndex(static chat => !chat.IsWaiting);
        Chats = inbox.Chats.Select((chat, index) => new LaunchpadChatItem(chat, open) { StartsUnreadSection = index > 0 && index == firstUnread }).ToArray();
    }

    public bool HasChats => _inbox.TotalCount > 0;
    public bool HasWaiting => _inbox.WaitingCount > 0;
    public int RunningCount => _inbox.RunningCount;
    public int PausedCount => _inbox.PausedCount;
    public bool HasRunning => RunningCount > 0;
    public int ActivityCount => HasRunning ? RunningCount : PausedCount;
    /// <summary>The unread chats, as a badge counts them; null without any.</summary>
    public string? UnreadBadge => UnreadCount switch { <= 0 => null, > 9 => "9+", var count => $"{count}" };
    public int UnreadCount => _inbox.TotalCount - _inbox.WaitingCount;
    public string Label => _inbox.WaitingCount switch
    {
        0 => HasChats ? Strings.Get("InboxUnread", _inbox.TotalCount) : _name,
        1 => Strings.Get("InboxWaitingOne"),
        _ => Strings.Get("InboxWaitingMany", _inbox.WaitingCount)
    };
    public IReadOnlyList<LaunchpadChatItem> Chats { get; }
    public int MoreCount => Math.Max(0, _inbox.TotalCount - Chats.Count);
}

// The new chat's launchpad in the shell: what a phone opens over it (its sheets, the setups' speed dial, the chats that
// wait), Back out of those, and asking the PC.
public sealed partial class MobileShellViewModel
{
    /// <summary>What a new chat offers.</summary>
    public LaunchpadViewModel Launchpad { get; }

    /// <summary>
    /// A new chat says its setups need a newer PC when the PC sent none. A chat that already exists, as a sub-chat
    /// just started is, never asks the PC for them, so it says nothing, and neither does a PC that can't be reached.
    /// </summary>
    public bool ShowsSetupsUpdateNote => IsConnected && !Launchpad.HasNewChat && !Chat.HasChat;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayedNotifications))]
    [NotifyPropertyChangedFor(nameof(DrawerInboxName))]
    [NotifyPropertyChangedFor(nameof(RunningChatCount), nameof(PausedChatCount), nameof(ChatActivitySummary))]
    [NotifyPropertyChangedFor(nameof(ShowPauseAllChats), nameof(ShowResumeAllChats), nameof(IsNotificationInboxEmpty))]
    [NotifyPropertyChangedFor(nameof(NotificationChats), nameof(HasNotifications), nameof(HasUnreadChats))]
    [NotifyPropertyChangedFor(nameof(HasUnreadOverflow), nameof(UnreadOverflowText))]
    [NotifyPropertyChangedFor(nameof(CanPauseAllChats), nameof(CanResumeAllChats), nameof(HasChatActivity))]
    private ChatInbox? _drawerInbox;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayedNotifications))]
    [NotifyPropertyChangedFor(nameof(NotificationSheetTitle))]
    [NotifyPropertyChangedFor(nameof(ShowPauseAllChats), nameof(ShowResumeAllChats), nameof(IsNotificationInboxEmpty))]
    [NotifyPropertyChangedFor(nameof(NotificationChats), nameof(HasNotifications), nameof(HasUnreadChats))]
    [NotifyPropertyChangedFor(nameof(HasUnreadOverflow), nameof(UnreadOverflowText))]
    [NotifyPropertyChangedFor(nameof(CanPauseAllChats), nameof(CanResumeAllChats), nameof(HasChatActivity))]
    private bool _showDrawerInbox; // A new chat's waiting chats open in the same sheet. A desktop window has its own for them.

    [ObservableProperty] private string? _bulkChatPauseError;

    public IReadOnlyList<LaunchpadChatItem> DisplayedNotifications => ShowDrawerInbox ? DrawerInbox?.Chats ?? [] : Launchpad.NeedsYouItems;
    /// <summary>What the bell says while nothing waits. A desktop's window keeps the desktop's word when it switches computers.</summary>
    private string InboxName => Strings.Get(IsDesktopHub ? "Inbox" : "Notifications");

    public string DrawerInboxName
    {
        get
        {
            var name = DrawerInbox is { HasChats: true } inbox ? $"{InboxName}: {inbox.Label}" : InboxName;
            return ChatActivitySummary is { } summary ? $"{name} · {summary}" : name;
        }
    }
    public int RunningChatCount => DrawerInbox?.RunningCount ?? 0;
    public int PausedChatCount => DrawerInbox?.PausedCount ?? 0;
    public string? ChatActivitySummary => DrawerInbox is { ActivityCount: > 0 }
        ? Strings.Get("InboxActivitySummary", RunningChatCount, PausedChatCount) : null;
    public bool ShowPauseAllChats => ShowDrawerInbox && Client.SupportsBulkChatPause && RunningChatCount > 0;
    public bool ShowResumeAllChats => ShowDrawerInbox && Client.SupportsBulkChatPause && PausedChatCount > 0;
    public bool IsNotificationInboxEmpty => DisplayedNotifications.Count == 0 && !ShowPauseAllChats && !ShowResumeAllChats;
    public string NotificationSheetTitle => ShowDrawerInbox ? Strings.Get("Notifications") : Launchpad.NeedsYouLabel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(CanDragDrawer))]
    private bool _isNeedsYouSheetOpen;

    /// <summary>A launchpad sheet or the speed dial is open, which Back closes first.</summary>
    private bool IsLaunchpadSurfaceOpen => Launchpad.Editor.IsSheetOpen || IsNeedsYouSheetOpen || Launchpad.IsDialOpen;

    internal void ApplyNewChatExperience(RemoteNewChatExperience? experience)
    {
        Launchpad.Apply(experience);
        if (!Launchpad.HasNeedsYou && !ShowDrawerInbox)
            IsNeedsYouSheetOpen = false;
    }

    private void OnLaunchpadChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(LaunchpadViewModel.IsDialOpen) or nameof(LaunchpadStarterEditor.IsSheetOpen):
                OnPropertyChanged(nameof(CanGoBack));
                OnPropertyChanged(nameof(CanDragDrawer));
                break;
            case nameof(LaunchpadViewModel.HasNewChat):
                OnPropertyChanged(nameof(ShowsSetupsUpdateNote));
                break;
            case nameof(LaunchpadViewModel.NeedsYouLabel):
                OnPropertyChanged(nameof(NotificationSheetTitle));
                break;
            case nameof(LaunchpadViewModel.NeedsYouItems):
                OnPropertyChanged(nameof(DisplayedNotifications));
                OnPropertyChanged(nameof(NotificationChats));
                OnPropertyChanged(nameof(HasNotifications));
                OnPropertyChanged(nameof(IsNotificationInboxEmpty));
                break;
        }
    }

    /// <summary>The speed dial folds once the welcome gives way (a keyboard, the first message).</summary>
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(IsWelcomeVisible) && !IsWelcomeVisible)
            Launchpad.IsDialOpen = false;
    }

    [RelayCommand]
    private void OpenNeedsYou()
    {
        if (Launchpad.HasNeedsYou)
        {
            ShowDrawerInbox = false;
            RefreshNotificationTimes();
            IsNeedsYouSheetOpen = true;
        }
    }

    [RelayCommand]
    private void OpenDrawerInbox()
    {
        if (DrawerInbox is null)
            return;
        BulkChatPauseError = null;
        ShowDrawerInbox = true;
        RefreshNotificationTimes();
        if (IsDesktopHub)
            IsDrawerInboxOpen = !IsDrawerInboxOpen;
        else
            IsNeedsYouSheetOpen = true;
    }

    private void RefreshNotificationTimes()
    {
        foreach (var chat in DisplayedNotifications)
            chat.RefreshTime();
    }

    private async Task SetAllChatsPausedAsync(bool paused)
    {
        if (!IsConnected || !(IsNeedsYouSheetOpen || IsDrawerInboxOpen) || !(paused ? ShowPauseAllChats : ShowResumeAllChats))
            return;

        using var host = CreateHostRequest();
        BulkChatPauseError = null;
        var result = await SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.SetAllChatsPaused)
            .With("paused", paused.ToString()));
        if (!host.IsCancellationRequested && !result.Ok)
            BulkChatPauseError = result.Error ?? Strings.Get("ActionIncomplete");
    }

    internal void OpenWaitingChat(LaunchpadChatItem chat)
    {
        IsNeedsYouSheetOpen = false;
        CloseDrawerInbox();
        if (!IsPaired)
            return;

        if (chat.Summary is { } summary)
            _adoptedChatSummary = summary;
        OnChatActivated(chat.ChatId, chat.Title, null);
    }

    private void CloseLaunchpadSheets()
    {
        Launchpad.Close();
        IsNeedsYouSheetOpen = false;
    }

    /// <summary>
    /// Closes the topmost launchpad sheet, or the speed dial, for Back; true when one was open. A new setup's places go
    /// back to its form first.
    /// </summary>
    private bool DismissLaunchpadSheet()
    {
        if (!IsLaunchpadSurfaceOpen)
            return false;

        if (!Launchpad.Editor.IsSheetOpen || !Launchpad.Editor.GoBack())
            CloseLaunchpadSheets();
        return true;
    }

    /// <summary>Asks the PC; its next snapshot brings the row as it now is. True when the PC did what was asked.</summary>
    internal async Task<bool> SendLaunchpadCommandAsync(RemoteCommand command, bool reportFailure = true)
    {
        // A failure is said in the chat that asked, on the PC that answered, not in one opened meanwhile.
        var connection = Volatile.Read(ref _connectionGeneration);
        var surface = _transcriptSurfaceGeneration;
        var chatId = Chat.ChatId;
        RemoteCommandResult result;
        try
        {
            result = await SendCommandAsync(command);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Launchpad command '{command.Action}' failed: {ex}");
            result = new RemoteCommandResult { Error = Strings.Get("PcNoAnswer") };
        }

        if (!result.Ok && reportFailure
            && connection == Volatile.Read(ref _connectionGeneration)
            && surface == _transcriptSurfaceGeneration
            && Chat.ChatId == chatId)
        {
            Chat.ErrorText = result.Error ?? Strings.Get("PcNoAnswer");
        }

        return result.Ok;
    }
}
