using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;

namespace Lumi.ViewModels;

public partial class MainViewModel
{
    private readonly HashSet<Guid> _selectedChatIds = [];
    private Guid? _chatSelectionAnchor;
    private bool _changingSelectedChats;

    [ObservableProperty] private bool _isSelectingChats;
    [ObservableProperty] private string? _chatSelectionError;
    [ObservableProperty] private bool _isApplyingChatSelection;

    public int SelectedChatCount => _selectedChatIds.Count;
    public bool HasSelectedChats => SelectedChatCount > 0;
    public string ChatSelectionCountText => string.Format(Loc.Culture, Loc.Get("ChatSelection_Count"), SelectedChatCount);
    public string ChatSelectionAllText => string.Format(Loc.Culture, Loc.Get("ChatSelection_All"), MatchingSelectionChats().Count());
    public event Action? ChatMultiSelectionChanged;

    internal bool IsChatSelected(Guid id) => _selectedChatIds.Contains(id);

    private IEnumerable<Chat> ChatSelectionRows()
    {
        foreach (var group in ChatGroups.Concat(IsArchiveExpanded ? ArchivedChatGroups : []))
            foreach (var chat in group.Chats)
                yield return chat;
    }

    private IEnumerable<Chat> MatchingSelectionChats() => _dataStore.Data.Chats.Where(chat =>
        !chat.IsCompanion && (!chat.IsArchived || IsArchiveExpanded)
        && !IsOutsideProjectFilter(chat.ProjectId) && ChatFilter.Matches(chat));

    internal void SelectChat(Chat chat, bool range, bool additive)
    {
        if (IsApplyingChatSelection || chat.IsCompanion || !_dataStore.Data.Chats.Contains(chat))
            return;
        IsSelectingChats = true;
        ChatSelectionError = null;
        var rows = ChatSelectionRows().ToList();
        var anchor = rows.FindIndex(row => row.Id == _chatSelectionAnchor);
        var target = rows.FindIndex(row => row.Id == chat.Id);
        if (range && anchor >= 0 && target >= 0)
        {
            if (!additive)
                _selectedChatIds.Clear();
            foreach (var row in rows.Skip(Math.Min(anchor, target)).Take(Math.Abs(target - anchor) + 1))
                _selectedChatIds.Add(row.Id);
        }
        else
        {
            if (!_selectedChatIds.Add(chat.Id))
                _selectedChatIds.Remove(chat.Id);
            _chatSelectionAnchor = chat.Id;
        }
        NotifyChatMultiSelection();
    }

    [RelayCommand]
    private void BeginChatSelection() => IsSelectingChats = true;

    [RelayCommand]
    private void SelectAllMatchingChats()
    {
        if (IsApplyingChatSelection)
            return;
        IsSelectingChats = true;
        _selectedChatIds.UnionWith(MatchingSelectionChats().Select(chat => chat.Id));
        NotifyChatMultiSelection();
    }

    [RelayCommand]
    private void CancelChatSelection()
    {
        _selectedChatIds.Clear();
        _chatSelectionAnchor = null;
        ChatSelectionError = null;
        IsSelectingChats = false;
        NotifyChatMultiSelection();
    }

    partial void OnIsSelectingChatsChanged(bool value) => NotifyChatMultiSelection();

    private void NotifyChatMultiSelection()
    {
        _selectedChatIds.IntersectWith(_dataStore.Data.Chats.Select(chat => chat.Id));
        OnPropertyChanged(nameof(SelectedChatCount));
        OnPropertyChanged(nameof(HasSelectedChats));
        OnPropertyChanged(nameof(ChatSelectionCountText));
        OnPropertyChanged(nameof(ChatSelectionAllText));
        ChatMultiSelectionChanged?.Invoke();
    }

    private Chat[] SelectedChats() => _dataStore.Data.Chats
        .Where(chat => !chat.IsCompanion && _selectedChatIds.Contains(chat.Id)).ToArray();

