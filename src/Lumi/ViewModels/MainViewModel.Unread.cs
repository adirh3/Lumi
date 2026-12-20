using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.UI;

namespace Lumi.ViewModels;

/// <summary>
/// One chat listed in the sidebar's unread inbox. Snapshotted at refresh time so the row can show
/// the chat's project and relative activity without the list template reaching back into the store.
/// </summary>
public sealed class UnreadChatEntry : IInboxChat
{
    public required Chat Chat { get; init; }
    public required string Title { get; init; }

    /// <summary>Project name, or null for chats that live outside any project.</summary>
    public string? ProjectName { get; init; }

    public bool HasProject => ProjectName is not null;

    /// <summary>The project's identity hue (#AARRGGBB) for the notification's folder.</summary>
    public string? ProjectColor => HasProject && Chat.ProjectId is { } projectId
        ? ChatMark.HueFor(projectId).ToString()
        : null;

    /// <summary>True when this chat is hidden by the sidebar's active project filter.</summary>
    public bool IsOutsideActiveFilter { get; init; }

    public required string TimeLabel { get; init; }
    public PendingChatRequest? PendingRequest { get; init; }
    public bool NeedsInput => PendingRequest is not null;
    public string? Ask => PendingRequest?.Ask;
    public bool StartsUnreadSection { get; init; }
    public bool HasAmbiguousTitle { get; init; }
    public string? AskHint => NeedsInput
        ? (HasAmbiguousTitle ? (ProjectName ?? Loc.Unread_NoProject) + " · " : "") + LaunchpadPlanner.CleanPreview(Ask)
        : null;
    public string StateLabel => Loc.Get(NeedsInput ? "NeedsYou_Title" : "NeedsYou_UnreadReply");
    public string AccessibleName => Title + " · " + StateLabel;
    public string AccessibleDetails => string.Join("\n", new[]
    {
        TooltipText,
        ProjectName ?? Loc.Unread_NoProject,
        PendingRequest is { } request ? Loc.Get(request.Kind switch
        {
            ChatAttentionKind.Approval => "NeedsYou_Approval",
            ChatAttentionKind.Input => "NeedsYou_Form",
            _ => "NeedsYou_Question"
        }) : StateLabel,
        Ask
    }.Where(part => !string.IsNullOrWhiteSpace(part)));

    /// <summary>
    /// Full title and filter explanation, included in the row's accessible details even when its
    /// visible title is trimmed.
    /// </summary>
    public string TooltipText => IsOutsideActiveFilter
        ? $"{Title}\n{string.Format(Loc.Culture, Loc.Unread_RowHiddenByFilter, ProjectName ?? Loc.Unread_NoProject)}"
        : Title;
}

/// <summary>
/// Aggregates <see cref="Chat.HasUnreadMessages"/> across every chat into the sidebar's unread
/// inbox, the nav badge, and the project switcher's per-project unread counts.
///
/// Chats run concurrently across projects, so a reply can land in a project the sidebar is not
/// currently filtered to — or while the user is on another page entirely. The per-row dot alone
/// cannot surface that, so these aggregates give a filter-independent "you have unread" signal
/// plus a one-click way to jump to the chat (switching the project filter so it is revealed).
/// </summary>
public partial class MainViewModel
{
    /// <summary>Cap on unread rows in the notification card; the rest are summarized by a "+N more" line.</summary>
    private const int UnreadListLimit = 8;

    internal bool IsChatPageUncovered => IsOnboarded && SelectedNavIndex == 0 && !Hub.IsRemote && !Hub.IsOpen
        && RenamingChat is null && !IsWorktreeDeleteDialogOpen && !IsSubChatDeleteDialogOpen
        && !ChatTagsVM.IsDialogOpen && !ShareVM.IsOpen && !ImportVM.IsOpen
        && !SearchOverlayVM.IsOpen && !WhatsNewVM.IsOpen && !MyLumi.IsSetupOpen;

    public ObservableCollection<UnreadChatEntry> UnreadChats { get; } = [];

    [ObservableProperty] private int _unreadChatCount;
    [ObservableProperty] private bool _hasUnreadChats;

    /// <summary>Unread chats the active project filter is currently hiding from the sidebar list.</summary>
    [ObservableProperty] private int _unreadOutsideFilterCount;
    [ObservableProperty] private bool _hasUnreadOutsideFilter;

    /// <summary>Context-aware description for the bell (e.g. "3 unread · 2 in other projects").</summary>
    [ObservableProperty] private string _unreadSummaryText = "";

