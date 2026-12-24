using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class MobileShellViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingShare))]
    [NotifyPropertyChangedFor(nameof(PendingShareDescription))]
    [NotifyPropertyChangedFor(nameof(ShowListNewChat))]
    private MobileShareRequest? _pendingShare;

    public bool HasPendingShare => PendingShare is not null;

    public string PendingShareDescription => PendingShare?.Error is { Length: > 0 } error ? error
        : PendingShare?.Files.Count is > 0 and var count
        ? Strings.Get("ShareFilesToConversation", count)
        : Strings.Get("ShareTextToConversation");

    public void ReceiveShare(MobileShareRequest request)
    {
        if (!request.HasContent)
            return;

        _notificationSend = null;
        PendingShare = PendingShare?.Append(request) ?? request;
        _canAdoptDesktopActiveChat = false;
        IsNotificationsPromptOpen = false;
        while (Chat.DismissTopmostSheet()) { }
        ShowHome();
        if (IsPaired)
            IsNavigationOpen = true;
    }

    [RelayCommand]
    private void CancelShare() => PendingShare = null;

    [RelayCommand]
    private void OpenListedChat(ChatListItemViewModel? chat)
    {
        if (chat is null)
            return;

        // In the sidebar of a desktop window a click on the open parent folds its sub-chats, as a tree's rows do.
        if (chat is { IsSelected: true, HasSubChats: true } && HasDesktopSidebar && IsChatPage && !HasPendingShare)
            ChatList.ToggleSubChatsCommand.Execute(chat);
        else
            OnShareDestinationPicked(chat.Id, chat.Title, chat.LastModelUsed);
    }

    [RelayCommand]
    private void NewListedChat() => OnShareDestinationPicked(Guid.Empty, Strings.Get("NewChat"), null);

    private void OnShareDestinationPicked(Guid chatId, string title, string? model)
    {
        // Only the visible conversation list/search can choose a share's destination.
        var share = IsPaired && (IsSearchPage || IsNavigationOpen) ? PendingShare : null;
        if (share is not null)
            PendingShare = null;
        if (IsSearchPage)
            OnSearchResultActivated(chatId, title, model);
        else
            OnChatActivated(chatId, title, model);
        // ActivateChatAsync resets the draft synchronously, before its first network wait.
        if (share is not null)
            _ = StagePickedShareAsync(share);
    }

    private async Task StagePickedShareAsync(MobileShareRequest share)
    {
        using var request = CreateHostRequest();
        await Chat.StageShareAsync(share, request.Token);
    }
}
