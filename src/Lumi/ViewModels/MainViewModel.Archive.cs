using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Models;

namespace Lumi.ViewModels;

public partial class MainViewModel
{
    private int _archivedChatLoadLimit = ChatPageSize;

    public ObservableCollection<ChatGroup> ArchivedChatGroups { get; } = [];

    [ObservableProperty] private bool _isArchiveExpanded;
    [ObservableProperty] private bool _hasArchivedChats;
    [ObservableProperty] private bool _hasMoreArchivedChats;

    partial void OnIsArchiveExpandedChanged(bool value) => RebuildChatGroups();

    [RelayCommand]
    private void LoadMoreArchivedChats()
    {
        if (!HasMoreArchivedChats)
            return;
        _archivedChatLoadLimit += ChatPageSize;
        RebuildChatGroups();
    }

    [RelayCommand]
    private async Task ToggleChatArchive(Chat? chat)
    {
        if (chat is null || chat.IsCompanion || !_dataStore.Data.Chats.Contains(chat))
            return;

        // Like the sidebar's grouping, archiving keeps a parent and its sub-chats together.
        var root = _dataStore.FindChat(chat.ParentChatId) ?? chat;
        var archived = !root.IsArchived;
        SetChatFamilyArchived(root, archived);
        RefreshChatList();
        ProjectsVM.RefreshSelectedProjectChats();
        await _dataStore.SaveAsync();
    }

    private void SetChatFamilyArchived(Chat root, bool archived, System.Collections.Generic.IEnumerable<Chat>? children = null)
    {
        foreach (var member in (children ?? _dataStore.GetSubChats(root.Id)).Prepend(root))
        {
            if (archived)
                member.IsPinned = false;
            member.IsArchived = archived;
            _dataStore.MarkChatChanged(member);
        }
    }

    private void RevealArchivedChat(Chat chat)
    {
        if (!chat.IsArchived)
            return;

        var rootId = chat.ParentChatId ?? chat.Id;
        var parents = OrderedParents(SidebarFamilies(SelectedProjectFilter, archived: true),
            ChatFilter, ChatListGroupByStatus, _retainedStatusMatch).ToList();
        var index = parents.FindIndex(parent => parent.Id == rootId);
        _archivedChatLoadLimit = Math.Max(_archivedChatLoadLimit, index + 1);
        if (IsArchiveExpanded)
            RebuildChatGroups();
        else
            IsArchiveExpanded = true;
    }
}
