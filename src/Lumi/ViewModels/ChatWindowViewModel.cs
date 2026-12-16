using System;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;

namespace Lumi.ViewModels;

public sealed partial class ChatWindowViewModel : ObservableObject, IDisposable
{
    private bool _isDisposed;
    private Chat? _renamingChat;
    private Chat? _pendingDeleteChat;
    /// <summary>How many sub-chats the open delete confirmation named.</summary>
    private int _pendingDeleteSubChatCount;

    public ChatWindowViewModel(ChatViewModel chatVM, MainViewModel? chatActions = null)
    {
        ChatVM = chatVM;
        ChatActions = chatActions;
        ChatVM.PropertyChanged += OnChatViewModelPropertyChanged;
    }

    public ChatViewModel ChatVM { get; }
    internal MainViewModel? ChatActions { get; set; }
    internal Action? ShowMainWindow { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenDialog))]
    private bool _isRenaming;
    [ObservableProperty] private string _renamingTitle = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenDialog))]
    private bool _isWorktreeDeleteDialogOpen;
    [ObservableProperty] private string _worktreeDeleteMessage = Loc.Dialog_DeleteWorktreeMessage;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenDialog))]
    private bool _isSubChatDeleteDialogOpen;
    [ObservableProperty] private string _subChatDeleteMessage = "";

    public bool HasOpenDialog => IsRenaming || IsWorktreeDeleteDialogOpen || IsSubChatDeleteDialogOpen;

    [RelayCommand]
    private void StartRenameChat(Chat? chat)
    {
        if (chat is null)
            return;
        _renamingChat = chat;
        RenamingTitle = chat.Title;
        IsRenaming = true;
    }

    [RelayCommand]
    private void CommitRenameChat()
    {
        if (_renamingChat is { } chat && ChatActions is { } actions)
            actions.RenameChat(chat, RenamingTitle);
        CancelRenameChat();
    }

    [RelayCommand]
    private void CancelRenameChat()
    {
        IsRenaming = false;
        _renamingChat = null;
        RenamingTitle = "";
    }

    [RelayCommand]
    private async Task DeleteChat(Chat? chat)
    {
        if (chat is null || ChatActions is not { } actions || actions.IsDeleteFamilyReserved(chat))
            return;

        if (actions.NeedsWorktreeDeleteConfirmation(chat))
        {
            _pendingDeleteChat = chat;
            _pendingDeleteSubChatCount = actions.DataStore.GetSubChats(chat.Id).Count;
            WorktreeDeleteMessage = actions.FormatWorktreeDeleteMessage(chat);
            IsWorktreeDeleteDialogOpen = true;
        }
        else if (actions.NeedsSubChatDeleteConfirmation(chat))
        {
            _pendingDeleteChat = chat;
            _pendingDeleteSubChatCount = actions.DataStore.GetSubChats(chat.Id).Count;
            SubChatDeleteMessage = actions.FormatSubChatDeleteMessage(chat);
            IsSubChatDeleteDialogOpen = true;
        }
        else
            await actions.DeleteChatKeepingWorktreeAsync(chat);
    }

    /// <summary>
    /// As in the main window, a family that changed while its delete confirmation was open is asked about again,
    /// as it is now, so a delete never takes more sub-chats than its confirmation named.
    /// </summary>
    private async Task<bool> AskAgainIfFamilyChangedAsync(Chat chat, MainViewModel actions)
    {
        if (actions.DataStore.GetSubChats(chat.Id).Count == _pendingDeleteSubChatCount)
            return false;

        IsWorktreeDeleteDialogOpen = false;
        IsSubChatDeleteDialogOpen = false;
        await DeleteChat(chat);
        return true;
    }

    [RelayCommand]
    private async Task ConfirmDeleteWithWorktree()
    {
        if (_pendingDeleteChat is not { } chat || ChatActions is not { } actions
            || actions.IsDeleteFamilyReserved(chat) || await AskAgainIfFamilyChangedAsync(chat, actions))
            return;
        CancelDeleteWorktreeDialog();
        await actions.DeleteChatWithWorktreeAsync(chat);
    }

    [RelayCommand]
    private async Task ConfirmDeleteWithoutWorktree()
    {
        if (_pendingDeleteChat is not { } chat || ChatActions is not { } actions
            || actions.IsDeleteFamilyReserved(chat) || await AskAgainIfFamilyChangedAsync(chat, actions))
            return;
        CancelDeleteWorktreeDialog();
        await actions.DeleteChatKeepingWorktreeAsync(chat);
    }

    [RelayCommand]
    private void CancelDeleteWorktreeDialog()
    {
        _pendingDeleteChat = null;
        IsWorktreeDeleteDialogOpen = false;
    }

    [RelayCommand]
    private async Task ConfirmDeleteSubChats()
    {
        if (_pendingDeleteChat is not { } chat || ChatActions is not { } actions
            || actions.IsDeleteFamilyReserved(chat) || await AskAgainIfFamilyChangedAsync(chat, actions))
            return;
        CancelDeleteSubChatsDialog();
        await actions.DeleteChatKeepingWorktreeAsync(chat);
    }

    [RelayCommand]
    private void CancelDeleteSubChatsDialog()
    {
        _pendingDeleteChat = null;
        IsSubChatDeleteDialogOpen = false;
    }

    [RelayCommand]
    private async Task CreateSubChat(Chat? chat)
    {
        ShowMainWindow?.Invoke();
        if (ChatActions is { } actions)
            await actions.CreateSubChatCommand.ExecuteAsync(chat);
    }

    [RelayCommand]
    private async Task DuplicateChat(Chat? chat)
    {
        ShowMainWindow?.Invoke();
        if (ChatActions is { } actions)
            await actions.DuplicateChatCommand.ExecuteAsync(chat);
    }

    [RelayCommand]
    private void ManageTags()
    {
        ShowMainWindow?.Invoke();
        ChatActions?.ChatTagsVM.OpenManagerCommand.Execute(null);
    }

    /// <summary>Opens a "Fix with Lumi" chat; a detached window hands it to the main window.</summary>
    internal Func<McpRepairRequest, Task>? McpRepairHandler { get; set; }

    internal Task StartMcpRepairChatAsync(McpRepairRequest request)
        => McpRepairHandler?.Invoke(request)
           ?? Task.FromException(new InvalidOperationException(Loc.Connector_RepairStartFailed));

    public string WindowTitle
    {
        get
        {
            var title = ChatVM.CurrentChatTitle;
            return string.IsNullOrWhiteSpace(title) ? Loc.Sidebar_NewChat : title;
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        McpRepairHandler = null;
        ShowMainWindow = null;
        ChatActions = null;
        ChatVM.PropertyChanged -= OnChatViewModelPropertyChanged;
    }

    private void OnChatViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ChatViewModel.CurrentChatTitle) or nameof(ChatViewModel.CurrentChat))
            OnPropertyChanged(nameof(WindowTitle));
    }
}
