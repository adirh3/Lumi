using System.Collections;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// The PC's inbox as the desktop's own card shows it, for a desktop window that shows another computer. The phone's sheet
/// has the same chats.
/// </summary>
public sealed partial class MobileShellViewModel : IChatInbox
{
    /// <summary>The card beside the list is open. On a phone, <see cref="IsNeedsYouSheetOpen"/> is its sheet.</summary>
    [ObservableProperty] private bool _isDrawerInboxOpen;

    public void CloseDrawerInbox() => IsDrawerInboxOpen = false;

    public IEnumerable NotificationChats => DrawerInbox?.Chats ?? [];
    public bool HasNotifications => DrawerInbox is { HasChats: true };
    public bool HasUnreadOverflow => DrawerInbox is { MoreCount: > 0 };
    public string? UnreadOverflowText => DrawerInbox is { MoreCount: > 0 and var more } ? UIText.Format("Unread_MoreChats", more) : null;
    public bool HasUnreadChats => Client.SupportsMarkAllRead && DrawerInbox is { UnreadCount: > 0 };
    public bool CanPauseAllChats => ShowPauseAllChats;
    public bool CanResumeAllChats => ShowResumeAllChats;
    public bool HasChatActivity => CanPauseAllChats || CanResumeAllChats;

    ICommand IChatInbox.OpenUnreadChatCommand => OpenUnreadChatCommand;
    ICommand IChatInbox.MarkAllChatsReadCommand => MarkAllChatsReadCommand;
    ICommand IChatInbox.PauseAllChatsCommand => PauseAllChatsCommand;
    ICommand IChatInbox.ResumeAllChatsCommand => ResumeAllChatsCommand;

    [RelayCommand]
    private void OpenUnreadChat(LaunchpadChatItem? chat)
    {
        if (chat is not null)
            OpenWaitingChat(chat);
    }

    [RelayCommand]
    private Task PauseAllChatsAsync() => SetAllChatsPausedAsync(paused: true);

    [RelayCommand]
    private Task ResumeAllChatsAsync() => SetAllChatsPausedAsync(paused: false);

    [RelayCommand]
    private async Task MarkAllChatsReadAsync()
    {
        if (!IsConnected || !HasUnreadChats)
            return;

        using var host = CreateHostRequest();
        BulkChatPauseError = null;
        var result = await SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.MarkAllChatsRead));
        if (!host.IsCancellationRequested && !result.Ok)
            BulkChatPauseError = result.Error ?? Strings.Get("ActionIncomplete");
    }

    // An inbox opened while empty stays open; one that just emptied closes, as the desktop's does.
    partial void OnDrawerInboxChanged(ChatInbox? oldValue, ChatInbox? newValue)
    {
        if (oldValue is { HasChats: true } && newValue is null or { HasChats: false, ActivityCount: 0 })
            CloseDrawerInbox();
    }
}