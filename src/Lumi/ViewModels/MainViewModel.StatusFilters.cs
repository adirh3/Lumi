using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;

namespace Lumi.ViewModels;

public partial class MainViewModel
{
    private Guid? _retainedFilteredChatId;
    private bool _isRebuildingChatGroups;

    [ObservableProperty]
    private string? _selectedStatusFilter;

    [ObservableProperty]
    private bool _isGroupedByStatus;

    [ObservableProperty]
    private int _needsYouStatusCount;

    [ObservableProperty]
    private int _workingStatusCount;

    [ObservableProperty]
    private int _unreadStatusCount;

    [ObservableProperty]
    private int _readStatusCount;

    public bool HasActiveStatusFilter => SelectedStatusFilter is not null;
    public bool IsNeedsYouFilterActive => SelectedStatusFilter == RemoteChatStatusFilters.NeedsYou;
    public bool IsWorkingFilterActive => SelectedStatusFilter == RemoteChatStatusFilters.Working;
    public bool IsUnreadFilterActive => SelectedStatusFilter == RemoteChatStatusFilters.Unread;
    public bool IsReadFilterActive => SelectedStatusFilter == RemoteChatStatusFilters.Read;

    public bool ShowNeedsYouFilterPill => NeedsYouStatusCount > 0 || IsNeedsYouFilterActive;
    public bool ShowWorkingFilterPill => WorkingStatusCount > 0 || IsWorkingFilterActive;
    public bool ShowUnreadFilterPill => UnreadStatusCount > 0 || IsUnreadFilterActive;
    public bool ShowReadFilterPill => ReadStatusCount > 0 || IsReadFilterActive;

    public bool ShowChatStatusFilterBar
        => NeedsYouStatusCount + WorkingStatusCount + UnreadStatusCount + ReadStatusCount > 0
           || HasActiveStatusFilter
           || IsGroupedByStatus;

    public bool ShowMyLumiRow
        => MyLumi is { ShowRow: true }
           && (!HasActiveStatusFilter
               || (!SelectedProjectFilter.HasValue && MatchesActiveStatusFilter(MyLumi.Chat)));

    public bool ShowEmptyStatusFilterState
        => HasActiveStatusFilter && ChatGroups.Count == 0 && !ShowMyLumiRow;

    public string GroupByStatusTooltip
        => IsGroupedByStatus ? Loc.ChatStatus_GroupByDate : Loc.ChatStatus_GroupByStatus;

    public string NeedsYouFilterTooltip
        => $"{Loc.ChatStatus_FilterTooltip_NeedsYou} ({NeedsYouStatusCount})";

    public string WorkingFilterTooltip
        => $"{Loc.ChatStatus_FilterTooltip_Working} ({WorkingStatusCount})";

    public string UnreadFilterTooltip
        => $"{Loc.ChatStatus_FilterTooltip_Unread} ({UnreadStatusCount})";

    public string ReadFilterTooltip
        => $"{Loc.ChatStatus_FilterTooltip_Read} ({ReadStatusCount})";

    partial void OnSelectedStatusFilterChanged(string? value)
    {
        var normalized = RemoteChatStatusFilters.Normalize(value);
        if (!string.Equals(value, normalized, StringComparison.Ordinal))
        {
            SelectedStatusFilter = normalized;
            return;
        }

        _retainedFilteredChatId = null;
        NotifyStatusFilterActiveProperties();
        RebuildChatGroups();
    }

    partial void OnIsGroupedByStatusChanged(bool value)
    {
        _dataStore.Data.Settings.ChatListGroupByStatus = value;
        _ = _dataStore.SaveAsync();
        OnPropertyChanged(nameof(GroupByStatusTooltip));
        OnPropertyChanged(nameof(ShowChatStatusFilterBar));
        RebuildChatGroups();
    }