    private Chat[] SelectedChatRoots()
    {
        var chatsById = _dataStore.Data.Chats.ToDictionary(chat => chat.Id);
        return SelectedChats().Select(chat => chat.ParentChatId is { } id
            && chatsById.TryGetValue(id, out var parent) ? parent : chat).Distinct().ToArray();
    }

    [RelayCommand]
    private Task ArchiveSelectedChats() => SetSelectedChatsArchived(true);

    [RelayCommand]
    private Task RestoreSelectedChats() => SetSelectedChatsArchived(false);

    private Task SetSelectedChatsArchived(bool archived) => ChangeSelectedChats(() =>
    {
        var children = _dataStore.Data.Chats.ToLookup(chat => chat.ParentChatId);
        foreach (var root in SelectedChatRoots())
            SetChatFamilyArchived(root, archived, children[root.Id]);
    });

    [RelayCommand]
    private Task PinSelectedChats() => SetSelectedChatsPinned(true);

    [RelayCommand]
    private Task UnpinSelectedChats() => SetSelectedChatsPinned(false);

    private Task SetSelectedChatsPinned(bool pinned) => ChangeSelectedChats(() =>
    {
        foreach (var chat in SelectedChatRoots())
        {
            chat.IsPinned = pinned;
            _dataStore.MarkChatChanged(chat);
        }
    });

    [RelayCommand]
    private Task TagSelectedChats(ChatTag? tag)
    {
        if (tag is not null && !_dataStore.Data.ChatTags.Contains(tag))
            throw new ArgumentException("The tag is not part of this data store.", nameof(tag));
        return ChangeSelectedChats(() =>
        {
            foreach (var chat in SelectedChats())
            {
                chat.TagId = tag?.Id;
                chat.Tag = tag;
                _dataStore.MarkChatChanged(chat);
            }
        });
    }

    [RelayCommand]
    private Task MoveSelectedChats(Project? project)
    {
        if (project is not null && !_dataStore.Data.Projects.Contains(project))
            throw new ArgumentException("The project is not part of this data store.", nameof(project));
        var selected = SelectedChats();
        var selectedIds = selected.Select(chat => chat.Id).ToHashSet();
        var roots = selected.Where(chat => chat.ParentChatId is not { } parent
            || !selectedIds.Contains(parent)).ToArray();
        var chatsById = _dataStore.Data.Chats.ToDictionary(chat => chat.Id);
        var children = _dataStore.Data.Chats.ToLookup(chat => chat.ParentChatId);
        if (roots.Any(chat => !_chatSessionStore.CanMoveChatToProject(chat, project?.Id, children[chat.Id])))
        {
            ChatSelectionError = Loc.Get("ChatSelection_MoveBusy");
            return Task.CompletedTask;
        }
        return ChangeSelectedChats(() =>
        {
            foreach (var chat in roots)
                if (!_chatSessionStore.TryMoveChatToProject(chat, project?.Id, children[chat.Id],
                    chat.ParentChatId is { } id ? chatsById.GetValueOrDefault(id) : null))
                    throw new InvalidOperationException("A chat became reserved while moving the selection.");
        });
    }

    private async Task ChangeSelectedChats(Action change)
    {
        if (!HasSelectedChats || IsApplyingChatSelection)
            return;
        IsApplyingChatSelection = true;
        ChatSelectionError = null;
        _changingSelectedChats = true;
        try
        {
            try
            {
                change();
            }
            finally
            {
                _changingSelectedChats = false;
            }
            await _dataStore.SaveAsync();
            CancelChatSelection();
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            System.Diagnostics.Trace.TraceError("[Chat] Could not save the selected chat changes: {0}", error);
            ChatSelectionError = string.Format(Loc.Culture, Loc.Get("Share_SaveFailed"), error.Message);
        }
        finally
        {
            IsApplyingChatSelection = false;
            RefreshLoadedChatList();
            ProjectsVM.RefreshSelectedProjectChats();
        }
    }
}
