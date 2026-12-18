using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Localization;
using Lumi.Remote.Protocol;
using StrataTheme.Controls;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class ChatListItemViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    private string _title = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompanionPreview))]
    private string? _preview;
    [ObservableProperty] private Guid? _projectId;
    [ObservableProperty] private string? _projectName;
    [ObservableProperty] private Guid? _agentId;
    [ObservableProperty] private string? _agentName;
    [ObservableProperty] private string _agentGlyph = "";
    [ObservableProperty] private bool _isPinned;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundActivity))]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    [NotifyPropertyChangedFor(nameof(ShowsStateDot))]
    [NotifyPropertyChangedFor(nameof(StateDotNeedsYou))]
    [NotifyPropertyChangedFor(nameof(StateDotPulses))]
    [NotifyPropertyChangedFor(nameof(ShowsBackgroundActivity))]
    [NotifyPropertyChangedFor(nameof(CompanionPresence))]
    [NotifyPropertyChangedFor(nameof(CompanionPreview))]
    [NotifyPropertyChangedFor(nameof(StatusKey))]
    private bool _isRunning;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundActivity))]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    [NotifyPropertyChangedFor(nameof(ShowsBackgroundActivity))]
    [NotifyPropertyChangedFor(nameof(CompanionPresence))]
    [NotifyPropertyChangedFor(nameof(StatusKey))]
    private bool _isPaused;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundActivity))]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    [NotifyPropertyChangedFor(nameof(ShowsBackgroundActivity))]
    [NotifyPropertyChangedFor(nameof(CompanionPresence))]
    [NotifyPropertyChangedFor(nameof(StatusKey))]
    private bool _isSessionActive;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    [NotifyPropertyChangedFor(nameof(ReadStateActionLabel))]
    [NotifyPropertyChangedFor(nameof(ShowsStateDot))]
    [NotifyPropertyChangedFor(nameof(StateDotNeedsYou))]
    [NotifyPropertyChangedFor(nameof(ShowsBackgroundActivity))]
    [NotifyPropertyChangedFor(nameof(StatusKey))]
    private bool _hasUnreadMessages;
    /// <summary>The PC's session is blocked on the user: a question, form or approval.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    [NotifyPropertyChangedFor(nameof(ShowsStateDot))]
    [NotifyPropertyChangedFor(nameof(StateDotNeedsYou))]
    [NotifyPropertyChangedFor(nameof(StateDotPulses))]
    [NotifyPropertyChangedFor(nameof(ShowsBackgroundActivity))]
    [NotifyPropertyChangedFor(nameof(CompanionPreview))]
    [NotifyPropertyChangedFor(nameof(StatusKey))]
    private bool _isAwaitingInput;
    /// <summary>The latest reply ends with a form or a pick the user hasn't answered.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    [NotifyPropertyChangedFor(nameof(StateDotNeedsYou))]
    [NotifyPropertyChangedFor(nameof(StatusKey))]
    private bool _replyAwaitsInput;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompanionTime))]
    private int _messageCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompanionTime))]
    private DateTimeOffset _updatedAt;
    [ObservableProperty] private string? _lastModelUsed;
    /// <summary>The conversation belongs to My Lumi, not a project.</summary>
    [ObservableProperty] private bool _isCompanion;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompanionPreview))]
    private CompanionFace? _companionFace;
    /// <summary>The chat this one is a sub-chat of, as the PC nests it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSubChat))]
    [NotifyPropertyChangedFor(nameof(ShowFlatParentTitle))]
    private Guid? _parentChatId;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFlatParentTitle))]
    private string? _parentChatTitle;
    /// <summary>How many sub-chats the PC holds under this chat. Deleting it deletes them too.</summary>
    [ObservableProperty] private int _subChatCount;

    // Where the list lays the row out, set as it nests sub-chats under their parents (ChatListViewModel).
    /// <summary>The row sits under its parent, on the branch drawn in its indent.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFlatParentTitle))]
    private bool _isNested;
    /// <summary>The last sub-chat under its parent: the branch ends at it.</summary>
    [ObservableProperty] private bool _isLastSubChat;
    /// <summary>How many sub-chats the list nests under the row. Its pill counts them, and folds them away.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNestedSubChats))]
    private int _nestedSubChatCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubChatsToggleName))]
    private bool _areSubChatsFolded;
    /// <summary>Folded, the pill wears the dot its most urgent sub-chat's row would show.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FoldedShowsState))]
    [NotifyPropertyChangedFor(nameof(FoldedNeedsYou))]
    [NotifyPropertyChangedFor(nameof(FoldedPulses))]
    private ChatRowSignal _foldedSignal;
    /// <summary>Folded, one of its sub-chats is the open chat: the pill is tinted, to say where it went.</summary>
    [ObservableProperty] private bool _holdsSelectedSubChat;

    public Guid Id { get; private set; }

    public bool HasProject => !string.IsNullOrWhiteSpace(ProjectName);

    public bool HasAgent => !string.IsNullOrWhiteSpace(AgentName);

    public bool HasBackgroundActivity => (IsSessionActive || IsPaused) && !IsRunning;

    public StrataAvatarPresence CompanionPresence =>
        IsRunning || IsSessionActive || IsPaused ? StrataAvatarPresence.Busy : StrataAvatarPresence.Online;

    public string CompanionPreview => IsRunning && !IsAwaitingInput ? Strings.Get("CompanionWorking")
        : !string.IsNullOrWhiteSpace(Preview) ? Preview
        : Strings.Get("MessageNamed", CompanionFace?.Name ?? Title);

    public string? CompanionTime
    {
        get
        {
            if (MessageCount == 0)
                return null;

            var local = UpdatedAt.ToLocalTime();
            var today = DateTime.Today;
            return local.Date == today ? local.ToString("t", CultureInfo.CurrentCulture)
                : local.Date == today.AddDays(-1) ? Strings.Get("CompanionYesterday")
                : local.ToString("MMM d", CultureInfo.CurrentCulture);
        }
    }

    public bool IsSubChat => ParentChatId is not null;

    /// <summary>Shown when a sub-chat surfaces flat (search or status filter) outside its parent branch.</summary>
    public bool ShowFlatParentTitle => !IsNested && ParentChatId is not null && !string.IsNullOrWhiteSpace(ParentChatTitle);

    public string StatusKey => RemoteChatStatusFilters.Classify(
        isAwaitingInput: IsAwaitingInput,
        isAwaitingApproval: false,
        isPaused: IsPaused,
        isRunning: IsRunning,
        hasUnreadMessages: HasUnreadMessages,
        replyAwaitsInput: ReplyAwaitsInput,
        isSessionActive: IsSessionActive);

    public bool HasNestedSubChats => NestedSubChatCount > 0;

    public string SubChatsToggleName => Strings.Get(AreSubChatsFolded ? "ShowSubChats" : "HideSubChats");

    public bool FoldedShowsState => FoldedSignal != ChatRowSignal.None;
    public bool FoldedNeedsYou => FoldedSignal >= ChatRowSignal.ReplyNeedsYou;
    public bool FoldedPulses => FoldedSignal is ChatRowSignal.Working or ChatRowSignal.NeedsYouNow;

    // The row's one dot, in the desktop's order (Chat.ListState): waiting on the user now (orange,
    // pulsing), working (blue, pulsing), a reply that asks for input (orange), unread (blue).
    private ChatRowSignal Signal => SignalOf(IsAwaitingInput, IsRunning, HasUnreadMessages, ReplyAwaitsInput);
    public bool ShowsStateDot => Signal != ChatRowSignal.None;
    public bool StateDotNeedsYou => Signal >= ChatRowSignal.ReplyNeedsYou;
    public bool StateDotPulses => Signal is ChatRowSignal.Working or ChatRowSignal.NeedsYouNow;

    /// <summary>What a chat's dot says, ranked from quiet to most urgent as the desktop ranks it.</summary>
    internal static ChatRowSignal SignalOf(bool isAwaitingInput, bool isRunning, bool hasUnread, bool replyAwaitsInput) =>
        isAwaitingInput ? ChatRowSignal.NeedsYouNow
        : !isRunning && hasUnread && replyAwaitsInput ? ChatRowSignal.ReplyNeedsYou
        : isRunning ? ChatRowSignal.Working
        : hasUnread ? ChatRowSignal.Unread
        : ChatRowSignal.None;

    internal static ChatRowSignal SignalOf(RemoteChat chat) =>
        SignalOf(chat.IsAwaitingInput, chat.IsRunning, chat.HasUnreadMessages, chat.ReplyAwaitsInput);

    /// <summary>The background ring shows only once nothing louder is.</summary>
    public bool ShowsBackgroundActivity => HasBackgroundActivity && !HasUnreadMessages && !IsAwaitingInput;

    public string ReadStateActionLabel => Strings.Get(HasUnreadMessages ? "MarkAsRead" : "MarkAsUnread");

    public string AccessibilityName => Title
        + (IsAwaitingInput || StateDotNeedsYou ? Strings.Get("WaitingForYouSuffix") : "")
        + (IsRunning && !IsAwaitingInput ? Strings.Get("RunningSuffix") : "")
        + (IsPaused && !IsRunning && !IsAwaitingInput ? $", {ChatSessionStrings.ChatStatusPaused}" : "")
        + (HasBackgroundActivity && !IsPaused ? $", {ChatSessionStrings.ReadyWithBackgroundActivity}" : "")
        + (HasUnreadMessages ? Strings.Get("UnreadSuffix") : "");

    public ChatListItemViewModel(RemoteChat chat) => Update(chat);

    public void Update(RemoteChat chat)
    {
        var hadProject = HasProject;
        var hadAgent = HasAgent;
        Id = chat.Id;
        Title = chat.Title;
        Preview = chat.Preview;
        ProjectId = chat.ProjectId;
        ProjectName = chat.ProjectName;
        AgentId = chat.AgentId;
        AgentName = chat.AgentName;
        AgentGlyph = chat.AgentGlyph ?? "";
        IsPinned = chat.IsPinned;
        IsRunning = chat.IsRunning;
        IsPaused = chat.IsPaused;
        IsSessionActive = chat.IsSessionActive || chat.IsRunning;
        HasUnreadMessages = chat.HasUnreadMessages;
        IsAwaitingInput = chat.IsAwaitingInput;
        ReplyAwaitsInput = chat.ReplyAwaitsInput;
        MessageCount = chat.MessageCount;
        UpdatedAt = chat.UpdatedAt;
        LastModelUsed = chat.LastModelUsed;
        IsCompanion = chat.IsCompanion;
        CompanionFace = chat.IsCompanion
            ? CompanionFace.From(chat.Companion ?? new RemoteCompanionProfile { Name = chat.Title })
            : null;
        ParentChatId = chat.ParentChatId;
        ParentChatTitle = chat.ParentChatTitle;
        SubChatCount = chat.SubChatCount;
        if (hadProject != HasProject)
            OnPropertyChanged(nameof(HasProject));
        if (hadAgent != HasAgent)
            OnPropertyChanged(nameof(HasAgent));
    }
}

