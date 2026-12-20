using System.Collections;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// The PC's inbox for the desktop's own card: beside the list in a desktop window that shows another computer, in a sheet
/// on a phone, where a new chat's own waiting chats open in it too.
/// </summary>
public sealed partial class MobileShellViewModel : IChatInbox
{
    /// <summary>The card beside the list is open. On a phone, <see cref="IsNeedsYouSheetOpen"/> is its sheet.</summary>
    [ObservableProperty] private bool _isDrawerInboxOpen;

    public void CloseDrawerInbox() => IsDrawerInboxOpen = false;

    public IEnumerable NotificationChats => DisplayedNotifications;
    public bool HasNotifications => DisplayedNotifications.Count > 0;
    public bool HasUnreadOverflow => ShowDrawerInbox && DrawerInbox is { MoreCount: > 0 };
    public string? UnreadOverflowText => HasUnreadOverflow ? UIText.Format("Unread_MoreChats", DrawerInbox!.MoreCount) : null;
    public bool HasUnreadChats => ShowDrawerInbox && Client.SupportsMarkAllRead && DrawerInbox is { UnreadCount: > 0 };
    public bool CanPauseAllChats => ShowPauseAllChats;
    public bool CanResumeAllChats => ShowResumeAllChats;
    public bool HasChatActivity => CanPauseAllChats || CanResumeAllChats;

    ICommand IChatInbox.OpenUnreadChatCommand => OpenUnreadChatCommand;
    ICommand? IChatInbox.ShowAllUnreadChatsCommand => SupportsChatFilters ? ShowAllUnreadChatsCommand : null;
    ICommand IChatInbox.MarkAllChatsReadCommand => MarkAllChatsReadCommand;
    ICommand IChatInbox.PauseAllChatsCommand => PauseAllChatsCommand;
    ICommand IChatInbox.ResumeAllChatsCommand => ResumeAllChatsCommand;

    [RelayCommand]
    private void OpenUnreadChat(LaunchpadChatItem? chat)
    {
        if (chat is not null)
            OpenWaitingChat(chat);
    }

    /// <summary>Narrows the list to the unread chats of every project. None of them opens, so all of them stay unread.</summary>
    [RelayCommand]
    private void ShowAllUnreadChats()
    {
        IsNeedsYouSheetOpen = false;
        CloseDrawerInbox();
        IsProjectPickerOpen = false;
        _chatFilter = new(Status: ChatFilterStatus.Unread, GroupByStatus: _chatFilter.GroupByStatus);
        CommitProjectPick(null, syncDraft: false);
        // Folding the phone can have put the chat over the list since the bell was tapped.
        IsNavigationOpen = true;
    }

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private Task PauseAllChatsAsync() => SetAllChatsPausedAsync(paused: true);

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private Task ResumeAllChatsAsync() => SetAllChatsPausedAsync(paused: false);

    [RelayCommand(CanExecute = nameof(IsConnected))]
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