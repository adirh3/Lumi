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

    private void OnConversationPicked(Guid chatId, string title, string? model)
    {
        var share = PendingShare;
        PendingShare = null;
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