/// <summary>What a chat row's dot says, from quiet to most urgent (the desktop's <c>Chat.ListState</c>).</summary>
public enum ChatRowSignal
{
    None,
    Unread,
    Working,
    /// <summary>The latest reply asks for input the user hasn't given.</summary>
    ReplyNeedsYou,
    /// <summary>The session waits on the user now: a question, form or approval.</summary>
    NeedsYouNow
}

public sealed partial class ChatGroupViewModel : ObservableObject
{
    [ObservableProperty] private string _label = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusDot))]
    [NotifyPropertyChangedFor(nameof(IsNeedsYouGroup))]
    [NotifyPropertyChangedFor(nameof(IsWorkingGroup))]
    [NotifyPropertyChangedFor(nameof(IsUnreadGroup))]
    [NotifyPropertyChangedFor(nameof(IsReadGroup))]
    private string? _statusKey;

    public ObservableCollection<ChatListItemViewModel> Chats { get; } = [];

    public bool HasStatusDot => !string.IsNullOrEmpty(StatusKey);
    public bool IsNeedsYouGroup => string.Equals(StatusKey, RemoteChatStatusFilters.NeedsYou, StringComparison.Ordinal);
    public bool IsWorkingGroup => string.Equals(StatusKey, RemoteChatStatusFilters.Working, StringComparison.Ordinal);
    public bool IsUnreadGroup => string.Equals(StatusKey, RemoteChatStatusFilters.Unread, StringComparison.Ordinal);
    public bool IsReadGroup => string.Equals(StatusKey, RemoteChatStatusFilters.Read, StringComparison.Ordinal);

    public ChatGroupViewModel(string label, string? statusKey = null)
    {
        Label = label;
        StatusKey = statusKey;
    }
}

/// <summary>
/// Chat list with search. Grouping mirrors the desktop sidebar exactly (the server projects the
/// same buckets), so the phone and PC never disagree about where a chat lives.
/// </summary>
public sealed partial class ChatListViewModel : ObservableObject, IDisposable
{
    internal const int InitialVisibleChatLimit = 120;
    internal const int ChatPageSize = 120;

    private readonly IRemoteChatPageSink? _pageSink;
    private readonly bool _showCompanionShortcut;
    private RemoteChat? _companionSummary;
    private readonly Dictionary<Guid, ChatListItemViewModel> _realizedChats = [];
    // Pushes applied while a first-page read is in flight. The read was served earlier, so they
    // are replayed over it; a pushed row is never resent until it changes again.
    private readonly List<(long Sequence, RemoteChatPage Page, bool Replace, bool IsStreamReset)> _livePagesDuringReads = [];
    private const int MaxLivePagesDuringReads = 64;
    private long _liveSequence;
    private int _firstPageReads;
    private List<RemoteChatGroup> _source = [];
    private CancellationTokenSource? _reloadCts = new();
    private long _reloadGeneration;
    private bool _serverPaged;
    private bool _serverHasMore;
    private int _loadedChatCount;
    private int _visibleLimit = InitialVisibleChatLimit;
    private int _totalChatCount;
    private int _matchingChatCount;
    private int _visibleChatCount;
    private string _pinnedGroupLabel = Strings.Get("Pinned");
    private string _todayGroupLabel = Strings.Get("Today");
    // Parents whose sub-chats the user folded away on this phone, as each of the PC's windows folds its own.
    private readonly HashSet<Guid> _foldedParents = [];
    // Keeps a chat visible in an active status filter after the user opens it (so marking it read
    // does not yank the row out from under them until they switch filter or chat).
    private Guid? _retainedFilteredChatId;
    // Tracks when that retained chat was re-inserted client-side after a filtered reset so server
    // pagination offsets stay aligned with the server's filtered list instead of skipping a row.
    private Guid? _locallyRetainedChatId;
    private bool _suppressGroupByStatusNotification;
    private bool _suppressFilterReload;
    private bool _hasServerStatusCounts;

    private int ServerPageOffset =>
        _locallyRetainedChatId is { } id
        && _source.Any(group => group.Chats.Any(chat => chat.Id == id))
            ? Math.Max(0, _loadedChatCount - 1)
            : _loadedChatCount;

    private bool ServerSupportsStatusFilters => _pageSink?.SupportsServerStatusFilters ?? false;