    [RelayCommand]
    private void ToggleStatusFilter(string? status)
    {
        var normalized = RemoteChatStatusFilters.Normalize(status);
        SelectedStatusFilter = string.Equals(SelectedStatusFilter, normalized, StringComparison.Ordinal)
            ? null
            : normalized;
    }

    [RelayCommand]
    private void ClearStatusFilter() => SelectedStatusFilter = null;

    [RelayCommand]
    private void ToggleGroupByStatus() => IsGroupedByStatus = !IsGroupedByStatus;

    [RelayCommand]
    private void ShowAllUnreadChats()
    {
        IsUnreadPanelOpen = false;
        if (SelectedProjectFilter.HasValue)
        {
            _isRevealingChat = true;
            try
            {
                SelectedProjectFilter = null;
            }
            finally
            {
                _isRevealingChat = false;
            }
        }

        SelectedStatusFilter = RemoteChatStatusFilters.Unread;
    }

    internal static string ClassifyChatStatus(Chat chat)
        => RemoteChatStatusFilters.Classify(
            isAwaitingInput: chat.IsAwaitingInput,
            isAwaitingApproval: chat.IsAwaitingApproval,
            isPaused: chat.IsPaused,
            isRunning: chat.IsRunning,
            hasUnreadMessages: chat.HasUnreadMessages,
            replyAwaitsInput: chat.ReplyAwaitsInput,
            isSessionActive: chat.IsSessionActive);

    private static string StatusGroupLabel(string statusKey) => statusKey switch
    {
        RemoteChatStatusFilters.NeedsYou => Loc.ChatStatus_NeedsYou,
        RemoteChatStatusFilters.Working => Loc.ChatStatus_Working,
        RemoteChatStatusFilters.Unread => Loc.ChatStatus_Unread,
        _ => Loc.ChatStatus_Read,
    };

    private bool MatchesActiveStatusFilter(Chat? chat)
    {
        if (SelectedStatusFilter is null)
            return true;
        if (chat is null)
            return false;
        return string.Equals(ClassifyChatStatus(chat), SelectedStatusFilter, StringComparison.Ordinal)
            || chat.Id == _retainedFilteredChatId;
    }

    private bool CanRetainUnderCurrentFilters(Chat chat)
        => chat.IsCompanion
            ? !SelectedProjectFilter.HasValue
            : !IsOutsideProjectFilter(chat.ProjectId);

    private void RetainFilteredChat(Chat chat)
    {
        if (!HasActiveStatusFilter)
            return;

        var previousRetained = _retainedFilteredChatId;
        _retainedFilteredChatId = CanRetainUnderCurrentFilters(chat)
            ? chat.Id
            : null;

        if (previousRetained != _retainedFilteredChatId)
        {
            OnPropertyChanged(nameof(ShowMyLumiRow));
            OnPropertyChanged(nameof(ShowEmptyStatusFilterState));
        }
    }

    private void UpdateRetainedFilteredChatForActiveSelection(Guid? activeChatId)
    {
        if (!HasActiveStatusFilter)
        {
            _retainedFilteredChatId = null;
            return;
        }

        if (activeChatId is null)
        {
            if (_retainedFilteredChatId.HasValue)
            {
                _retainedFilteredChatId = null;
                RebuildChatGroups();
            }
            return;
        }

        if (_retainedFilteredChatId == activeChatId)
            return;

        var previousRetained = _retainedFilteredChatId;
        var chat = _dataStore.FindChat(activeChatId);
        if (chat is not null && CanRetainUnderCurrentFilters(chat))
            _retainedFilteredChatId = activeChatId;
        else
            _retainedFilteredChatId = null;

        if (previousRetained != _retainedFilteredChatId)
            RebuildChatGroups();
    }

