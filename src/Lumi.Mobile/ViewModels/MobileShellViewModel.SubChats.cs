using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

// Sub-chats as the PC nests them. A chat's actions and its details start one (the PC creates it at once, as its own
// menus do) or move one back to the top level, and an open sub-chat names its parent in its header; its details open it.
public sealed partial class MobileShellViewModel
{
    public bool SupportsSubChats => Client.SupportsSubChats;

    // ── The long-pressed chat ────────────────────────────────────────────────────────────────

    /// <summary>Every chat but My Lumi starts a sub-chat; a sub-chat starts one beside it, under the same parent.</summary>
    public bool CanStartSubChatFromActionChat => SupportsSubChats && ActionChat is { IsCompanion: false };

    public bool CanPromoteActionChat => SupportsSubChats && ActionChat is { IsSubChat: true };

    /// <summary>A sub-chat stays under its parent, so it is never pinned.</summary>
    public bool CanPinActionChat => ActionChat is { IsSubChat: false, IsCompanion: false };

    [RelayCommand(CanExecute = nameof(CanManageActionChat))]
    private async Task StartSubChatFromActionChatAsync()
    {
        if (ActionChat is not { } chat)
            return;

        if (await SendChatActionAsync(new RemoteCommand(RemoteProtocol.Actions.CreateSubChat)
                .With("chatId", chat.Id.ToString())) is { Ok: true, ChatId: { } subChatId })
        {
            IsChatActionsOpen = false;
            OpenNewSubChat(subChatId, chat);
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageActionChat))]
    private async Task PromoteActionChatAsync()
    {
        if (ActionChat is not { } chat)
            return;

        if (await RunChatActionAsync(new RemoteCommand(RemoteProtocol.Actions.PromoteSubChat)
                .With("chatId", chat.Id.ToString())))
        {
            IsChatActionsOpen = false;
            MoveToTopLevel(chat.Id);
        }
    }

    // ── The open chat ────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpenChatSubChat))]
    [NotifyPropertyChangedFor(nameof(CanPromoteOpenChat))]
    [NotifyPropertyChangedFor(nameof(SubChatOrigin))]
    private Guid? _openChatParentId;

    /// <summary>The open chat's parent when it is a sub-chat: the header names it, and the chat's details open it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OpenChatParentLabel))]
    [NotifyPropertyChangedFor(nameof(SubChatOrigin))]
    private string? _openChatParentTitle;

    public bool IsOpenChatSubChat => OpenChatParentId is not null;

    public string OpenChatParentLabel => Strings.Get("SubChatOf", OpenChatParentTitle ?? Strings.Get("Chat"));

    public bool CanStartSubChatFromOpenChat => SupportsSubChats && CanManageOpenChat && !Chat.IsCompanion;

    public bool CanPromoteOpenChat => SupportsSubChats && IsOpenChatSubChat;

    /// <summary>Follows the open chat's row, as when the chat moves to the top level or its parent is renamed.</summary>
    private void RefreshOpenChatFamily()
    {
        var summary = CanManageOpenChat ? OpenChatSummary : null;
        if (summary is not null)
            _adoptedChatSummary = summary;
        OpenChatParentId = summary?.ParentChatId;
        OpenChatParentTitle = summary?.ParentChatTitle;
    }

    [RelayCommand]
    private void OpenParentChat()
    {
        if (OpenChatParentId is not { } parentId)
            return;

        Chat.IsRunSettingsSheetOpen = false;
        OpenLinkedChat(parentId);
    }

    [RelayCommand]
    private async Task StartSubChatFromOpenChatAsync()
    {
        if (!CanStartSubChatFromOpenChat || OpenChatRow() is not { } chat)
            return;

        Chat.IsRunSettingsSheetOpen = false;
        await StartSubChatAsync(chat);
    }

    [RelayCommand]
    private async Task StartSubChatAsync(ChatListItemViewModel? chat)
    {
        if (chat is null || !IsConnected)
            return;

        var surface = _transcriptSurfaceGeneration;
        var connection = Volatile.Read(ref _connectionGeneration);
        var result = await SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.CreateSubChat)
            .With("chatId", chat.Id.ToString()));
        // Leaving the open chat meanwhile (for another chat, the list or another PC) keeps the phone there; the
        // sub-chat waits in the list.
        if (connection != Volatile.Read(ref _connectionGeneration) || surface != _transcriptSurfaceGeneration
            || Page != MobilePage.Chat || IsTranscriptCovered)
            return;

        if (result is { Ok: true, ChatId: { } subChatId })
            OpenNewSubChat(subChatId, chat);
        else
            Chat.ErrorText = result.Error ?? Strings.Get("ActionIncomplete");
    }

    [RelayCommand]
    private async Task PromoteOpenChatAsync()
    {
        if (!CanPromoteOpenChat)
            return;

        Chat.IsRunSettingsSheetOpen = false;
        await PromoteAsync(Chat.ChatId);
    }

    [RelayCommand]
    private Task PromoteChatAsync(ChatListItemViewModel? chat) =>
        chat is null || !IsConnected ? Task.CompletedTask : PromoteAsync(chat.Id);

    private async Task PromoteAsync(Guid chatId)
    {
        var open = Chat.ChatId;
        var result = await SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.PromoteSubChat)
            .With("chatId", chatId.ToString()));
        if (result.Ok)
            MoveToTopLevel(chatId);
        else if (Chat.ChatId == open)
            Chat.ErrorText = result.Error ?? Strings.Get("ActionIncomplete");
    }

    /// <summary>
    /// Opens a sub-chat the PC just started in <paramref name="from"/>'s family. Its row shows under the parent at once
    /// and the family moves up, as the PC lists it, until the PC's own list arrives.
    /// </summary>
    private void OpenNewSubChat(Guid subChatId, ChatListItemViewModel from)
    {
        var title = Strings.Get("NewSubChat");
        var created = new RemoteChat
        {
            Id = subChatId,
            Title = title,
            ProjectId = from.ProjectId,
            ProjectName = from.ProjectName,
            AgentId = from.AgentId,
            AgentName = from.AgentName,
            AgentGlyph = from.AgentGlyph,
            LastModelUsed = from.LastModelUsed,
            UpdatedAt = DateTimeOffset.Now,
            ParentChatId = from.ParentChatId ?? from.Id,
            ParentChatTitle = from.ParentChatId is null ? from.Title : from.ParentChatTitle
        };
        ChatList.PromoteChat(created, isNewChat: true);
        _adoptedChatSummary = created;
        OnChatActivated(subChatId, title, from.LastModelUsed);
    }

    /// <summary>Shows a sub-chat the PC moved to the top level as one at once, until the PC's list arrives with it.</summary>
    private void MoveToTopLevel(Guid chatId)
    {
        ChatList.SetTopLevel(chatId);
        SearchChatList.SetTopLevel(chatId);
        if (_adoptedChatSummary is { } adopted && adopted.Id == chatId)
        {
            adopted.ParentChatId = null;
            adopted.ParentChatTitle = null;
        }
        RefreshOpenChatFamily();
    }
}