    private bool UsesServerStatusFilters => _serverPaged && ServerSupportsStatusFilters;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchQuery))]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowClearStatusFilterButton))]
    [NotifyPropertyChangedFor(nameof(EmptyTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyDescription))]
    [NotifyPropertyChangedFor(nameof(ResultsLabel))]
    private string _searchText = "";
    [ObservableProperty] private Guid _selectedChatId;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowClearStatusFilterButton))]
    [NotifyPropertyChangedFor(nameof(ShowRefreshingBar))]
    [NotifyPropertyChangedFor(nameof(ResultsLabel))]
    private bool _isRefreshing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowClearStatusFilterButton))]
    private string? _loadErrorText;

    /// <summary>
    /// Active mono-selection status filter (<see cref="RemoteChatStatusFilters"/>) or <c>null</c> for all chats.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusFilter))]
    [NotifyPropertyChangedFor(nameof(IsStatusAllSelected))]
    [NotifyPropertyChangedFor(nameof(IsStatusNeedsYouSelected))]
    [NotifyPropertyChangedFor(nameof(IsStatusWorkingSelected))]
    [NotifyPropertyChangedFor(nameof(IsStatusUnreadSelected))]
    [NotifyPropertyChangedFor(nameof(IsStatusReadSelected))]
    [NotifyPropertyChangedFor(nameof(ShowNeedsYouPill))]
    [NotifyPropertyChangedFor(nameof(ShowWorkingPill))]
    [NotifyPropertyChangedFor(nameof(ShowUnreadPill))]
    [NotifyPropertyChangedFor(nameof(ShowReadPill))]
    [NotifyPropertyChangedFor(nameof(ShowStatusFilterBar))]
    [NotifyPropertyChangedFor(nameof(ShowCompanionChat))]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowClearStatusFilterButton))]
    [NotifyPropertyChangedFor(nameof(EmptyTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyDescription))]
    [NotifyPropertyChangedFor(nameof(ResultsLabel))]
    private string? _selectedStatusFilter;

    /// <summary>When true, chats are grouped by status bucket in urgency order instead of by date.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GroupByStatusLabel))]
    [NotifyPropertyChangedFor(nameof(ShowStatusFilterBar))]
    private bool _isGroupedByStatus;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNeedsYouPill))]
    [NotifyPropertyChangedFor(nameof(ShowStatusFilterBar))]
    [NotifyPropertyChangedFor(nameof(NeedsYouPillAccessibilityName))]
    private int _needsYouCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWorkingPill))]
    [NotifyPropertyChangedFor(nameof(ShowStatusFilterBar))]
    [NotifyPropertyChangedFor(nameof(WorkingPillAccessibilityName))]
    private int _workingCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUnreadPill))]
    [NotifyPropertyChangedFor(nameof(ShowStatusFilterBar))]
    [NotifyPropertyChangedFor(nameof(UnreadPillAccessibilityName))]
    private int _unreadCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowReadPill))]
    [NotifyPropertyChangedFor(nameof(ShowStatusFilterBar))]
    [NotifyPropertyChangedFor(nameof(ReadPillAccessibilityName))]
    private int _readCount;

    /// <summary>
    /// When set, the list shows only that project's chats. This is what "selecting a project" means
    /// on Lumi desktop and in ChatGPT: the project becomes the lens you are working through, not just
    /// a label attached to the next message.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowClearStatusFilterButton))]
    [NotifyPropertyChangedFor(nameof(EmptyDescription))]
    private Guid? _projectFilterId;

    partial void OnProjectFilterIdChanged(Guid? value)
    {
        if (_suppressFilterReload)
            return;

        if (_pageSink is null)
            _hasServerStatusCounts = false;

        QueueServerReload(debounce: false);
    }

    partial void OnSelectedStatusFilterChanged(string? value)
    {
        var normalized = RemoteChatStatusFilters.Normalize(value);
        if (!string.Equals(value, normalized, StringComparison.Ordinal))
        {
            SelectedStatusFilter = normalized;
            return;
        }

        _retainedFilteredChatId = null;
        if (_suppressFilterReload)
            return;

        if (_pageSink is not null && !ServerSupportsStatusFilters)
            Rebuild();
        else
            QueueServerReload(debounce: false);
    }

    partial void OnIsGroupedByStatusChanged(bool value)
    {
        _retainedFilteredChatId = null;
        if (_suppressGroupByStatusNotification || _suppressFilterReload)
            return;

        GroupByStatusChanged?.Invoke(value);
        if (_pageSink is not null && !ServerSupportsStatusFilters)
            Rebuild();
        else
            QueueServerReload(debounce: false);
    }

    /// <summary>Resets per-host transient filters when disconnecting or switching PCs without issuing a server reload.</summary>
    internal void ResetHostState()
    {
        _reloadCts?.Cancel();
        _reloadCts?.Dispose();
        _reloadCts = null;
        Interlocked.Increment(ref _reloadGeneration);

        _suppressFilterReload = true;
        try
        {
            SelectedChatId = Guid.Empty;
            SelectedStatusFilter = null;
            SearchText = "";
            ProjectFilterId = null;
        }
        finally
        {
            _suppressFilterReload = false;
        }

        _retainedFilteredChatId = null;
        _locallyRetainedChatId = null;
        ApplyStatusCounts(RemoteChatStatusCounts.Empty);
        Apply([]);
    }

    /// <summary>Seeds the persisted group-by-status preference at startup without firing persistence or a redundant reload.</summary>
    public void InitializeGroupByStatus(bool isGroupedByStatus)
    {
        _suppressGroupByStatusNotification = true;
        try
        {
            IsGroupedByStatus = isGroupedByStatus;
        }
        finally
        {
            _suppressGroupByStatusNotification = false;
        }
    }

    public ChatListViewModel(IRemoteCommandSink sink, bool showCompanionShortcut = false)
    {
        _pageSink = sink as IRemoteChatPageSink;
        _showCompanionShortcut = showCompanionShortcut;
        Rows = new ChatListRows(Groups);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCompanionChat))]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowClearStatusFilterButton))]
    private ChatListItemViewModel? _companionChat;

    public ObservableCollection<ChatGroupViewModel> Groups { get; } = [];

    /// <summary><see cref="Groups"/> as one sequence of headers and rows, for a single virtualizing list.</summary>
    public ChatListRows Rows { get; }

    public int TotalChats => _totalChatCount;

    public int MatchingChatCount => _matchingChatCount;

    public int VisibleChatCount => _visibleChatCount;

    public bool HasMoreChats => _serverPaged ? _serverHasMore : VisibleChatCount < MatchingChatCount;

    public string VisibleChatCountLabel => Strings.Get("VisibleChatCount", VisibleChatCount, MatchingChatCount);

    public bool HasStatusFilter => SelectedStatusFilter is not null;
    public bool IsStatusAllSelected => SelectedStatusFilter is null;
    public bool IsStatusNeedsYouSelected => string.Equals(SelectedStatusFilter, RemoteChatStatusFilters.NeedsYou, StringComparison.Ordinal);
    public bool IsStatusWorkingSelected => string.Equals(SelectedStatusFilter, RemoteChatStatusFilters.Working, StringComparison.Ordinal);
    public bool IsStatusUnreadSelected => string.Equals(SelectedStatusFilter, RemoteChatStatusFilters.Unread, StringComparison.Ordinal);
    public bool IsStatusReadSelected => string.Equals(SelectedStatusFilter, RemoteChatStatusFilters.Read, StringComparison.Ordinal);

    public bool ShowNeedsYouPill => NeedsYouCount > 0 || IsStatusNeedsYouSelected;
    public bool ShowWorkingPill => WorkingCount > 0 || IsStatusWorkingSelected;
    public bool ShowUnreadPill => UnreadCount > 0 || IsStatusUnreadSelected;
    public bool ShowReadPill => ReadCount > 0 || IsStatusReadSelected;

    public string NeedsYouPillAccessibilityName => $"{ChatSessionStrings.ChatStatusNeedsYou} ({NeedsYouCount})";
    public string WorkingPillAccessibilityName => $"{ChatSessionStrings.ChatStatusWorking} ({WorkingCount})";
    public string UnreadPillAccessibilityName => $"{ChatSessionStrings.ChatStatusUnread} ({UnreadCount})";
    public string ReadPillAccessibilityName => $"{ChatSessionStrings.ChatStatusRead} ({ReadCount})";

    public bool ShowStatusFilterBar =>
        NeedsYouCount > 0 || WorkingCount > 0 || UnreadCount > 0 || ReadCount > 0
        || HasStatusFilter || IsGroupedByStatus || TotalChats > 0;

    public string GroupByStatusLabel => IsGroupedByStatus
        ? ChatSessionStrings.ChatStatusGroupByDate
        : ChatSessionStrings.ChatStatusGroupByStatus;

    internal string CurrentGroupByWire => IsGroupedByStatus
        ? RemoteChatGroupBy.Status
        : RemoteChatGroupBy.Date;

    public bool ShowCompanionChat =>
        CompanionChat is not null
        && MatchesCompanionStatusFilter();

    public bool IsEmpty => MatchingChatCount == 0
        && !(HasStatusFilter && ProjectFilterId is null && !HasSearchQuery && _showCompanionShortcut && ShowCompanionChat);

    public bool ShowRefreshingBar => IsRefreshing && IsEmpty;

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchText);

    public bool ShowEmptyState => IsEmpty && !IsRefreshing && string.IsNullOrEmpty(LoadErrorText);

    public bool ShowClearStatusFilterButton => ShowEmptyState && HasStatusFilter;

    public string EmptyTitle => HasSearchQuery
        ? Strings.Get("NoChatsFound")
        : HasStatusFilter
            ? ChatSessionStrings.ChatStatusEmptyTitle
            : Strings.Get("NextIdeaStartsHere");

    public string EmptyDescription => HasSearchQuery
        ? Strings.Get("TryDifferentSearch")
        : HasStatusFilter
            ? ChatSessionStrings.ChatStatusEmptyDescription
            : ProjectFilterId.HasValue
                ? Strings.Get("ProjectEmptyChats")
                : Strings.Get("EmptyChatsDescription");

    public string ResultsLabel => IsRefreshing
        ? Strings.Get(HasSearchQuery ? "SearchingChats" : "UpdatingChats")
        : HasSearchQuery || HasStatusFilter
            ? Strings.Get(MatchingChatCount == 1 ? "ResultCountOne" : "ResultCountMany", MatchingChatCount)
            : Strings.Get("RecentChats");

    [RelayCommand]
    private void ClearSearch() => SearchText = "";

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
    private Task RetryLoadAsync() => RefreshFromServerAsync();

    /// <summary>Raised when the user picks a chat, so the shell can navigate to the detail pane.</summary>
    public event Action<Guid, string, string?>? ChatActivated;

    public event Action<Guid>? ChatRemoved;

    /// <summary>Raised when the user toggles group-by-status so the shell can persist the preference.</summary>
    public event Action<bool>? GroupByStatusChanged;

    private static RemoteChat CloneChat(RemoteChat chat) => new()
    {
        Id = chat.Id,
        Title = chat.Title,
        ProjectId = chat.ProjectId,
        ProjectName = chat.ProjectName,
        AgentId = chat.AgentId,
        AgentName = chat.AgentName,
        AgentGlyph = chat.AgentGlyph,
        MessageCount = chat.MessageCount,
        UpdatedAt = chat.UpdatedAt,
        IsPinned = chat.IsPinned,
        IsRunning = chat.IsRunning,
        IsPaused = chat.IsPaused,
        IsSessionActive = chat.IsSessionActive,
        HasUnreadMessages = chat.HasUnreadMessages,
        IsAwaitingInput = chat.IsAwaitingInput,
        ReplyAwaitsInput = chat.ReplyAwaitsInput,
        LastModelUsed = chat.LastModelUsed,
        Preview = chat.Preview,
        IsCompanion = chat.IsCompanion,
        Companion = chat.Companion is { } c
            ? new RemoteCompanionProfile
            {
                Name = c.Name,
                Glyph = c.Glyph,
                ColorId = c.ColorId,
                Personality = c.Personality
            }
            : null,
        ParentChatId = chat.ParentChatId,
        ParentChatTitle = chat.ParentChatTitle,
        SubChatCount = chat.SubChatCount
    };

    internal IReadOnlyList<RemoteChatGroup> SnapshotLoadedGroups() =>
        _source.Select(group => new RemoteChatGroup
        {
            Label = group.Label,
            StatusKey = group.StatusKey,
            Chats = group.Chats.Select(CloneChat).ToList()
        }).ToList();

    internal RemoteChatStatusCounts SnapshotStatusCounts() =>
        new(NeedsYouCount, WorkingCount, UnreadCount, ReadCount);

    /// <summary>
    /// Resets the search overlay list for <paramref name="projectFilterId"/>, reusing
    /// <paramref name="source"/>'s loaded chats only when they already cover that unfiltered scope
    /// (deep-cloned to avoid shared mutable rows), and triggering a fresh server load otherwise.
    /// </summary>
    internal void PrepareForSearch(Guid? projectFilterId, ChatListViewModel source)
    {
        _reloadCts?.Cancel();
        _reloadCts?.Dispose();
        _reloadCts = new CancellationTokenSource();
        Interlocked.Increment(ref _reloadGeneration);

        LoadErrorText = null;
        IsRefreshing = false;

        _suppressFilterReload = true;
        try
        {
            ProjectFilterId = projectFilterId;
            SearchText = "";
            SelectedStatusFilter = null;
            IsGroupedByStatus = false;
        }
        finally
        {
            _suppressFilterReload = false;
        }

        _retainedFilteredChatId = null;
        _locallyRetainedChatId = null;
        _visibleLimit = InitialVisibleChatLimit;

        var sourceSameScope = source.ProjectFilterId == projectFilterId && !source.HasSearchQuery;
        var canReuseSource = sourceSameScope
            && (!source.UsesServerStatusFilters || (source.SelectedStatusFilter is null && !source.IsGroupedByStatus));

        if (sourceSameScope)
            ApplyStatusCounts(source.SnapshotStatusCounts());
        else
            ApplyStatusCounts(RemoteChatStatusCounts.Empty);

        if (canReuseSource)
        {
            _source = [.. source.SnapshotLoadedGroups()];
            _locallyRetainedChatId = source._locallyRetainedChatId;
            _pinnedGroupLabel = source._pinnedGroupLabel;
            _todayGroupLabel = source._todayGroupLabel;
            _serverPaged = source._serverPaged;
            _hasServerStatusCounts = source._hasServerStatusCounts;
            _serverHasMore = source._serverHasMore;
            _loadedChatCount = source._loadedChatCount;
            _visibleLimit = Math.Max(InitialVisibleChatLimit, source._visibleLimit);
            _totalChatCount = source._totalChatCount;
            OnPropertyChanged(nameof(TotalChats));
            OnPropertyChanged(nameof(ShowStatusFilterBar));
            Rebuild();
            return;
        }

        _source = [];
        _serverPaged = false;
        _hasServerStatusCounts = false;
        _serverHasMore = false;
        _loadedChatCount = 0;
        _totalChatCount = 0;
        OnPropertyChanged(nameof(TotalChats));
        OnPropertyChanged(nameof(ShowStatusFilterBar));
        Rebuild();
        if (_pageSink is not null)
            _ = RefreshFromServerAsync();
    }

    public void ApplyStatusCounts(RemoteChatStatusCounts counts)
    {
        NeedsYouCount = Math.Max(0, counts.NeedsYou);
        WorkingCount = Math.Max(0, counts.Working);
        UnreadCount = Math.Max(0, counts.Unread);
        ReadCount = Math.Max(0, counts.Read);
    }

    private int CurrentStatusCount(string? status) => status switch
    {
        RemoteChatStatusFilters.NeedsYou => NeedsYouCount,
        RemoteChatStatusFilters.Working => WorkingCount,
        RemoteChatStatusFilters.Unread => UnreadCount,
        RemoteChatStatusFilters.Read => ReadCount,
        _ => 0
    };

    private void IncrementStatusCount(string? status)
    {
        switch (status)
        {
            case RemoteChatStatusFilters.NeedsYou: NeedsYouCount++; break;
            case RemoteChatStatusFilters.Working: WorkingCount++; break;
            case RemoteChatStatusFilters.Unread: UnreadCount++; break;
            case RemoteChatStatusFilters.Read: ReadCount++; break;
        }
    }

    private void DecrementStatusCount(string? status)
    {
        switch (status)
        {
            case RemoteChatStatusFilters.NeedsYou: NeedsYouCount = Math.Max(0, NeedsYouCount - 1); break;
            case RemoteChatStatusFilters.Working: WorkingCount = Math.Max(0, WorkingCount - 1); break;
            case RemoteChatStatusFilters.Unread: UnreadCount = Math.Max(0, UnreadCount - 1); break;
            case RemoteChatStatusFilters.Read: ReadCount = Math.Max(0, ReadCount - 1); break;
        }
    }

    private bool MatchesCompanionStatusFilter()
    {
        if (SelectedStatusFilter is null)
            return true;
        if (_companionSummary is not { } companion)
            return false;
        return string.Equals(RemoteChatStatusFilters.Classify(companion), SelectedStatusFilter, StringComparison.Ordinal)
            || companion.Id == _retainedFilteredChatId;
    }

    private void AdjustStatusCounts(string? previousStatus, string? nextStatus)
    {
        if (previousStatus is null || nextStatus is null || string.Equals(previousStatus, nextStatus, StringComparison.Ordinal))
            return;

        DecrementStatusCount(previousStatus);
        IncrementStatusCount(nextStatus);
    }

    private RemoteChatStatusCounts ComputeLocalStatusCounts(string query)
    {
        int needsYou = 0, working = 0, unread = 0, read = 0;
        var seen = new HashSet<Guid>();
        foreach (var group in _source)
        {
            foreach (var chat in group.Chats)
            {
                if (!seen.Add(chat.Id) || !MatchesScopeFilter(chat, query))
                    continue;

                switch (RemoteChatStatusFilters.Classify(chat))
                {
                    case RemoteChatStatusFilters.NeedsYou: needsYou++; break;
                    case RemoteChatStatusFilters.Working: working++; break;
                    case RemoteChatStatusFilters.Unread: unread++; break;
                    default: read++; break;
                }
            }
        }

        return new RemoteChatStatusCounts(needsYou, working, unread, read);
    }

    private static string StatusGroupLabel(string statusKey) => statusKey switch
    {
        RemoteChatStatusFilters.NeedsYou => ChatSessionStrings.ChatStatusNeedsYou,
        RemoteChatStatusFilters.Working => ChatSessionStrings.ChatStatusWorking,
        RemoteChatStatusFilters.Unread => ChatSessionStrings.ChatStatusUnread,
        _ => ChatSessionStrings.ChatStatusRead
    };

    public void Apply(IEnumerable<RemoteChatGroup> groups)
    {
        LoadErrorText = null;
        _serverPaged = false;
        _hasServerStatusCounts = false;
        _serverHasMore = false;
        _locallyRetainedChatId = null;
        var hadChats = TotalChats > 0;
        var previousIds = _source.SelectMany(group => group.Chats).Select(chat => chat.Id).ToHashSet();
        _source = groups.ToList();
        if (_showCompanionShortcut)
            SetCompanion(_source.SelectMany(group => group.Chats).FirstOrDefault(chat => chat.IsCompanion));
        var currentIds = _source.SelectMany(group => group.Chats).Select(chat => chat.Id).ToHashSet();
        var totalChats = _source.Sum(group => group.Chats.Count);

        if (!hadChats || totalChats == 0)
            _visibleLimit = InitialVisibleChatLimit;
        InferGroupLabels();

        if (_totalChatCount != totalChats)
        {
            _totalChatCount = totalChats;
            OnPropertyChanged(nameof(TotalChats));
            OnPropertyChanged(nameof(ShowStatusFilterBar));
        }

        Rebuild();

        foreach (var removedId in previousIds.Where(id => !currentIds.Contains(id)))
            ChatRemoved?.Invoke(removedId);
    }

    public void Apply(RemoteChatPage page, bool reset = true)
    {
        ApplyCompanionPage(page);
        LoadErrorText = null;
        _serverPaged = true;
        _hasServerStatusCounts = page.StatusCounts is not null;
        _pinnedGroupLabel = page.PinnedGroupLabel;
        _todayGroupLabel = page.TodayGroupLabel;

        (RemoteChat Chat, string GroupLabel, string? GroupStatusKey)? preservedRetained = null;
        if (reset
            && SelectedStatusFilter is not null
            && _retainedFilteredChatId is { } retainedId
            && !page.RemovedChatIds.Contains(retainedId))
        {
            var query = SearchText.Trim();
            foreach (var group in _source)
            {
                var match = group.Chats.FirstOrDefault(chat => chat.Id == retainedId);
                if (match is not null && MatchesScopeFilter(match, query))
                {
                    preservedRetained = (match, group.Label, group.StatusKey);
                    break;
                }
            }
        }

        if (reset)
        {
            _source = [];
            _locallyRetainedChatId = null;
        }

        MergePage(page);

        if (preservedRetained is { } retained
            && !(_showCompanionShortcut && retained.Chat.IsCompanion)
            && !_source.Any(group => group.Chats.Any(chat => chat.Id == retained.Chat.Id)))
        {
            var pageGroupedByStatus = string.Equals(
                RemoteChatGroupBy.Normalize(page.GroupBy),
                RemoteChatGroupBy.Status,
                StringComparison.Ordinal);

            RemoteChatGroup? targetGroup;
            if (pageGroupedByStatus)
            {
                var targetStatusKey = RemoteChatStatusFilters.Normalize(page.Status) ?? SelectedStatusFilter;
                var targetLabel = targetStatusKey is not null
                    ? StatusGroupLabel(targetStatusKey)
                    : retained.GroupLabel;
                targetGroup = _source.FirstOrDefault(group =>
                    targetStatusKey is not null
                        ? string.Equals(group.StatusKey, targetStatusKey, StringComparison.Ordinal)
                        : string.Equals(group.Label, targetLabel, StringComparison.Ordinal));
                if (targetGroup is null)
                {
                    targetGroup = new RemoteChatGroup
                    {
                        Label = targetLabel,
                        StatusKey = targetStatusKey,
                        Chats = []
                    };
                    _source.Insert(0, targetGroup);
                }
            }
            else
            {
                var targetLabel = !string.IsNullOrWhiteSpace(retained.GroupStatusKey)
                    ? (retained.Chat.IsPinned
                        ? (_pinnedGroupLabel ?? Strings.Get("Pinned"))
                        : (_todayGroupLabel ?? Strings.Get("Today")))
                    : retained.GroupLabel;
                targetGroup = _source.FirstOrDefault(group =>
                    string.IsNullOrWhiteSpace(group.StatusKey)
                    && string.Equals(group.Label, targetLabel, StringComparison.Ordinal));
                if (targetGroup is null)
                {
                    targetGroup = new RemoteChatGroup
                    {
                        Label = targetLabel,
                        Chats = []
                    };
                    _source.Insert(0, targetGroup);
                }
            }

            targetGroup.Chats.Insert(0, retained.Chat);
            _locallyRetainedChatId = retained.Chat.Id;
        }

        _loadedChatCount = _source.Sum(group => group.Chats.Count);
        _visibleLimit = _loadedChatCount;
        _serverHasMore = page.HasMore;
        if (_totalChatCount != page.TotalCount)
        {
            _totalChatCount = page.TotalCount;
            OnPropertyChanged(nameof(TotalChats));
            OnPropertyChanged(nameof(ShowStatusFilterBar));
        }

        if (page.StatusCounts is { } statusCounts)
            ApplyStatusCounts(statusCounts);
        else
            ApplyStatusCounts(ComputeLocalStatusCounts(SearchText.Trim()));

        Rebuild();
    }

    /// <summary>
    /// Applies a live push without reordering what the list shows, so rows never move under the
    /// user's finger. See <see cref="MergeLive"/>.
    /// </summary>
    public void ApplyLive(RemoteChatPage page, bool replace = false, bool isStreamReset = false)
    {
        lock (_livePagesDuringReads)
        {
            _liveSequence++;
            if (_firstPageReads > 0)
            {
                if (_livePagesDuringReads.Count >= MaxLivePagesDuringReads)
                    _livePagesDuringReads.RemoveAt(0);
                _livePagesDuringReads.Add((_liveSequence, page, replace, isStreamReset));
            }
        }

        ApplyLivePage(page, replace, isStreamReset);
    }

    /// <summary>
    /// Starts reading a first page over HTTP. Returns the push position the read must not undo,
    /// for <see cref="EndFirstPageRead"/>.
    /// </summary>
    internal long BeginFirstPageRead()
    {
        lock (_livePagesDuringReads)
        {
            _firstPageReads++;
            return _liveSequence;
        }
    }

    /// <summary>
    /// Ends a first-page read. When its page was applied, pushes that arrived after the read began
    /// are applied again on top of it.
    /// </summary>
    internal void EndFirstPageRead(long startedAt, bool applied)
    {
        (long Sequence, RemoteChatPage Page, bool Replace, bool IsStreamReset)[] replay = [];
        lock (_livePagesDuringReads)
        {
            if (applied && _liveSequence != startedAt)
                replay = [.. _livePagesDuringReads.Where(entry => entry.Sequence > startedAt)];

            if (--_firstPageReads <= 0)
            {
                _firstPageReads = 0;
                _livePagesDuringReads.Clear();
            }
        }

        if (replay.Length == 0)
            return;

        foreach (var (_, page, replace, isStreamReset) in replay)
            ApplyLivePage(page, replace, isStreamReset);
    }

    private void ApplyLivePage(RemoteChatPage page, bool replace, bool isStreamReset)
    {
        var usesServerCustomStatusView = ServerSupportsStatusFilters
            && (SelectedStatusFilter is not null || IsGroupedByStatus);
        if (replace
            && ProjectFilterId is null
            && string.IsNullOrWhiteSpace(SearchText)
            && !usesServerCustomStatusView)
        {
            Apply(page);
        }
        else
        {
            ApplyCompanionPage(page);
            MergeLive(page, forceReload: (replace || isStreamReset) && usesServerCustomStatusView);
        }
    }

    // The shortcut follows the all-chats feed, not the project page, status filter, or its paging cursor.
    internal void ApplyCompanionPage(RemoteChatPage page)
    {
        if (!_showCompanionShortcut || page.Offset != 0 || page.ProjectId is not null || page.Query is not null || page.Status is not null)
            return;

        var companion = page.Groups.SelectMany(group => group.Chats).FirstOrDefault(chat => chat.IsCompanion);
        if (companion is not null)
        {
            SetCompanion(companion);
            return;
        }

        if (_companionSummary is { } previous && page.RemovedChatIds.Contains(previous.Id))
        {
            SetCompanion(null);
            return;
        }

        if (!page.IsPatch
            && !string.Equals(RemoteChatGroupBy.Normalize(page.GroupBy), RemoteChatGroupBy.Status, StringComparison.Ordinal))
        {
            SetCompanion(null);
        }
    }

    internal void ApplyCompanionSetup(RemoteMyLumiSettings settings)
    {
        if (!_showCompanionShortcut)
            return;
        if (!settings.IsEnabled || settings.ChatId is not { } chatId)
        {
            SetCompanion(null);
            return;
        }

        var summary = _companionSummary is { } existing && existing.Id == chatId
            ? existing
            : new RemoteChat { Id = chatId, IsCompanion = true, LastModelUsed = settings.Model };
        summary.Title = settings.Profile.Name;
        summary.Companion = settings.Profile;
        SetCompanion(summary);
    }

    private void SetCompanion(RemoteChat? summary)
    {
        _companionSummary = summary;
        if (summary is null)
        {
            CompanionChat = null;
        }
        else if (CompanionChat is { } row && row.Id == summary.Id)
        {
            row.Update(summary);
            OnPropertyChanged(nameof(ShowCompanionChat));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(ShowClearStatusFilterButton));
        }
        else
        {
            CompanionChat = new ChatListItemViewModel(summary) { IsSelected = summary.Id == SelectedChatId };
        }
    }

    /// <summary>
    /// Merges a pushed page into the loaded rows. Rows update where they are; a new chat appears at
    /// the top of its group; a row moves only when its group changes (pinned or unpinned, or its
    /// first activity of the day); deleted chats disappear. Running chats therefore stop trading
    /// places at the top, and the desktop's recency order returns whenever the list is loaded again
    /// (opening it, filtering, reconnecting). A filtered list, search result, or status-grouped view
    /// updates the rows it already shows and reloads when membership or status bucket changes.
    /// </summary>
    private void MergeLive(RemoteChatPage page, bool forceReload = false)
    {
        _pinnedGroupLabel = page.PinnedGroupLabel;
        _todayGroupLabel = page.TodayGroupLabel;
        var query = SearchText.Trim();
        var serverAppliesStatusFilters = ServerSupportsStatusFilters;
        var serverCustomStatusView = serverAppliesStatusFilters && (SelectedStatusFilter is not null || IsGroupedByStatus);
        var filtered = query.Length > 0 || ProjectFilterId is not null || (serverAppliesStatusFilters && SelectedStatusFilter is not null);
        var customView = filtered || serverCustomStatusView;
        var needsReload = false;

        var appliedServerCounts = false;
        var previousStatusCounts = SnapshotStatusCounts();
        var liveCountsChanged = false;
        var previousActiveBucketCount = SelectedStatusFilter is not null ? CurrentStatusCount(SelectedStatusFilter) : 0;
        var nextActiveBucketCount = previousActiveBucketCount;
        var retainedLeftActiveBucket = false;

        // Unfiltered SSE pushes carry authoritative all-project status counts; update pills live.
        if (page.StatusCounts is { } liveCounts
            && ProjectFilterId is null
            && query.Length == 0)
        {
            liveCountsChanged = !previousStatusCounts.Equals(liveCounts);
            if (SelectedStatusFilter is not null)
                nextActiveBucketCount = liveCounts.CountFor(SelectedStatusFilter);
            ApplyStatusCounts(liveCounts);
            appliedServerCounts = true;
        }

        if (_showCompanionShortcut && !page.IsPatch && CompanionChat is null &&
            _source.SelectMany(group => group.Chats).FirstOrDefault(chat => chat.IsCompanion) is { } hidden)
            TakeLoadedChat(hidden.Id);

        if (page.RemovedChatIds.Count > 0)
        {
            var removedIds = page.RemovedChatIds.ToHashSet();
            if (_locallyRetainedChatId is { } localId && removedIds.Contains(localId))
                _locallyRetainedChatId = null;

            foreach (var group in _source)
            {
                if (!appliedServerCounts)
                {
                    foreach (var removed in group.Chats)
                    {
                        if (removedIds.Contains(removed.Id) && MatchesScopeFilter(removed, query))
                            DecrementStatusCount(RemoteChatStatusFilters.Classify(removed));
                    }
                }

                if (group.Chats.RemoveAll(chat => removedIds.Contains(chat.Id)) > 0)
                    needsReload = true;
            }
        }

        var groupOf = new Dictionary<Guid, RemoteChatGroup>();
        foreach (var group in _source)
        {
            foreach (var chat in group.Chats)
                groupOf[chat.Id] = group;
        }

        var arriving = new List<(string Label, RemoteChat Chat)>();
        foreach (var incomingGroup in page.Groups)
        {
            foreach (var incoming in incomingGroup.Chats)
            {
                if (incoming.IsCompanion && ProjectFilterId is not null)
                    continue;

                var current = groupOf.GetValueOrDefault(incoming.Id);
                var index = current?.Chats.FindIndex(chat => chat.Id == incoming.Id) ?? -1;
                if (current is null || index < 0)
                {
                    if (!customView)
                    {
                        arriving.Add((incomingGroup.Label, incoming));
                        if (!appliedServerCounts && MatchesScopeFilter(incoming, query))
                            IncrementStatusCount(RemoteChatStatusFilters.Classify(incoming));
                    }
                    else if (serverCustomStatusView && MatchesFilter(incoming, query))
                    {
                        needsReload = true;
                    }
                }
                else if (!customView && !string.Equals(current.Label, incomingGroup.Label, StringComparison.Ordinal))
                {
                    var previousChat = current.Chats[index];
                    if (!appliedServerCounts)
                    {
                        var wasInScope = MatchesScopeFilter(previousChat, query);
                        var isInScope = MatchesScopeFilter(incoming, query);
                        if (wasInScope && isInScope)
                            AdjustStatusCounts(RemoteChatStatusFilters.Classify(previousChat), RemoteChatStatusFilters.Classify(incoming));
                        else if (wasInScope)
                            DecrementStatusCount(RemoteChatStatusFilters.Classify(previousChat));
                        else if (isInScope)
                            IncrementStatusCount(RemoteChatStatusFilters.Classify(incoming));
                    }

                    current.Chats.RemoveAt(index);
                    groupOf.Remove(incoming.Id);
                    arriving.Add((incomingGroup.Label, incoming));
                }
                else
                {
                    var previousChat = current.Chats[index];
                    var previousStatus = RemoteChatStatusFilters.Classify(previousChat);
                    var nextStatus = RemoteChatStatusFilters.Classify(incoming);
                    if (!appliedServerCounts)
                    {
                        var wasInScope = MatchesScopeFilter(previousChat, query);
                        var isInScope = MatchesScopeFilter(incoming, query);
                        if (wasInScope && isInScope)
                            AdjustStatusCounts(previousStatus, nextStatus);
                        else if (wasInScope)
                            DecrementStatusCount(previousStatus);
                        else if (isInScope)
                            IncrementStatusCount(nextStatus);
                    }

                    if (SelectedStatusFilter is not null
                        && incoming.Id == _retainedFilteredChatId
                        && string.Equals(previousStatus, SelectedStatusFilter, StringComparison.Ordinal)
                        && !string.Equals(nextStatus, SelectedStatusFilter, StringComparison.Ordinal))
                    {
                        retainedLeftActiveBucket = true;
                    }

                    current.Chats[index] = incoming;
                    if (filtered && !MatchesFilter(incoming, query))
                        needsReload = true;
                    else if (serverAppliesStatusFilters
                             && IsGroupedByStatus
                             && !string.Equals(previousStatus, nextStatus, StringComparison.Ordinal)
                             && incoming.Id != _retainedFilteredChatId)
                        needsReload = true;
                }
            }
        }

        if (appliedServerCounts && serverAppliesStatusFilters)
        {
            if (SelectedStatusFilter is not null)
            {
                var expectedDelta = retainedLeftActiveBucket ? -1 : 0;
                if (nextActiveBucketCount - previousActiveBucketCount != expectedDelta)
                    needsReload = true;
            }
            else if (IsGroupedByStatus && liveCountsChanged)
            {
                needsReload = true;
            }
        }

        // Inserted at the top in reverse, so they keep the desktop's newest-first order.
        for (var i = arriving.Count - 1; i >= 0; i--)
        {
            var (label, chat) = arriving[i];
            GetOrAddGroup(label, chat).Chats.Insert(0, chat);
        }

        _source.RemoveAll(group => group.Chats.Count == 0);
        if (!customView)
        {
            _serverPaged = true;
            _loadedChatCount = _source.Sum(group => group.Chats.Count);
            _serverHasMore = page.HasMore && ServerPageOffset < page.TotalCount;
            _visibleLimit = Math.Max(_visibleLimit, _loadedChatCount);
            if (_totalChatCount != page.TotalCount)
            {
                _totalChatCount = page.TotalCount;
                OnPropertyChanged(nameof(TotalChats));
                OnPropertyChanged(nameof(ShowStatusFilterBar));
            }
        }

        Rebuild();
        if (((customView && needsReload) || forceReload)
            && _pageSink is not null
            && (ProjectFilterId is not null || query.Length > 0 || serverAppliesStatusFilters))
        {
            QueueServerReload(debounce: false);
        }
    }

    /// <summary>A group for an arriving row: Pinned leads, date groups follow newest first.</summary>
    private RemoteChatGroup GetOrAddGroup(string label, RemoteChat chat)
    {
        if (_source.FirstOrDefault(group => string.Equals(group.Label, label, StringComparison.Ordinal))
            is { } existing)
        {
            return existing;
        }

        var added = new RemoteChatGroup { Label = label };
        var index = string.Equals(label, _pinnedGroupLabel, StringComparison.Ordinal)
            ? 0
            : _source.FindIndex(group =>
                !string.Equals(group.Label, _pinnedGroupLabel, StringComparison.Ordinal)
                && group.Chats.Count > 0
                && group.Chats.Max(row => row.UpdatedAt) < chat.UpdatedAt);
        _source.Insert(index < 0 ? _source.Count : index, added);
        return added;
    }

    public void SetUnread(Guid chatId, bool hasUnreadMessages)
    {
        var loaded = FindLoadedChat(chatId);
        var before = loaded is not null ? RemoteChatStatusFilters.Classify(loaded) : null;
        if (loaded is not null)
            loaded.HasUnreadMessages = hasUnreadMessages;
        if (FindChat(chatId) is { } realized)
            realized.HasUnreadMessages = hasUnreadMessages;
        OnRowStatusMutated(chatId, loaded, before);
        RefreshFoldedParentOf(chatId);
    }

    /// <summary>The visible row for a chat, if this list currently shows it.</summary>
    public ChatListItemViewModel? FindChat(Guid chatId) =>
        CompanionChat is { } companion && companion.Id == chatId ? companion : _realizedChats.GetValueOrDefault(chatId);

    /// <summary>The loaded summary for a chat, whether or not its row is realized.</summary>
    public RemoteChat? FindLoadedChat(Guid chatId) =>
        _companionSummary is { } companion && companion.Id == chatId ? companion
            : _source.SelectMany(group => group.Chats).FirstOrDefault(chat => chat.Id == chatId);

    public void SetRunning(Guid chatId, bool isRunning)
    {
        var loaded = FindLoadedChat(chatId);
        var before = loaded is not null ? RemoteChatStatusFilters.Classify(loaded) : null;
        if (loaded is not null)
            loaded.IsRunning = isRunning;
        if (FindChat(chatId) is { } realized)
            realized.IsRunning = isRunning;
        OnRowStatusMutated(chatId, loaded, before);
        RefreshFoldedParentOf(chatId);
    }

    public void SetPaused(Guid chatId, bool isPaused)
    {
        var loaded = FindLoadedChat(chatId);
        var before = loaded is not null ? RemoteChatStatusFilters.Classify(loaded) : null;
        if (loaded is not null)
            loaded.IsPaused = isPaused;
        if (FindChat(chatId) is { } realized)
            realized.IsPaused = isPaused;
        OnRowStatusMutated(chatId, loaded, before);
    }

    /// <summary>A pin made from the open chat, held until the PC's list arrives with it.</summary>
    public void SetPinned(Guid chatId, bool isPinned)
    {
        if (FindLoadedChat(chatId) is { } chat)
            chat.IsPinned = isPinned;
        if (FindChat(chatId) is { } realized)
            realized.IsPinned = isPinned;
    }

    /// <summary>A sub-chat moved to the top level from the phone, held until the PC's list arrives with it.</summary>
    public void SetTopLevel(Guid chatId)
    {
        if (FindLoadedChat(chatId) is not { ParentChatId: { } parentId } chat)
            return;

        chat.ParentChatId = null;
        chat.ParentChatTitle = null;
        if (FindLoadedChat(parentId) is { SubChatCount: > 0 } parent)
            parent.SubChatCount--;
        Rebuild();
    }

    public void SetSessionActive(Guid chatId, bool isSessionActive)
    {
        var loaded = FindLoadedChat(chatId);
        var before = loaded is not null ? RemoteChatStatusFilters.Classify(loaded) : null;
        if (loaded is not null)
            loaded.IsSessionActive = isSessionActive;
        if (FindChat(chatId) is { } realized)
            realized.IsSessionActive = isSessionActive;
        OnRowStatusMutated(chatId, loaded, before);
    }

    /// <summary>What the chat waits on the user for, as the PC's list and status say.</summary>
    public void SetAwaitingUser(Guid chatId, bool isAwaitingInput, bool replyAwaitsInput)
    {
        var loaded = FindLoadedChat(chatId);
        var before = loaded is not null ? RemoteChatStatusFilters.Classify(loaded) : null;
        if (loaded is not null)
        {
            loaded.IsAwaitingInput = isAwaitingInput;
            loaded.ReplyAwaitsInput = replyAwaitsInput;
        }
        if (FindChat(chatId) is { } realized)
        {
            realized.IsAwaitingInput = isAwaitingInput;
            realized.ReplyAwaitsInput = replyAwaitsInput;
        }
        OnRowStatusMutated(chatId, loaded, before);
        RefreshFoldedParentOf(chatId);
    }

    private void OnRowStatusMutated(Guid chatId, RemoteChat? loaded, string? previousStatus)
    {
        if (loaded is null)
            return;

        var nextStatus = RemoteChatStatusFilters.Classify(loaded);
        if (string.Equals(previousStatus, nextStatus, StringComparison.Ordinal))
            return;

        if (MatchesScopeFilter(loaded, SearchText.Trim()))
            AdjustStatusCounts(previousStatus, nextStatus);

        if (_companionSummary?.Id == chatId)
        {
            OnPropertyChanged(nameof(ShowCompanionChat));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(ShowClearStatusFilterButton));
        }

        if (SelectedStatusFilter is not null || IsGroupedByStatus)
        {
            if (UsesServerStatusFilters)
            {
                if (chatId != _retainedFilteredChatId && _companionSummary?.Id != chatId)
                    QueueServerReload(debounce: false);
            }
            else
            {
                Rebuild();
            }
        }
    }

    public void PromoteChat(RemoteChat incoming, bool isNewChat = false)
    {
        var existing = FindLoadedChat(incoming.Id) ??
            (_companionSummary?.Id == incoming.Id ? _companionSummary : null);
        var previousStatus = existing is not null ? RemoteChatStatusFilters.Classify(existing) : null;
        var promoted = new RemoteChat
        {
            Id = incoming.Id,
            Title = string.IsNullOrWhiteSpace(incoming.Title)
                ? existing?.Title ?? Strings.Get("NewChat")
                : incoming.Title,
            Preview = incoming.Preview ?? existing?.Preview,
            ProjectId = incoming.ProjectId ?? existing?.ProjectId,
            ProjectName = incoming.ProjectName ?? existing?.ProjectName,
            AgentId = incoming.AgentId ?? existing?.AgentId,
            AgentName = incoming.AgentName ?? existing?.AgentName,
            AgentGlyph = incoming.AgentGlyph ?? existing?.AgentGlyph,
            MessageCount = existing is null
                ? Math.Max(1, incoming.MessageCount)
                : Math.Max(incoming.MessageCount, existing.MessageCount),
            UpdatedAt = incoming.UpdatedAt == default ? DateTimeOffset.Now : incoming.UpdatedAt,
            IsPinned = existing?.IsPinned ?? incoming.IsPinned,
            IsRunning = incoming.IsRunning,
            IsPaused = incoming.IsPaused,
            IsSessionActive = incoming.IsSessionActive || incoming.IsRunning,
            HasUnreadMessages = existing?.HasUnreadMessages ?? incoming.HasUnreadMessages,
            IsAwaitingInput = incoming.IsAwaitingInput,
            ReplyAwaitsInput = incoming.ReplyAwaitsInput,
            LastModelUsed = incoming.LastModelUsed ?? existing?.LastModelUsed,
            IsCompanion = incoming.IsCompanion || existing?.IsCompanion == true,
            Companion = incoming.Companion ?? existing?.Companion,
            ParentChatId = incoming.ParentChatId ?? existing?.ParentChatId,
            ParentChatTitle = incoming.ParentChatTitle ?? existing?.ParentChatTitle,
            SubChatCount = existing?.SubChatCount ?? incoming.SubChatCount
        };
        var query = SearchText.Trim();
        var wasInScope = existing is not null && MatchesScopeFilter(existing, query);
        var isInScope = MatchesScopeFilter(promoted, query);
        var nextStatus = RemoteChatStatusFilters.Classify(promoted);

        if (_showCompanionShortcut && promoted.IsCompanion)
        {
            SetCompanion(promoted);
            if (ProjectFilterId is not null)
                return;
        }

        if (ProjectFilterId is not null && promoted.ProjectId != ProjectFilterId)
        {
            var removed = TakeLoadedChat(promoted.Id);
            if (wasInScope && previousStatus is not null)
                DecrementStatusCount(previousStatus);
            if (removed is not null)
                Rebuild();
            if (_serverPaged)
                QueueServerReload(debounce: false);
            return;
        }

        if (UsesServerStatusFilters && (SelectedStatusFilter is not null || IsGroupedByStatus))
        {
            var replaced = ReplaceLoadedChatInPlace(promoted);
            if (wasInScope && isInScope)
                AdjustStatusCounts(previousStatus, nextStatus);
            else if (wasInScope)
                DecrementStatusCount(previousStatus);
            else if (isInScope && (existing is not null || isNewChat))
                IncrementStatusCount(nextStatus);

            if (replaced)
                Rebuild();

            var statusChanged = previousStatus is not null
                && !string.Equals(previousStatus, nextStatus, StringComparison.Ordinal);
            if ((!replaced && MatchesFilter(promoted, query))
                || (replaced && statusChanged && (SelectedStatusFilter is null || promoted.Id != _retainedFilteredChatId)))
            {
                QueueServerReload(debounce: false);
            }
            return;
        }

        _ = TakeLoadedChat(incoming.Id);
        // A sub-chat at work brings its family up, as the PC lists it: right under its parent, in the parent's group
        // (Pinned for a pinned parent), and a new one counts in its parent at once.
        var parent = promoted.ParentChatId is { } parentId ? TakeLoadedChat(parentId) : null;
        InsertAtTop(promoted, groupedBy: parent);
        if (parent is not null)
        {
            if (existing is null && isNewChat)
                parent.SubChatCount++;
            InsertAtTop(parent);
        }

        if (existing is null && isNewChat)
        {
            if (isInScope)
            {
                _totalChatCount++;
                _loadedChatCount++;
                IncrementStatusCount(nextStatus);
            }
        }
        else if (wasInScope && isInScope)
        {
            AdjustStatusCounts(previousStatus, nextStatus);
        }
        else if (wasInScope)
        {
            DecrementStatusCount(previousStatus);
        }
        else if (isInScope)
        {
            IncrementStatusCount(nextStatus);
        }

        _visibleLimit = Math.Max(
            _visibleLimit,
            _source.Sum(group => group.Chats.Count));
        Rebuild();
    }

    private bool ReplaceLoadedChatInPlace(RemoteChat updated)
    {
        foreach (var group in _source)
        {
            var index = group.Chats.FindIndex(chat => chat.Id == updated.Id);
            if (index >= 0)
            {
                group.Chats[index] = updated;
                return true;
            }
        }

        return false;
    }

    /// <summary>Takes a chat's row out of the loaded list, if it is there.</summary>
    private RemoteChat? TakeLoadedChat(Guid chatId)
    {
        var group = _source.FirstOrDefault(candidate => candidate.Chats.Exists(chat => chat.Id == chatId));
        if (group is null)
            return null;

        var index = group.Chats.FindIndex(chat => chat.Id == chatId);
        var taken = group.Chats[index];
        group.Chats.RemoveAt(index);
        if (group.Chats.Count == 0)
            _source.Remove(group);
        return taken;
    }

    /// <summary>
    /// Puts a row first in Pinned or Today, where the PC lists the chat that last moved. A sub-chat goes where
    /// its family is listed (<paramref name="groupedBy"/>, its parent).
    /// </summary>
    private void InsertAtTop(RemoteChat chat, RemoteChat? groupedBy = null)
    {
        // As the PC lists them: My Lumi is pinned whatever its own pin says, and stays the first pinned chat.
        var lead = groupedBy ?? chat;
        var pinned = lead.IsPinned || lead.IsCompanion;
        var targetLabel = pinned
            ? _pinnedGroupLabel
            : _todayGroupLabel;
        var target = _source.FirstOrDefault(group =>
            string.Equals(group.Label, targetLabel, StringComparison.Ordinal));
        if (target is null)
        {
            target = new RemoteChatGroup { Label = targetLabel };
            var targetIndex = pinned ? 0 : _source.FindIndex(group =>
                !string.Equals(
                    group.Label,
                    _pinnedGroupLabel,
                    StringComparison.Ordinal));
            _source.Insert(targetIndex < 0 ? _source.Count : targetIndex, target);
        }
        target.Chats.Insert(!chat.IsCompanion && target.Chats is [{ IsCompanion: true }, ..] ? 1 : 0, chat);
    }

    private void InferGroupLabels()
    {
        var pinned = _source.FirstOrDefault(group =>
            group.Chats.Any(chat => chat.IsPinned));
        if (pinned is not null)
            _pinnedGroupLabel = pinned.Label;

        var today = DateTimeOffset.Now.Date;
        var todayGroup = _source.FirstOrDefault(group =>
            group.Chats.Any(chat => !chat.IsPinned && chat.UpdatedAt.Date == today));
        if (todayGroup is not null)
            _todayGroupLabel = todayGroup.Label;
    }

    partial void OnSearchTextChanged(string value)
    {
        if (_suppressFilterReload)
            return;

        if (_pageSink is null)
            _hasServerStatusCounts = false;

        QueueServerReload(debounce: true);
    }

    partial void OnSelectedChatIdChanged(Guid oldValue, Guid newValue)
    {
        if (FindChat(oldValue) is { } oldChat)
            oldChat.IsSelected = false;

        if (FindChat(newValue) is { } newChat)
            newChat.IsSelected = true;

        var previousRetained = _retainedFilteredChatId;
        _retainedFilteredChatId = SelectedStatusFilter is not null && newValue != Guid.Empty
            ? newValue
            : null;

        // An opened sub-chat shows under its parent, as on the PC, so a folded family unfolds.
        if (FindLoadedChat(newValue)?.ParentChatId is { } parentId && _foldedParents.Remove(parentId))
        {
            Rebuild();
            return;
        }

        if (previousRetained is { } oldRetained
            && oldRetained != _retainedFilteredChatId
            && SelectedStatusFilter is not null
            && FindLoadedChat(oldRetained) is { } oldLoaded
            && !MatchesFilter(oldLoaded, SearchText.Trim()))
        {
            if (UsesServerStatusFilters)
                QueueServerReload(debounce: false);
            else
                Rebuild();
        }

        RefreshFoldedParentOf(oldValue);
    }

    private void ResetPageAndRebuild()
    {
        _visibleLimit = InitialVisibleChatLimit;
        Rebuild();
    }

    private void Rebuild()
    {
        var query = SearchText.Trim();
        var projected = new List<(string Label, string? StatusKey, List<RemoteChat> Chats)>();
        var remainingVisibleSlots = _visibleLimit;
        var serverAppliesStatusFilters = UsesServerStatusFilters;
        var usesServerTotalCount = _serverPaged && (serverAppliesStatusFilters || SelectedStatusFilter is null);
        var matchingChatCount = usesServerTotalCount ? _totalChatCount : 0;
        var visibleChatCount = 0;
        var subChats = GatherSubChats(query);

        if (!serverAppliesStatusFilters && !_hasServerStatusCounts)
            ApplyStatusCounts(ComputeLocalStatusCounts(query));

        // The production source is already a server-filtered (and optionally status-grouped) page
        // when the connected server advertises chat-status-filters-v1. Older servers, tests, and
        // offline fixtures apply the same predicate and status-grouping locally over loaded chats.
        if (!serverAppliesStatusFilters && IsGroupedByStatus)
        {
            var buckets = new Dictionary<string, List<(RemoteChat Lead, List<RemoteChat>? Children, int Order)>>(StringComparer.Ordinal)
            {
                [RemoteChatStatusFilters.NeedsYou] = [],
                [RemoteChatStatusFilters.Working] = [],
                [RemoteChatStatusFilters.Unread] = [],
                [RemoteChatStatusFilters.Read] = []
            };

            var order = 0;
            foreach (var group in _source)
            {
                foreach (var chat in group.Chats)
                {
                    if (_showCompanionShortcut && chat.IsCompanion)
                    {
                        if (usesServerTotalCount)
                            matchingChatCount--;
                        continue;
                    }

                    if (!MatchesFilter(chat, query))
                        continue;

                    if (!usesServerTotalCount)
                        matchingChatCount++;
                    if (chat.ParentChatId is { } parentId && subChats.ContainsKey(parentId))
                        continue;

                    subChats.TryGetValue(chat.Id, out var children);
                    string bucketKey;
                    if (SelectedStatusFilter is not null)
                    {
                        bucketKey = SelectedStatusFilter;
                    }
                    else
                    {
                        bucketKey = RemoteChatStatusFilters.Classify(chat);
                        if (children is not null)
                        {
                            var bestRank = RemoteChatStatusFilters.UrgencyRank(bucketKey);
                            foreach (var child in children)
                            {
                                var childStatus = RemoteChatStatusFilters.Classify(child);
                                var childRank = RemoteChatStatusFilters.UrgencyRank(childStatus);
                                if (childRank < bestRank)
                                {
                                    bestRank = childRank;
                                    bucketKey = childStatus;
                                }
                            }
                        }
                    }

                    buckets[bucketKey].Add((chat, children, order++));
                }
            }

            foreach (var statusKey in RemoteChatStatusFilters.Ordered)
            {
                var entries = buckets[statusKey];
                if (entries.Count == 0)
                    continue;

                entries.Sort(static (a, b) =>
                {
                    var aPinned = a.Lead.IsPinned || a.Lead.IsCompanion;
                    var bPinned = b.Lead.IsPinned || b.Lead.IsCompanion;
                    if (aPinned != bPinned)
                        return aPinned ? -1 : 1;

                    var aTime = a.Lead.UpdatedAt;
                    if (a.Children is not null)
                    {
                        foreach (var child in a.Children)
                            if (child.UpdatedAt > aTime) aTime = child.UpdatedAt;
                    }
                    var bTime = b.Lead.UpdatedAt;
                    if (b.Children is not null)
                    {
                        foreach (var child in b.Children)
                            if (child.UpdatedAt > bTime) bTime = child.UpdatedAt;
                    }
                    var timeCmp = bTime.CompareTo(aTime);
                    return timeCmp != 0 ? timeCmp : a.Order.CompareTo(b.Order);
                });

                List<RemoteChat>? visibleChats = null;
                foreach (var (lead, children, _) in entries)
                {
                    IEnumerable<RemoteChat> rows = children is not null && !_foldedParents.Contains(lead.Id)
                        ? children.Prepend(lead)
                        : [lead];
                    foreach (var row in rows)
                    {
                        if (remainingVisibleSlots == 0)
                            break;

                        (visibleChats ??= []).Add(row);
                        remainingVisibleSlots--;
                        visibleChatCount++;
                    }
                }

                if (visibleChats is not null)
                    projected.Add((StatusGroupLabel(statusKey), statusKey, visibleChats));
            }
        }
        else
        {
            foreach (var group in _source)
            {
                List<RemoteChat>? visibleChats = null;

                foreach (var chat in group.Chats)
                {
                    if (_showCompanionShortcut && chat.IsCompanion)
                    {
                        if (usesServerTotalCount)
                            matchingChatCount--;
                        continue;
                    }

                    if (!MatchesFilter(chat, query))
                        continue;

                    if (!usesServerTotalCount)
                        matchingChatCount++;
                    // A sub-chat shows under its parent, and a folded parent keeps its sub-chats out of sight.
                    if (chat.ParentChatId is { } parentId && subChats.ContainsKey(parentId))
                        continue;

                    IEnumerable<RemoteChat> rows = subChats.TryGetValue(chat.Id, out var children)
                                                   && !_foldedParents.Contains(chat.Id)
                        ? children.Prepend(chat)
                        : [chat];
                    foreach (var row in rows)
                    {
                        if (remainingVisibleSlots == 0)
                            break;

                        (visibleChats ??= []).Add(row);
                        remainingVisibleSlots--;
                        visibleChatCount++;
                    }
                }

                if (visibleChats is not null)
                    projected.Add((group.Label, group.StatusKey, visibleChats));
            }
        }

        var visibleIds = projected
            .SelectMany(group => group.Chats)
            .Select(chat => chat.Id)
            .ToHashSet();

        foreach (var id in _realizedChats.Keys.Where(id => !visibleIds.Contains(id)).ToArray())
            _realizedChats.Remove(id);

        // Rebuilding in place (rather than clearing) keeps scroll position stable while typing and
        // preserves row instances across server updates.
        for (var i = 0; i < projected.Count; i++)
        {
            var (label, statusKey, chats) = projected[i];

            var existingGroup = Groups.FirstOrDefault(group => group.Label == label);
            if (existingGroup is null)
                Groups.Insert(i, new ChatGroupViewModel(label, statusKey));
            else
            {
                existingGroup.StatusKey = statusKey;
                if (!ReferenceEquals(Groups[i], existingGroup))
                    Groups.Move(Groups.IndexOf(existingGroup), i);
            }

            var target = Groups[i].Chats;
            for (var j = 0; j < chats.Count; j++)
            {
                var sourceChat = chats[j];
                if (_realizedChats.TryGetValue(sourceChat.Id, out var chat))
                    chat.Update(sourceChat);
                else
                    _realizedChats.Add(sourceChat.Id, chat = new ChatListItemViewModel(sourceChat));

                chat.IsSelected = sourceChat.Id == SelectedChatId;
                LayOutFamily(chat, sourceChat, subChats);

                if (j < target.Count && ReferenceEquals(target[j], chat))
                    continue;
                var existingIndex = target.IndexOf(chat);
                if (existingIndex >= 0)
                    target.Move(existingIndex, j);
                else
                    target.Insert(j, chat);
            }

            while (target.Count > chats.Count)
                target.RemoveAt(target.Count - 1);
        }

        while (Groups.Count > projected.Count)
            Groups.RemoveAt(Groups.Count - 1);

        _matchingChatCount = Math.Max(Math.Max(0, matchingChatCount), visibleChatCount);
        _visibleChatCount = visibleChatCount;
        OnPropertyChanged(nameof(MatchingChatCount));
        OnPropertyChanged(nameof(VisibleChatCount));
        OnPropertyChanged(nameof(HasMoreChats));
        OnPropertyChanged(nameof(VisibleChatCountLabel));
        OnPropertyChanged(nameof(ShowCompanionChat));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowRefreshingBar));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowClearStatusFilterButton));
        OnPropertyChanged(nameof(ShowStatusFilterBar));
        OnPropertyChanged(nameof(ResultsLabel));
        Rebuilt?.Invoke();
    }

    /// <summary>Raised whenever the loaded rows were laid out again, so what the shell shows of them can follow.</summary>
    public event Action? Rebuilt;

    private bool MatchesScopeFilter(RemoteChat chat, string query)
    {
        // The project filter is a hard gate: a chat outside the active project is not in the
        // list at all, however well it matches the search text.
        if (ProjectFilterId is { } projectId && chat.ProjectId != projectId)
            return false;

        return query.Length == 0 ||
               chat.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               (chat.Preview?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (chat.ProjectName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private bool MatchesFilter(RemoteChat chat, string query)
    {
        if (!MatchesScopeFilter(chat, query))
            return false;

        if (SelectedStatusFilter is null)
            return true;

        if (_retainedFilteredChatId == chat.Id)
            return true;

        return string.Equals(RemoteChatStatusFilters.Classify(chat), SelectedStatusFilter, StringComparison.Ordinal);
    }

    /// <summary>Folds a parent's sub-chats away, or brings them back, as its pill does on the PC.</summary>
    [RelayCommand]
    private void ToggleSubChats(ChatListItemViewModel? parent)
    {
        if (parent is null)
            return;

        if (!_foldedParents.Remove(parent.Id))
            _foldedParents.Add(parent.Id);
        Rebuild();
    }

    /// <summary>
    /// The sub-chats this list nests, by parent: those whose parent it shows too. The PC sends each family together,
    /// newest first, but a push puts a new chat at the top of its group, so they are gathered wherever they arrived,
    /// in the order the list holds them: a live update changes a row where it is, never the order under the user's
    /// finger. Search and status-filtered results stand alone, as the PC lists them.
    /// </summary>
    private Dictionary<Guid, List<RemoteChat>> GatherSubChats(string query)
    {
        var subChats = new Dictionary<Guid, List<RemoteChat>>();
        if (query.Length > 0 || SelectedStatusFilter is not null)
            return subChats;

        var shown = _source.SelectMany(group => group.Chats).Where(chat => MatchesFilter(chat, query)).ToList();
        var shownIds = shown.Select(chat => chat.Id).ToHashSet();
        foreach (var chat in shown)
        {
            if (chat.ParentChatId is not { } parentId || !shownIds.Contains(parentId))
                continue;
            if (!subChats.TryGetValue(parentId, out var siblings))
                subChats[parentId] = siblings = [];
            siblings.Add(chat);
        }

        return subChats;
    }

    /// <summary>Places a row in its family: under its parent on the branch, or heading the sub-chats its pill folds.</summary>
    private void LayOutFamily(
        ChatListItemViewModel row,
        RemoteChat chat,
        Dictionary<Guid, List<RemoteChat>> subChats)
    {
        var siblings = chat.ParentChatId is { } parentId ? subChats.GetValueOrDefault(parentId) : null;
        row.IsNested = siblings is not null;
        row.IsLastSubChat = siblings is not null && ReferenceEquals(siblings[^1], chat);
        var children = subChats.GetValueOrDefault(chat.Id);
        row.NestedSubChatCount = children?.Count ?? 0;
        row.AreSubChatsFolded = children is not null && _foldedParents.Contains(chat.Id);
        ShowFoldedState(row, children);
    }

    /// <summary>A folded parent's pill shows what its hidden sub-chats would: their most urgent dot, and the open chat.</summary>
    private void ShowFoldedState(ChatListItemViewModel parent, IReadOnlyList<RemoteChat>? children)
    {
        IReadOnlyList<RemoteChat> hidden = parent.AreSubChatsFolded && children is not null ? children : [];
        parent.FoldedSignal = hidden.Count == 0
            ? ChatRowSignal.None
            : hidden.Max(child => ChatListItemViewModel.SignalOf(child));
        parent.HoldsSelectedSubChat = hidden.Any(child => child.Id == SelectedChatId);
    }

    /// <summary>A sub-chat folded out of sight changed: its parent's pill shows it.</summary>
    private void RefreshFoldedParentOf(Guid chatId)
    {
        if (FindLoadedChat(chatId)?.ParentChatId is { } parentId
            && _foldedParents.Contains(parentId)
            && _realizedChats.TryGetValue(parentId, out var parent))
        {
            ShowFoldedState(parent, GatherSubChats(SearchText.Trim()).GetValueOrDefault(parentId));
        }
    }

    [RelayCommand]
    private async Task LoadMoreChatsAsync()
    {
        if (!HasMoreChats)
            return;

        if (_serverPaged && _pageSink is not null)
        {
            var generation = Volatile.Read(ref _reloadGeneration);
            var offset = ServerPageOffset;
            var query = SearchText.Trim();
            var projectId = ProjectFilterId;
            var expectsServerStatusFilters = ServerSupportsStatusFilters;
            var status = expectsServerStatusFilters ? SelectedStatusFilter : null;
            var groupBy = expectsServerStatusFilters ? CurrentGroupByWire : null;
            var cancellationToken = _reloadCts?.Token ?? CancellationToken.None;
            IsRefreshing = true;
            LoadErrorText = null;
            try
            {
                var page = await _pageSink.GetChatPageAsync(
                    offset,
                    ChatPageSize,
                    query,
                    projectId,
                    cancellationToken,
                    status,
                    groupBy);
                var statusViewMatches = expectsServerStatusFilters
                    ? ServerSupportsStatusFilters
                      && string.Equals(status, SelectedStatusFilter, StringComparison.Ordinal)
                      && string.Equals(groupBy, CurrentGroupByWire, StringComparison.Ordinal)
                      && string.Equals(RemoteChatStatusFilters.Normalize(page?.Status), status, StringComparison.Ordinal)
                      && string.Equals(RemoteChatGroupBy.Normalize(page?.GroupBy), groupBy, StringComparison.Ordinal)
                    : !ServerSupportsStatusFilters
                      && RemoteChatStatusFilters.Normalize(page?.Status) is null
                      && string.Equals(RemoteChatGroupBy.Normalize(page?.GroupBy), RemoteChatGroupBy.Date, StringComparison.Ordinal);
                if (page is not null
                    && generation == Volatile.Read(ref _reloadGeneration)
                    && offset == ServerPageOffset
                    && string.Equals(query, SearchText.Trim(), StringComparison.Ordinal)
                    && projectId == ProjectFilterId
                    && page.Offset == offset
                    && string.Equals(page.Query ?? "", query, StringComparison.Ordinal)
                    && page.ProjectId == projectId
                    && statusViewMatches)
                {
                    Apply(page, reset: false);
                }
                else if (page is null && generation == Volatile.Read(ref _reloadGeneration)
                         && !cancellationToken.IsCancellationRequested)
                {
                    LoadErrorText = Strings.Get("LoadMoreChatsFailed");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            finally
            {
                if (generation == Volatile.Read(ref _reloadGeneration))
                    IsRefreshing = false;
            }
            return;
        }

        _visibleLimit = Math.Min(MatchingChatCount, _visibleLimit + ChatPageSize);
        Rebuild();
    }

    public Task RefreshFromServerAsync()
    {
        if (_pageSink is not null)
            return ReloadServerAsync(debounce: false);

        ResetPageAndRebuild();
        return Task.CompletedTask;
    }

    private void QueueServerReload(bool debounce)
    {
        if (_pageSink is null)
        {
            ResetPageAndRebuild();
            return;
        }

        _ = ReloadServerAsync(debounce);
    }

    private async Task ReloadServerAsync(bool debounce)
    {
        var generation = Interlocked.Increment(ref _reloadGeneration);
        var current = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _reloadCts, current);
        previous?.Cancel();
        previous?.Dispose();
        var cancellationToken = current.Token;
        IsRefreshing = true;
        LoadErrorText = null;
        var readStartedAt = BeginFirstPageRead();
        var applied = false;

        try
        {
            if (debounce)
                await Task.Delay(200, cancellationToken);

            var query = SearchText.Trim();
            var projectId = ProjectFilterId;
            var expectsServerStatusFilters = ServerSupportsStatusFilters;
            var status = expectsServerStatusFilters ? SelectedStatusFilter : null;
            var groupBy = expectsServerStatusFilters ? CurrentGroupByWire : null;

            var page = await _pageSink!.GetChatPageAsync(
                0,
                InitialVisibleChatLimit,
                SearchText,
                projectId,
                cancellationToken,
                status,
                groupBy);
            var statusViewMatches = expectsServerStatusFilters
                ? ServerSupportsStatusFilters
                  && string.Equals(status, SelectedStatusFilter, StringComparison.Ordinal)
                  && string.Equals(groupBy, CurrentGroupByWire, StringComparison.Ordinal)
                  && string.Equals(RemoteChatStatusFilters.Normalize(page?.Status), status, StringComparison.Ordinal)
                  && string.Equals(RemoteChatGroupBy.Normalize(page?.GroupBy), groupBy, StringComparison.Ordinal)
                : !ServerSupportsStatusFilters
                  && RemoteChatStatusFilters.Normalize(page?.Status) is null
                  && string.Equals(RemoteChatGroupBy.Normalize(page?.GroupBy), RemoteChatGroupBy.Date, StringComparison.Ordinal);
            if (page is not null
                && generation == Volatile.Read(ref _reloadGeneration)
                && !cancellationToken.IsCancellationRequested
                && page.Offset == 0
                && string.Equals(page.Query ?? "", query, StringComparison.Ordinal)
                && string.Equals(query, SearchText.Trim(), StringComparison.Ordinal)
                && page.ProjectId == projectId
                && projectId == ProjectFilterId
                && statusViewMatches)
            {
                Apply(page);
                applied = true;
            }
            else if (page is null && generation == Volatile.Read(ref _reloadGeneration)
                     && !cancellationToken.IsCancellationRequested)
            {
                LoadErrorText = Strings.Get("UpdateChatsFailed");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            EndFirstPageRead(readStartedAt, applied);
            if (generation == Volatile.Read(ref _reloadGeneration))
                IsRefreshing = false;
        }
    }

    private void MergePage(RemoteChatPage page)
    {
        var incomingIds = page.Groups.SelectMany(group => group.Chats).Select(chat => chat.Id).ToHashSet();
        if (_locallyRetainedChatId is { } localId && incomingIds.Contains(localId))
            _locallyRetainedChatId = null;

        foreach (var group in _source)
            group.Chats.RemoveAll(chat => incomingIds.Contains(chat.Id));
        _source.RemoveAll(group => group.Chats.Count == 0);
        foreach (var incomingGroup in page.Groups)
        {
            var target = _source.FirstOrDefault(group =>
                string.Equals(group.Label, incomingGroup.Label, StringComparison.Ordinal));
            if (target is null)
            {
                target = new RemoteChatGroup { Label = incomingGroup.Label, StatusKey = incomingGroup.StatusKey };
                _source.Add(target);
            }
            else if (incomingGroup.StatusKey is not null)
            {
                target.StatusKey = incomingGroup.StatusKey;
            }

            foreach (var incoming in incomingGroup.Chats)
            {
                var existingIndex = target.Chats.FindIndex(chat => chat.Id == incoming.Id);
                if (existingIndex >= 0)
                    target.Chats[existingIndex] = incoming;
                else
                    target.Chats.Add(incoming);
            }
        }
    }

    [RelayCommand]
    private void OpenChat(ChatListItemViewModel? chat)
    {
        if (chat is null)
            return;

        SelectedChatId = chat.Id;
        ChatActivated?.Invoke(chat.Id, chat.Title, chat.LastModelUsed);
    }

    /// <summary>
    /// Opens a blank chat locally WITHOUT creating anything on the PC.
    ///
    /// <para>This used to call <c>create_chat</c> immediately, so every tap left an empty "New Chat"
    /// in the history — and tapping it a few times while deciding what to ask littered the list with
    /// them. The desktop and ChatGPT both treat a new chat as an intent, not an object: it exists
    /// once you say something. <c>SendAsync</c> already creates the chat when it fires with no
    /// <c>ChatId</c>, and <c>_pendingConfiguration</c> already stages model/agent/project choices
    /// made before that, so deferring costs nothing.</para>
    /// </summary>
    [RelayCommand]
    private void NewChat()
    {
        SelectedChatId = Guid.Empty;
        ChatActivated?.Invoke(Guid.Empty, Strings.Get("NewChat"), null);
    }

    public void Dispose()
    {
        var reload = Interlocked.Exchange(ref _reloadCts, null);
        reload?.Cancel();
        reload?.Dispose();
    }
}

public interface IRemoteChatPageSink
{
    bool SupportsServerStatusFilters => true;

    Task<RemoteChatPage?> GetChatPageAsync(
        int offset,
        int limit,
        string? query,
        Guid? projectId,
        CancellationToken cancellationToken,
        string? status = null,
        string? groupBy = null);
}