    private void RefreshStatusCounts(IReadOnlyList<Chat>? scopedChats = null)
    {
        var list = scopedChats ?? GetProjectScopedChats();
        int needsYou = 0, working = 0, unread = 0, read = 0;

        foreach (var chat in list)
            IncrementStatusCount(ClassifyChatStatus(chat), ref needsYou, ref working, ref unread, ref read);

        if (!SelectedProjectFilter.HasValue && MyLumi is { ShowRow: true, Chat: { } companionChat })
            IncrementStatusCount(ClassifyChatStatus(companionChat), ref needsYou, ref working, ref unread, ref read);

        var countsChanged = NeedsYouStatusCount != needsYou
            || WorkingStatusCount != working
            || UnreadStatusCount != unread
            || ReadStatusCount != read;

        NeedsYouStatusCount = needsYou;
        WorkingStatusCount = working;
        UnreadStatusCount = unread;
        ReadStatusCount = read;

        if (countsChanged)
            NotifyStatusCountDependentProperties();
    }

    private List<Chat> GetProjectScopedChats()
    {
        var chats = _dataStore.Data.Chats.Where(static chat => !chat.IsCompanion);
        if (SelectedProjectFilter.HasValue)
            chats = chats.Where(c => c.ProjectId == SelectedProjectFilter.Value);
        return chats.ToList();
    }

    private static void IncrementStatusCount(string statusKey, ref int needsYou, ref int working, ref int unread, ref int read)
    {
        switch (statusKey)
        {
            case RemoteChatStatusFilters.NeedsYou:
                needsYou++;
                break;
            case RemoteChatStatusFilters.Working:
                working++;
                break;
            case RemoteChatStatusFilters.Unread:
                unread++;
                break;
            default:
                read++;
                break;
        }
    }

    private static string FamilyStatus(Chat parent, ChatFamilies families)
    {
        var best = ClassifyChatStatus(parent);
        var bestRank = RemoteChatStatusFilters.UrgencyRank(best);
        foreach (var child in families.SubChatsOf(parent))
        {
            var childStatus = ClassifyChatStatus(child);
            var childRank = RemoteChatStatusFilters.UrgencyRank(childStatus);
            if (childRank < bestRank)
            {
                best = childStatus;
                bestRank = childRank;
                if (bestRank == 0)
                    break;
            }
        }
        return best;
    }

    private void OnMyLumiStatusPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isDisposed || _isRebuildingChatGroups)
            return;

        if (e.PropertyName is nameof(MyLumiViewModel.ShowRow)
            or nameof(MyLumiViewModel.Chat)
            or nameof(MyLumiViewModel.HasUnread)
            or nameof(MyLumiViewModel.NeedsYou)
            or nameof(MyLumiViewModel.Presence))
        {
            RefreshStatusCounts();
            OnPropertyChanged(nameof(ShowMyLumiRow));
            OnPropertyChanged(nameof(ShowEmptyStatusFilterState));
        }
    }

    private void NotifyStatusFilterActiveProperties()
    {
        OnPropertyChanged(nameof(HasActiveStatusFilter));
        OnPropertyChanged(nameof(IsNeedsYouFilterActive));
        OnPropertyChanged(nameof(IsWorkingFilterActive));
        OnPropertyChanged(nameof(IsUnreadFilterActive));
        OnPropertyChanged(nameof(IsReadFilterActive));
        NotifyStatusCountDependentProperties();
        OnPropertyChanged(nameof(ShowMyLumiRow));
        OnPropertyChanged(nameof(ShowEmptyStatusFilterState));
    }

    private void NotifyStatusCountDependentProperties()
    {
        OnPropertyChanged(nameof(ShowNeedsYouFilterPill));
        OnPropertyChanged(nameof(ShowWorkingFilterPill));
        OnPropertyChanged(nameof(ShowUnreadFilterPill));
        OnPropertyChanged(nameof(ShowReadFilterPill));
        OnPropertyChanged(nameof(ShowChatStatusFilterBar));
        OnPropertyChanged(nameof(NeedsYouFilterTooltip));
        OnPropertyChanged(nameof(WorkingFilterTooltip));
        OnPropertyChanged(nameof(UnreadFilterTooltip));
        OnPropertyChanged(nameof(ReadFilterTooltip));
    }
}