    /// <summary>Hover text for the bell, spelling out what the headline is counting.</summary>
    [ObservableProperty] private string _unreadTooltipText = "";

    /// <summary>Compact count for the nav badge, clamped to "9+".</summary>
    [ObservableProperty] private string _unreadBadgeText = "";

    /// <summary>"+N more" footnote when more chats are unread than the card lists.</summary>
    [ObservableProperty] private string _unreadOverflowText = "";
    [ObservableProperty] private bool _hasUnreadOverflow;

    [ObservableProperty] private bool _isUnreadPanelOpen;

    /// <summary>
    /// Set while a chat is being revealed. Switching
    /// <see cref="SelectedProjectFilter"/> normally auto-opens that project's most recent chat,
    /// which would race with (and win over) the chat the user actually clicked.
    /// </summary>
    private bool _isRevealingChat;

    /// <summary>Number of unread chats in a project (null = chats with no project).</summary>
    public int GetProjectUnreadCount(Guid? projectId)
        => _dataStore.Data.Chats.Count(chat => chat.ProjectId == projectId && chat.HasUnreadMessages);

    /// <summary>Recomputes every unread aggregate. Safe to call from any thread.</summary>
    public void RefreshUnreadState()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RefreshUnreadState);
            return;
        }

        if (_isDisposed)
            return;

        var unread = _dataStore.Data.Chats
            .Where(chat => chat.HasUnreadMessages)
            .OrderByDescending(chat => chat.UpdatedAt)
            .ToList();

        var filter = SelectedProjectFilter;
        var outsideCount = filter.HasValue
            ? unread.Count(chat => chat.ProjectId != filter.Value)
            : 0;

        var pendingIds = _attentionInbox.Requests.Select(request => request.Chat.Id).ToHashSet();
        var unreadOnly = unread.Where(chat => !pendingIds.Contains(chat.Id)).ToList();
        var entries = new List<UnreadChatEntry>(UnreadListLimit);
        foreach (var chat in unreadOnly.Take(UnreadListLimit))
        {
            var title = string.IsNullOrWhiteSpace(chat.Title) ? Loc.Library_UntitledChat : chat.Title;
            var projectName = GetProjectName(chat.ProjectId);
            var isOutsideFilter = filter.HasValue && chat.ProjectId != filter.Value;
            var timeLabel = LibraryViewModel.FormatRelativeTime(chat.UpdatedAt);
            var startsUnread = pendingIds.Count > 0 && entries.Count == 0;
            var existing = UnreadChats.FirstOrDefault(entry =>
                ReferenceEquals(entry.Chat, chat)
                && entry.Title == title
                && entry.ProjectName == projectName
                && entry.IsOutsideActiveFilter == isOutsideFilter
                && entry.StartsUnreadSection == startsUnread
                && entry.TimeLabel == timeLabel);
            entries.Add(existing ?? new UnreadChatEntry
            {
                Chat = chat,
                Title = title,
                ProjectName = projectName,
                IsOutsideActiveFilter = isOutsideFilter,
                TimeLabel = timeLabel,
                StartsUnreadSection = startsUnread,
            });
        }
        SynchronizeCollection(UnreadChats, entries);

        var overflow = unreadOnly.Count - UnreadChats.Count;
        HasUnreadOverflow = overflow > 0;
        UnreadOverflowText = overflow > 0
            ? string.Format(CultureInfo.CurrentCulture, Loc.Unread_MoreChats, overflow)
            : "";

        UnreadChatCount = unread.Count;
        UnreadOutsideFilterCount = outsideCount;
        HasUnreadOutsideFilter = outsideCount > 0;
        UnreadBadgeText = BadgeText(unread.Count);
        UnreadSummaryText = BuildUnreadSummary(unread.Count, outsideCount);
        var unreadTooltip = outsideCount > 0
            ? string.Format(CultureInfo.CurrentCulture, Loc.Unread_OpenTooltipElsewhere, outsideCount)
            : Loc.Unread_OpenTooltip;
        UnreadTooltipText = $"{unreadTooltip} ({Loc.AdaptKeyboardHint("Ctrl+Shift+I")})";
        HasUnreadChats = unread.Count > 0;
        RefreshNotifications();

        UnreadStateChanged?.Invoke();
    }

    private static string BadgeText(int count) => count > 9 ? Loc.Unread_BadgeOverflow : count.ToString(Loc.Culture);

    /// <summary>Fired after any unread aggregate changes, so views can refresh derived chrome.</summary>
    public event Action? UnreadStateChanged;

    /// <summary>
    /// Description for the bell. It names where the unread chats are relative to the active
    /// filter, because "you have unread" is only actionable if you know they are somewhere you
    /// cannot currently see. "Other projects" is spelled out rather than abbreviated — a bare
    /// "elsewhere" reads as jargon and leaves the user guessing what it is counting.
    /// </summary>
    internal static string BuildUnreadSummary(int total, int outsideFilter)
    {
        if (total <= 0)
            return "";

        if (outsideFilter <= 0)
        {
            return total == 1
                ? Loc.Unread_SummaryOne
                : string.Format(CultureInfo.CurrentCulture, Loc.Unread_SummaryMany, total);
        }

        if (outsideFilter == total)
        {
            return total == 1
                ? Loc.Unread_SummaryElsewhereOne
                : string.Format(CultureInfo.CurrentCulture, Loc.Unread_SummaryElsewhereMany, total);
        }

        return string.Format(CultureInfo.CurrentCulture, Loc.Unread_SummaryMixed, total, outsideFilter);
    }

    [RelayCommand]
    private void ToggleUnreadPanel()
    {
        if (!IsUnreadPanelOpen)
        {
            BulkChatPauseError = null;
            _attentionInbox.Refresh();
            RefreshUnreadState();
        }

        IsUnreadPanelOpen = !IsUnreadPanelOpen;
    }

    [RelayCommand]
    private void CloseUnreadPanel() => IsUnreadPanelOpen = false;

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenUnreadChat(UnreadChatEntry? entry)
    {
        if (entry is null)
            return;

        IsUnreadPanelOpen = false;
        await RevealChatAsync(entry.Chat);
    }

    /// <summary>Jumps to the most recently updated unread chat, if any.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenNextUnreadChat()
    {
        var next = _dataStore.Data.Chats
            .Where(chat => chat.HasUnreadMessages)
            .OrderByDescending(chat => chat.UpdatedAt)
            .FirstOrDefault();

        if (next is null)
            return;

        IsUnreadPanelOpen = false;
        await RevealChatAsync(next);
    }

    [RelayCommand]
    private void MarkChatUnread(Chat? chat) => SetChatUnread(chat, true);

    [RelayCommand]
    private void MarkChatRead(Chat? chat) => SetChatUnread(chat, false);

    internal void SetChatUnread(Chat? chat, bool isUnread, bool fromMobile = false)
    {
        if (chat is null)
            return;

        SubscribeChatRunningState();
        if (isUnread)
            chat.MarkUnread(fromMobile);
        else
            chat.HasUnreadMessages = false;
    }

    [RelayCommand]
    private void MarkAllChatsRead()
    {
        foreach (var chat in _dataStore.Data.Chats)
            chat.HasUnreadMessages = false;

        RefreshUnreadState();
    }

    /// <summary>
    /// Filters the sidebar to all unread chats across every project without opening a different
    /// chat (which would mark it read).
    /// </summary>
    [RelayCommand]
    private void ShowAllUnreadChats()
    {
        IsUnreadPanelOpen = false;

        var projectChanged = SelectedProjectFilter is not null;
        if (projectChanged)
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

            ApplyFilterToCurrentChat();
        }

        var target = new ChatListFilter(Status: ChatFilterStatus.Unread);
        var filterChanged = ChatFilter != target;
        SetChatFilter(target);
        // As when an archived chat is opened: what the user asked to see isn't left in a folded section.
        if (HasArchivedChats)
            IsArchiveExpanded = true;

        if (projectChanged && !filterChanged && SelectedNavIndex == 0)
            QueueNavigationRecord();
    }

    /// <summary>
    /// Revealing a chat and removing filters that hide it are one navigation step.
    /// </summary>
    public async Task<bool> RevealChatAsync(Chat chat)
    {
        var changeProject = IsOutsideProjectFilter(chat.ProjectId);
        var clearFilters = !ChatFilter.Matches(chat);
        if (changeProject || clearFilters)
        {
            _isRevealingChat = true;
            try
            {
                if (changeProject)
                    SelectedProjectFilter = chat.ProjectId;
                if (clearFilters)
                    ClearChatFilters();
            }
            finally
            {
                _isRevealingChat = false;
            }
        }

        try
        {
            var opened = await LoadChatAndShowAsync(chat);
            // The inbox can reveal the already-open chat without changing its active ID.
            if (opened && (changeProject || clearFilters))
                QueueNavigationRecord();
            return opened;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
