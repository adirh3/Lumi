using System.Collections.Immutable;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;

namespace Lumi.ViewModels;

// Also the order of the groups when the sidebar is grouped by status.
internal enum ChatFilterStatus { NeedsYou, Working, Unread, Read }

internal sealed class ChatFilterCounts
{
    public Dictionary<Guid, int> Projects { get; } = [];
    public Dictionary<Guid, int> Tags { get; } = [];
    public Dictionary<ChatFilterStatus, int> Statuses { get; } = [];
}

internal readonly record struct ChatListFilter(ImmutableArray<Guid> TagIds = default, ChatFilterStatus? Status = null)
{
    // Previews and Back/Forward keep their own selection, in the order shown in the header.
    internal bool HasTags => !TagIds.IsDefaultOrEmpty;
    internal bool IncludesTag(Guid id) => TagIds.AsSpan().Contains(id);
    internal bool MatchesTag(Chat chat) => !HasTags || chat.TagId is { } id && IncludesTag(id);

    public bool Equals(ChatListFilter other) =>
        Status == other.Status && TagIds.AsSpan().SequenceEqual(other.TagIds.AsSpan());

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Status);
        foreach (var id in TagIds.AsSpan())
            hash.Add(id);
        return hash.ToHashCode();
    }

    internal static ChatFilterStatus StatusOf(Chat chat) => chat.ListState switch
    {
        ChatListState.NeedsYouNow or ChatListState.ReplyNeedsInput => ChatFilterStatus.NeedsYou,
        ChatListState.Working or ChatListState.Background or ChatListState.Paused => ChatFilterStatus.Working,
        ChatListState.Unread => ChatFilterStatus.Unread,
        _ => ChatFilterStatus.Read
    };

    internal static string Label(ChatFilterStatus status) => status switch
    {
        ChatFilterStatus.NeedsYou => Loc.Get("NeedsYou_Title"),
        ChatFilterStatus.Working => Loc.Get("ChatHover_StateWorking"),
        ChatFilterStatus.Unread => Loc.Get("ChatFilter_Unread"),
        ChatFilterStatus.Read => Loc.Get("ChatFilter_Read"),
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    internal ChatListFilter Toggle(ChatTag tag) => this with
    {
        TagIds = !HasTags ? [tag.Id] : IncludesTag(tag.Id) ? TagIds.Remove(tag.Id) : TagIds.Add(tag.Id)
    };

    internal ChatListFilter Toggle(ChatFilterStatus status) => this with { Status = Status == status ? null : status };

    internal bool Matches(Chat chat) => MatchesTag(chat) && (Status is null || StatusOf(chat) == Status);
}

public partial class MainViewModel
{
    private ChatListFilter _chatFilter;
    private Guid? _retainedStatusMatch;
    private bool _filterRefreshQueued;
    [ObservableProperty] private bool _chatListGroupByStatus;

    internal ChatListFilter ChatFilter => _chatFilter;
    internal IReadOnlyList<ChatTag> FilterTags => !ChatFilter.HasTags ? [] :
        ChatFilter.TagIds.Select(id => ChatTagsVM.Tags.FirstOrDefault(t => t.Id == id)).OfType<ChatTag>().ToArray();
    internal bool HasChatFilters => ChatFilter != default;
    public bool ShowChatFilterEmpty => HasChatFilters && ChatGroups.Count == 0;
    internal event Action? ChatFilterCountsChanged;

    internal void SetChatFilter(ChatListFilter filter)
    {
        // A saved navigation entry may include tags that have since been deleted.
        if (filter.HasTags)
            filter = filter with { TagIds = filter.TagIds.RemoveAll(id => !ChatTagsVM.Tags.Any(t => t.Id == id)) };
        if (!HasChatFilters && filter != default)
            RememberShelfPlace(SelectedProjectFilter);
        if (!SetProperty(ref _chatFilter, filter, nameof(ChatFilter)))
            return;

        _retainedStatusMatch = null;
        RebuildChatGroups();
        if (SelectedNavIndex == 0 && !_isRevealingChat)
            QueueNavigationRecord();
    }

    [RelayCommand]
    private void ClearChatFilters() => SetChatFilter(default);

    partial void OnChatListGroupByStatusChanged(bool value)
    {
        _dataStore.Data.Settings.ChatListGroupByStatus = value;
        _ = _dataStore.SaveAsync();
        RebuildChatGroups();
    }

    private void OnFilterTagsChanged(Guid tagId, object? source)
    {
        if (ChatFilter.IncludesTag(tagId))
            SetChatFilter(ChatFilter);
        OnPropertyChanged(nameof(FilterTags));
    }

    // Opening a result marks it read. Let it stay under the pointer until the reader moves on;
    // the counts always reflect its actual state, never this temporary exception.
    private void KeepOpenedResult(Chat? chat)
    {
        if (ChatFilter.Status is null || _retainedStatusMatch == chat?.Id)
            return;
        var previous = _retainedStatusMatch;
        _retainedStatusMatch = chat is { ListState: ChatListState.Unread or ChatListState.ReplyNeedsInput }
            && ChatFilter.Matches(chat) ? chat.Id : null;
        if (previous is not null && previous != _retainedStatusMatch)
            QueueChatFilterRefresh();
    }

    private void QueueChatFilterRefresh()
    {
        if (_filterRefreshQueued)
            return;
        _filterRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _filterRefreshQueued = false;
            if (!_isDisposed)
                RebuildChatGroups();
        }, DispatcherPriority.Loaded);
    }

    // Each tag counts its own matches. Projects and statuses count the union of selected tags.
    // Count chats, not the parents shown for context, including matches beyond the loaded page.
    internal ChatFilterCounts GetChatFilterCounts()
    {
        var counts = new ChatFilterCounts();
        foreach (var chat in _dataStore.Data.Chats)
        {
            if (chat.IsCompanion)
                continue;
            // Project pills normally show unread replies. While filtering they show matches instead.
            if (chat.ProjectId is { } project && (HasChatFilters ? ChatFilter.Matches(chat) : chat.HasUnreadMessages))
                counts.Projects[project] = counts.Projects.GetValueOrDefault(project) + 1;
            if (IsOutsideProjectFilter(chat.ProjectId))
                continue;
            var status = ChatListFilter.StatusOf(chat);
            if (ChatFilter.MatchesTag(chat))
                counts.Statuses[status] = counts.Statuses.GetValueOrDefault(status) + 1;
            if (chat.TagId is { } tag && (ChatFilter.Status is null || status == ChatFilter.Status))
                counts.Tags[tag] = counts.Tags.GetValueOrDefault(tag) + 1;
        }
        return counts;
    }

    // Both filters must match the same chat. Keep its family together, even when folded.
    private static ChatFilterStatus? FamilyStatus(ChatFamilies families, Chat root, ChatListFilter filter, Guid? retained)
    {
        ChatFilterStatus? result = null;
        Consider(root);
        foreach (var child in families.SubChatsOf(root))
            Consider(child);
        return result;

        void Consider(Chat chat)
        {
            if (!filter.MatchesTag(chat))
                return;
            var status = ChatListFilter.StatusOf(chat);
            if (filter.Status is { } wanted)
            {
                // Reading a result must not move it to a different group or off the loaded page.
                if (status == wanted || chat.Id == retained)
                    result = wanted;
            }
            else if (result is null || status < result)
                result = status;
        }
    }
}
