using System.Collections;
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.UI;
using StrataTheme.Controls;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class ChatListItemViewModel : ObservableObject, IChatRow
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    private string _title = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompanionPreview))]
    private string? _preview;
    [ObservableProperty] private Guid? _projectId;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    [NotifyPropertyChangedFor(nameof(SidebarDetails))]
    [NotifyPropertyChangedFor(nameof(ProjectBadgeText))]
    [NotifyPropertyChangedFor(nameof(ShowProjectBadge))]
    private string? _projectName;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TagColor))]
    [NotifyPropertyChangedFor(nameof(TagName))]
    [NotifyPropertyChangedFor(nameof(SidebarDetails))]
    [NotifyPropertyChangedFor(nameof(HasTag))]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    private RemoteChatTag? _tag;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    [NotifyPropertyChangedFor(nameof(HasBackgroundActivity))]
    private bool _isPaused;
    [ObservableProperty] private Guid? _agentId;
    [ObservableProperty] private string? _agentName;
    [ObservableProperty] private string _agentGlyph = "";
    [ObservableProperty] private bool _isPinned;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundActivity))]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    [NotifyPropertyChangedFor(nameof(CompanionPresence))]
    [NotifyPropertyChangedFor(nameof(CompanionPreview))]
    private bool _isRunning;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundActivity))]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    [NotifyPropertyChangedFor(nameof(CompanionPresence))]
    private bool _isSessionActive;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    [NotifyPropertyChangedFor(nameof(ReadStateActionLabel))]
    private bool _hasUnreadMessages;
    /// <summary>The PC's session is blocked on the user: a question, form or approval.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    private bool _isAwaitingInput;
    /// <summary>The latest reply ends with a form or a pick the user hasn't answered.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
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
    [ObservableProperty] private CompanionFace? _companionFace;
    /// <summary>The chat this one is a sub-chat of, as the PC nests it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSubChat))]
    private Guid? _parentChatId;
    [ObservableProperty] private string? _parentChatTitle;
    /// <summary>How many sub-chats the PC holds under this chat. Deleting it deletes them too.</summary>
    [ObservableProperty] private int _subChatCount;

    // Where the list lays the row out, set as it nests sub-chats under their parents (ChatListViewModel).
    /// <summary>The row sits under its parent, on the branch drawn in its indent.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSubChat))]
    [NotifyPropertyChangedFor(nameof(ShowProjectBadge))]
    private bool _isNested;
    /// <summary>The last sub-chat under its parent: the branch ends at it.</summary>
    [ObservableProperty] private bool _isLastSubChat;
    /// <summary>How many sub-chats the list nests under the row. Its pill counts them, and folds them away.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSubChats))]
    [NotifyPropertyChangedFor(nameof(SubChatCount))]
    private int _nestedSubChatCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSubChatsExpanded))]
    private bool _areSubChatsFolded;
    /// <summary>Folded, the pill wears the dot its most urgent sub-chat's row would show.</summary>
    [ObservableProperty] private ChatListState _collapsedSubChatState;
    /// <summary>Folded, one of its sub-chats is the open chat: the pill is tinted, to say where it went.</summary>
    [ObservableProperty] private bool _holdsActiveSubChat;
    /// <summary>The list spans projects, so its rows say which one they belong to.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProjectBadge))]
    private bool _listSpansProjects;

    public Guid Id { get; private set; }

    public bool HasProject => !string.IsNullOrWhiteSpace(ProjectName);

    public bool HasAgent => !string.IsNullOrWhiteSpace(AgentName);

    public string? ProjectBadgeText => ProjectName;
    public bool ShowProjectBadge => ListSpansProjects && HasProject && !IsNested;
    public string? TagName => Tag?.Name;
    public string? TagColor => Tag?.Color;
    public bool HasTag => Tag is not null;
    public string? SidebarDetails => !HasProject ? TagName : HasTag ? $"{ProjectName} · {TagName}" : ProjectName;

    public bool HasBackgroundActivity => IsSessionActive && !IsRunning && !IsPaused;

    public StrataAvatarPresence CompanionPresence =>
        IsRunning || IsSessionActive ? StrataAvatarPresence.Busy : StrataAvatarPresence.Online;

    /// <summary>Its last words, or before it has said any, that it is typing them, or an invitation to say hi.</summary>
    public string CompanionPreview => !string.IsNullOrWhiteSpace(Preview) ? Preview
        : Strings.Get(IsRunning ? "CompanionTyping" : "MyLumi_RowEmpty");

    public string? CompanionTime
    {
        get
        {
            if (MessageCount == 0)
                return null;

            var local = UpdatedAt.ToLocalTime();
            var today = DateTime.Today;
            return local.Date == today ? local.ToString("HH:mm", CultureInfo.CurrentCulture)
                : local.Date == today.AddDays(-1) ? Strings.Get("CompanionYesterday")
                : local.ToString("MMM d", CultureInfo.CurrentCulture);
        }
    }

    public bool IsSubChat => ParentChatId is not null;

    public bool HasSubChats => NestedSubChatCount > 0;
    public bool IsSubChatsExpanded => !AreSubChatsFolded;

    // In the list, a row is a sub-chat where it is nested, and has the sub-chats nested under it.
    bool IChatRow.IsSubChat => IsNested;
    int IChatRow.SubChatCount => NestedSubChatCount;

    /// <summary>The one state the row shows, as the PC's own list shows it.</summary>
    public ChatListState ListState { get; private set; }

    internal static ChatListState StateOf(RemoteChat chat) => ChatStates.Of(
        chat.IsAwaitingInput, chat.IsPaused, chat.IsRunning, chat.HasUnreadMessages, chat.ReplyAwaitsInput, chat.IsSessionActive);

    partial void OnIsAwaitingInputChanged(bool value) => RefreshListState();
    partial void OnIsPausedChanged(bool value) => RefreshListState();
    partial void OnIsRunningChanged(bool value) => RefreshListState();
    partial void OnHasUnreadMessagesChanged(bool value) => RefreshListState();
    partial void OnReplyAwaitsInputChanged(bool value) => RefreshListState();
    partial void OnIsSessionActiveChanged(bool value) => RefreshListState();

    private void RefreshListState()
    {
        var state = ChatStates.Of(IsAwaitingInput, IsPaused, IsRunning, HasUnreadMessages, ReplyAwaitsInput, IsSessionActive);
        if (state == ListState)
            return;

        ListState = state;
        OnPropertyChanged(nameof(ListState));
    }

    public string ReadStateActionLabel => Strings.Get(HasUnreadMessages ? "MarkAsRead" : "MarkAsUnread");

    public string AccessibilityName => Title
        + (HasProject ? $", {ProjectName}" : "")
        + (Tag is not null ? $", {Tag.Name}" : "")
        + (ListState.WaitsOnUser() ? Strings.Get("WaitingForYouSuffix") : "")
        + (ListState == ChatListState.Paused ? $", {Strings.Get("Paused")}" : IsRunning && !IsAwaitingInput ? Strings.Get("RunningSuffix") : "")
        + (HasBackgroundActivity ? $", {ChatSessionStrings.ReadyWithBackgroundActivity}" : "")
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
        Tag = chat.Tag;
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

public sealed partial class ChatGroupViewModel : ObservableObject, IChatGroup
{
    [ObservableProperty] private string _label = "";

    public bool IsPinnedGroup { get; init; }
    public bool HasHeading => !IsPinnedGroup;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(State))]
    private ChatFilterStatus? _status;

    public ChatListState? State => ChatStates.OfGroup((ChatFilterKind?)Status);

    public ObservableCollection<ChatListItemViewModel> Chats { get; } = [];
    IEnumerable IChatGroup.Chats => Chats;

    public ChatGroupViewModel(string label, ChatFilterStatus? status = null)
    {
        Label = label;
        Status = status;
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
    private readonly List<(long Sequence, RemoteChatPage Page, bool Replace)> _livePagesDuringReads = [];
    private const int MaxLivePagesDuringReads = 64;
    private long _liveSequence;
    private int _firstPageReads;
    private List<RemoteChatGroup> _source = [];
    private CancellationTokenSource? _reloadCts = new();
    private long _reloadGeneration;
    private bool _serverPaged;
    private bool _hasFirstPage;
    private bool _serverHasMore;
    private string? _filterVersion;
    private Guid? _retainedChatId;
    private bool _pendingFilterRefresh;
    private int _loadedChatCount;
    private int _visibleLimit = InitialVisibleChatLimit;
    private int _totalChatCount;
    private int _matchingChatCount;
    private int _visibleChatCount;
    private string _pinnedGroupLabel = Strings.Get("Pinned");
    private string _todayGroupLabel = Strings.Get("Today");
    // Parents whose sub-chats the user folded away on this phone, as each of the PC's windows folds its own.
    private readonly HashSet<Guid> _foldedParents = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchQuery))]
    [NotifyPropertyChangedFor(nameof(EmptyTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyDescription))]
    [NotifyPropertyChangedFor(nameof(ResultsLabel))]
    private string _searchText = "";
    [ObservableProperty] private Guid _selectedChatId;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowRefreshingBar))]
    [NotifyPropertyChangedFor(nameof(ResultsLabel))]
    private bool _isRefreshing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    private string? _loadErrorText;

    /// <summary>
    /// When set, the list shows only that project's chats. This is what "selecting a project" means
    /// on Lumi desktop and in ChatGPT: the project becomes the lens you are working through, not just
    /// a label attached to the next message.
    /// </summary>
    public Guid? ProjectFilterId
    {
        get => _projectFilterId;
        set => SetScope(value, Filter);
    }
    private Guid? _projectFilterId;

    internal RemoteChatFilter Filter { get; private set; }
    private bool TracksFilterChanges => Filter.IsActive || HasSearchQuery;
    internal bool UsesUnfilteredPage => ProjectFilterId is null && !TracksFilterChanges;
    /// <summary>
    /// The PC's whole list, as far as it is loaded. After a filter or search is cleared, the rows are only those that
    /// moved since, until its first page arrives.
    /// </summary>
    internal bool IsWholeList => UsesUnfilteredPage && _hasFirstPage;
    /// <summary>What the list shows has come from the PC, or from the phone's own copy of it.</summary>
    internal bool HasFirstPage => _hasFirstPage;
    /// <summary>No project, filter or search narrows the list down, however its rows are grouped.</summary>
    internal bool ShowsAllChats => ProjectFilterId is null && !HasChatFilters && !HasSearchQuery;
    public bool HasChatFilters => Filter.HasFilters;
    internal event Action? ScopeChanged;

    internal void SetScope(Guid? projectId, RemoteChatFilter filter, bool reload = true)
    {
        var filterChanged = Filter != filter;
        Filter = filter;
        if (!SetProperty(ref _projectFilterId, projectId, nameof(ProjectFilterId)) && !filterChanged)
            return;

        _retainedChatId = null;
        _filterVersion = null;
        _pendingFilterRefresh = false;
        InvalidateServerPage();
        if (filterChanged)
        {
            OnPropertyChanged(nameof(HasChatFilters));
            OnPropertyChanged(nameof(EmptyTitle));
        }
        OnPropertyChanged(nameof(EmptyDescription));
        if (reload)
        {
            ScopeChanged?.Invoke();
            QueueServerReload(debounce: false);
        }
    }

    public ChatListViewModel(IRemoteCommandSink sink, bool showCompanionShortcut = false)
    {
        _pageSink = sink as IRemoteChatPageSink;
        _showCompanionShortcut = showCompanionShortcut;
        Rows = new ChatListRows(Groups);
    }

    [ObservableProperty]
    private ChatListItemViewModel? _companionChat;

    public ObservableCollection<ChatGroupViewModel> Groups { get; } = [];

    /// <summary><see cref="Groups"/> as one sequence of headers and rows, for a single virtualizing list.</summary>
    public ChatListRows Rows { get; }

    public int TotalChats => _totalChatCount;

    public int MatchingChatCount => _matchingChatCount;

    public int VisibleChatCount => _visibleChatCount;

    public bool HasMoreChats => _serverPaged ? _serverHasMore : VisibleChatCount < MatchingChatCount;

    public string VisibleChatCountLabel => Strings.Get("VisibleChatCount", VisibleChatCount, MatchingChatCount);

    public bool IsEmpty => MatchingChatCount == 0;

    public bool ShowRefreshingBar => IsRefreshing && IsEmpty;

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchText);

    /// <summary>There are no chats. Until the list has come in, nobody knows that yet.</summary>
    public bool ShowEmptyState => IsEmpty && _hasFirstPage && !IsRefreshing && string.IsNullOrEmpty(LoadErrorText);

    public string EmptyTitle => Strings.Get(HasSearchQuery || HasChatFilters ? "NoChatsFound" : "NextIdeaStartsHere");

    public string EmptyDescription => HasSearchQuery
        ? Strings.Get("TryDifferentSearch")
        : HasChatFilters ? Strings.Get("NoMatchingChatFilters")
        : ProjectFilterId.HasValue
            ? Strings.Get("ProjectEmptyChats")
            : Strings.Get("EmptyChatsDescription");

    public string ResultsLabel => IsRefreshing
        ? Strings.Get(HasSearchQuery ? "SearchingChats" : "UpdatingChats")
        : HasSearchQuery
            ? Strings.Get(MatchingChatCount == 1 ? "ResultCountOne" : "ResultCountMany", MatchingChatCount)
            : Strings.Get("RecentChats");

    [RelayCommand]
    private void ClearSearch() => SearchText = "";

    [RelayCommand]
    private Task RetryLoadAsync() => RefreshFromServerAsync();

    /// <summary>Raised when the user picks a chat, so the shell can navigate to the detail pane.</summary>
    public event Action<Guid, string, string?>? ChatActivated;

    public event Action<Guid>? ChatRemoved;
    internal event Action<RemoteChatInbox>? InboxReceived;

    internal IReadOnlyList<RemoteChatGroup> SnapshotLoadedGroups() =>
        _source.Select(group => new RemoteChatGroup
        {
            Label = group.Label,
            Status = group.Status,
            Chats = [.. group.Chats]
        }).ToList();

    /// <summary>Every loaded chat, My Lumi's too.</summary>
    internal IEnumerable<RemoteChat> LoadedChats =>
        _source.SelectMany(group => group.Chats)
            .Concat(_companionSummary is { } companion && !_source.Exists(group => group.Chats.Exists(chat => chat.Id == companion.Id))
                ? [companion] : []);

    /// <summary>The list as this phone shows it, live updates included, for its copy of the PC.</summary>
    internal RemoteChatPage CapturePage()
    {
        var groups = SnapshotLoadedGroups().ToList();
        // My Lumi's row can come from its settings alone; the list leads with it wherever it is listed.
        if (_companionSummary is { } companion && !groups.Exists(group => group.Chats.Exists(chat => chat.Id == companion.Id)))
        {
            if (groups.Find(group => group.Label == _pinnedGroupLabel) is { } pinned)
                pinned.Chats.Insert(0, companion);
            else
                groups.Insert(0, new RemoteChatGroup { Label = _pinnedGroupLabel, Chats = [companion] });
        }
        return new RemoteChatPage
        {
            Groups = groups,
            TotalCount = _totalChatCount,
            HasMore = _serverHasMore,
            FilterVersion = _filterVersion,
            PinnedGroupLabel = _pinnedGroupLabel,
            TodayGroupLabel = _todayGroupLabel
        };
    }

    public void Apply(IEnumerable<RemoteChatGroup> groups) => Apply(groups, isFirstPage: true);

    private void Apply(IEnumerable<RemoteChatGroup> groups, bool isFirstPage)
    {
        LoadErrorText = null;
        _serverPaged = false;
        _hasFirstPage = isFirstPage;
        _serverHasMore = false;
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
        }

        Rebuild();

        foreach (var removedId in previousIds.Where(id => !currentIds.Contains(id)))
            ChatRemoved?.Invoke(removedId);
    }

    /// <summary>Another PC: what it has isn't known until its first page.</summary>
    internal void Clear() => Apply([], isFirstPage: false);

    public void Apply(RemoteChatPage page, bool reset = true) => ApplyPage(page, reset, keepOrder: false);

    private void ApplyPage(RemoteChatPage page, bool reset, bool keepOrder)
    {
        if (!Filter.HasFilters)
            ApplyCompanionPage(page);
        LoadErrorText = null;
        _serverPaged = true;
        _pinnedGroupLabel = page.PinnedGroupLabel;
        _todayGroupLabel = page.TodayGroupLabel;
        var previous = _source;
        if (reset)
        {
            _source = [];
            _hasFirstPage = true;
            _filterVersion = page.FilterVersion;
        }

        MergePage(page);
        if (keepOrder)
        {
            // Leave new matches in their server slots, including older rows filling the tail.
            // Only the surviving rows keep their relative order, even across page boundaries.
            foreach (var group in _source)
            {
                if (previous.FirstOrDefault(old => old.Label == group.Label) is not { } before)
                    continue;
                var arrivals = group.Chats.ToDictionary(chat => chat.Id);
                var kept = new Queue<RemoteChat>();
                foreach (var old in before.Chats)
                    if (arrivals.Remove(old.Id, out var current))
                        kept.Enqueue(current);
                for (var i = 0; i < group.Chats.Count; i++)
                    if (!arrivals.ContainsKey(group.Chats[i].Id))
                        group.Chats[i] = kept.Dequeue();
            }
        }
        _loadedChatCount = _source.Sum(group => group.Chats.Count);
        _visibleLimit = _loadedChatCount;
        _serverHasMore = page.HasMore;
        if (_totalChatCount != page.TotalCount)
        {
            _totalChatCount = page.TotalCount;
            OnPropertyChanged(nameof(TotalChats));
        }
        Rebuild();
    }

    /// <summary>
    /// Applies a live push without reordering what the list shows, so rows never move under the
    /// user's finger. See <see cref="MergeLive"/>.
    /// </summary>
    public void ApplyLive(RemoteChatPage page, bool replace = false)
    {
        var changed = page.FilterVersion is not null && page.FilterVersion != _filterVersion;
        if (changed)
            _filterVersion = page.FilterVersion;
        lock (_livePagesDuringReads)
        {
            _liveSequence++;
            if (_firstPageReads > 0)
            {
                if (_livePagesDuringReads.Count >= MaxLivePagesDuringReads)
                    _livePagesDuringReads.RemoveAt(0);
                _livePagesDuringReads.Add((_liveSequence, page, replace));
            }
        }

        ApplyLivePage(page, replace);
        // A project's list learns that a chat was archived only by the whole first page the PC then sends.
        if (changed && (TracksFilterChanges || page.ReplaceFirstPage && !UsesUnfilteredPage))
            RefreshFilteredWindow();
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
        (long Sequence, RemoteChatPage Page, bool Replace)[] replay = [];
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

        foreach (var (_, page, replace) in replay)
            ApplyLivePage(page, replace);
    }

    private void ApplyLivePage(RemoteChatPage page, bool replace)
    {
        if (replace && UsesUnfilteredPage)
            Apply(page);
        else
        {
            ApplyCompanionPage(page);
            MergeLive(page);
        }
    }

    // The companion and bell follow the all-chats feed, not the project page or its paging cursor.
    internal void ApplyCompanionPage(RemoteChatPage page)
    {
        if (!_showCompanionShortcut || page.Offset != 0 || page.ProjectId is not null || page.Query is not null)
            return;

        if (page.Inbox is { } inbox)
            InboxReceived?.Invoke(inbox);
        var companion = page.Groups.SelectMany(group => group.Chats).FirstOrDefault(chat => chat.IsCompanion);
        if (companion is not null || !page.IsPatch ||
            _companionSummary is { } previous && page.RemovedChatIds.Contains(previous.Id))
        {
            SetCompanion(companion);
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
    /// (opening it, filtering, reconnecting). A filtered list or search result only updates the rows
    /// it already shows, since the push is the unfiltered first page; when one of its chats leaves
    /// it, the list is loaded again so its counts stay right.
    /// </summary>
    private void MergeLive(RemoteChatPage page)
    {
        _pinnedGroupLabel = page.PinnedGroupLabel;
        _todayGroupLabel = page.TodayGroupLabel;
        var query = SearchText.Trim();
        var filtered = !UsesUnfilteredPage;
        var rowLeft = false;

        if (_showCompanionShortcut && !page.IsPatch && CompanionChat is null &&
            _source.SelectMany(group => group.Chats).FirstOrDefault(chat => chat.IsCompanion) is { } hidden)
            TakeLoadedChat(hidden.Id);

        if (page.RemovedChatIds.Count > 0)
        {
            var removedIds = page.RemovedChatIds.ToHashSet();
            foreach (var group in _source)
            {
                if (group.Chats.RemoveAll(chat => removedIds.Contains(chat.Id)) > 0)
                    rowLeft = true;
            }
        }

        var groupOf = new Dictionary<Guid, RemoteChatGroup>();
        foreach (var group in _source)
        {
            foreach (var chat in group.Chats)
                groupOf[chat.Id] = group;
        }

        var arriving = new List<(string Label, ChatFilterStatus? Status, RemoteChat Chat)>();
        foreach (var incomingGroup in page.Groups)
        {
            var label = incomingGroup.Status is { } status ? Strings.FilterStatus(status) : incomingGroup.Label;
            foreach (var incoming in incomingGroup.Chats)
            {
                if (incoming.IsCompanion && ProjectFilterId is not null)
                    continue;

                var current = groupOf.GetValueOrDefault(incoming.Id);
                var index = current?.Chats.FindIndex(chat => chat.Id == incoming.Id) ?? -1;
                if (current is null || index < 0)
                {
                    if (!filtered)
                        arriving.Add((label, incomingGroup.Status, incoming));
                }
                else if (!filtered && !string.Equals(current.Label, label, StringComparison.Ordinal))
                {
                    current.Chats.RemoveAt(index);
                    groupOf.Remove(incoming.Id);
                    arriving.Add((label, incomingGroup.Status, incoming));
                }
                else
                {
                    current.Chats[index] = incoming;
                    if (filtered && !MatchesFilter(incoming, query))
                        rowLeft = true;
                }
            }
        }

        // Inserted at the top in reverse, so they keep the desktop's newest-first order.
        for (var i = arriving.Count - 1; i >= 0; i--)
        {
            var (label, status, chat) = arriving[i];
            GetOrAddGroup(label, status, chat).Chats.Insert(0, chat);
        }

        _source.RemoveAll(group => group.Chats.Count == 0);
        if (!filtered)
        {
            _serverPaged = true;
            _loadedChatCount = _source.Sum(group => group.Chats.Count);
            _serverHasMore = page.HasMore && _loadedChatCount < page.TotalCount;
            _visibleLimit = Math.Max(_visibleLimit, _loadedChatCount);
            if (_totalChatCount != page.TotalCount)
            {
                _totalChatCount = page.TotalCount;
                OnPropertyChanged(nameof(TotalChats));
            }
        }

        Rebuild();
        if (filtered && rowLeft)
        {
            if (TracksFilterChanges)
                RefreshFilteredWindow();
            else
                QueueServerReload(debounce: false);
        }
    }

    /// <summary>A group for an arriving row: Pinned leads, then status order or newest-first date groups.</summary>
    private RemoteChatGroup GetOrAddGroup(string label, ChatFilterStatus? status, RemoteChat chat)
    {
        if (_source.FirstOrDefault(group => string.Equals(group.Label, label, StringComparison.Ordinal))
            is { } existing)
        {
            existing.Status ??= status;
            return existing;
        }

        var added = new RemoteChatGroup { Label = label, Status = status };
        var index = string.Equals(label, _pinnedGroupLabel, StringComparison.Ordinal)
            ? 0
            : status is { } groupStatus
                ? _source.FindIndex(group =>
                    !string.Equals(group.Label, _pinnedGroupLabel, StringComparison.Ordinal)
                    && (group.Status is null || group.Status > groupStatus))
                : _source.FindIndex(group =>
                    !string.Equals(group.Label, _pinnedGroupLabel, StringComparison.Ordinal)
                    && group.Chats.Count > 0
                    && group.Chats.Max(row => row.UpdatedAt) < chat.UpdatedAt);
        _source.Insert(index < 0 ? _source.Count : index, added);
        return added;
    }

    public void SetUnread(Guid chatId, bool hasUnreadMessages)
    {
        if (FindLoadedChat(chatId) is { } chat)
            chat.HasUnreadMessages = hasUnreadMessages;
        if (FindChat(chatId) is { } realized)
            realized.HasUnreadMessages = hasUnreadMessages;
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
        if (FindLoadedChat(chatId) is { } chat)
            chat.IsRunning = isRunning;
        if (FindChat(chatId) is { } realized)
            realized.IsRunning = isRunning;
        RefreshFoldedParentOf(chatId);
    }

    internal void SetPaused(Guid chatId, bool isPaused)
    {
        if (FindLoadedChat(chatId) is { } chat)
            chat.IsPaused = isPaused;
        if (FindChat(chatId) is { } row)
            row.IsPaused = isPaused;
        RefreshFoldedParentOf(chatId);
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
        if (FindLoadedChat(chatId) is { } chat)
            chat.IsSessionActive = isSessionActive;
        if (FindChat(chatId) is { } realized)
            realized.IsSessionActive = isSessionActive;
    }

    /// <summary>What the chat waits on the user for, as the PC's list and status say.</summary>
    public void SetAwaitingUser(Guid chatId, bool isAwaitingInput, bool replyAwaitsInput)
    {
        if (FindLoadedChat(chatId) is { } chat)
        {
            chat.IsAwaitingInput = isAwaitingInput;
            chat.ReplyAwaitsInput = replyAwaitsInput;
        }
        if (FindChat(chatId) is { } realized)
        {
            realized.IsAwaitingInput = isAwaitingInput;
            realized.ReplyAwaitsInput = replyAwaitsInput;
        }
        RefreshFoldedParentOf(chatId);
    }

    public void PromoteChat(RemoteChat incoming, bool isNewChat = false)
    {
        // Only the PC can place a family in a filtered or status-grouped window. Never manufacture
        // a Today group or insert an untagged draft while waiting for the live update.
        if (Filter.IsActive && !incoming.IsCompanion)
        {
            SetRunning(incoming.Id, incoming.IsRunning);
            return;
        }
        var existing = TakeLoadedChat(incoming.Id) ??
            (_companionSummary?.Id == incoming.Id ? _companionSummary : null);
        var promoted = new RemoteChat
        {
            Id = incoming.Id,
            Title = string.IsNullOrWhiteSpace(incoming.Title)
                ? existing?.Title ?? Strings.Get("NewChat")
                : incoming.Title,
            Preview = incoming.Preview ?? existing?.Preview,
            ProjectId = incoming.ProjectId ?? existing?.ProjectId,
            ProjectName = incoming.ProjectName ?? existing?.ProjectName,
            Tag = incoming.Tag ?? existing?.Tag,
            AgentId = incoming.AgentId ?? existing?.AgentId,
            AgentName = incoming.AgentName ?? existing?.AgentName,
            AgentGlyph = incoming.AgentGlyph ?? existing?.AgentGlyph,
            MessageCount = existing is null
                ? Math.Max(1, incoming.MessageCount)
                : Math.Max(incoming.MessageCount, existing.MessageCount),
            UpdatedAt = incoming.UpdatedAt == default ? DateTimeOffset.Now : incoming.UpdatedAt,
            IsPinned = existing?.IsPinned ?? incoming.IsPinned,
            IsRunning = incoming.IsRunning,
            IsSessionActive = incoming.IsSessionActive || incoming.IsRunning,
            HasUnreadMessages = existing?.HasUnreadMessages ?? incoming.HasUnreadMessages,
            LastModelUsed = incoming.LastModelUsed ?? existing?.LastModelUsed,
            IsCompanion = incoming.IsCompanion || existing?.IsCompanion == true,
            Companion = incoming.Companion ?? existing?.Companion,
            ParentChatId = incoming.ParentChatId ?? existing?.ParentChatId,
            ParentChatTitle = incoming.ParentChatTitle ?? existing?.ParentChatTitle,
            SubChatCount = existing?.SubChatCount ?? incoming.SubChatCount
        };
        if (_showCompanionShortcut && promoted.IsCompanion)
        {
            SetCompanion(promoted);
            if (ProjectFilterId is not null || Filter.HasFilters)
                return;
        }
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
            _totalChatCount++;
            _loadedChatCount++;
        }
        _visibleLimit = Math.Max(
            _visibleLimit,
            _source.Sum(group => group.Chats.Count));
        Rebuild();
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
        InvalidateServerPage();
        QueueServerReload(debounce: true);
    }

    // A refresh of the same list can keep its rows on failure. A different scope cannot
    // reuse either those rows or their paging cursor, even if the first request fails.
    private void InvalidateServerPage()
    {
        if (!_serverPaged || _pageSink is null)
            return;
        _source.Clear();
        _hasFirstPage = false;
        _serverHasMore = false;
        _loadedChatCount = 0;
        _totalChatCount = 0;
        OnPropertyChanged(nameof(TotalChats));
        Rebuild();
    }

    partial void OnSelectedChatIdChanged(Guid oldValue, Guid newValue)
    {
        var previous = _retainedChatId;
        _retainedChatId = !HasSearchQuery && Filter.Status is ChatFilterStatus.Unread or ChatFilterStatus.NeedsYou
            && FindLoadedChat(newValue) is { HasUnreadMessages: true } opening
            && (Filter.TagIds is not { Count: > 0 } ids || opening.Tag is { } tag && ids.Contains(tag.Id))
            && ChatListItemViewModel.StateOf(opening) == (Filter.Status == ChatFilterStatus.Unread
                ? ChatListState.Unread : ChatListState.ReplyNeedsInput) ? newValue : null;
        if (previous.HasValue)
            RefreshFilteredWindow();
        if (FindChat(oldValue) is { } oldChat)
            oldChat.IsSelected = false;

        if (FindChat(newValue) is { } newChat)
            newChat.IsSelected = true;

        // An opened sub-chat shows under its parent, as on the PC, so a folded family unfolds.
        if (FindLoadedChat(newValue)?.ParentChatId is { } parentId && _foldedParents.Remove(parentId))
        {
            Rebuild();
            return;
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
        var projected = new List<(string Label, ChatFilterStatus? Status, List<RemoteChat> Chats)>();
        var remainingVisibleSlots = _visibleLimit;
        var matchingChatCount = _serverPaged ? _totalChatCount : 0;
        var visibleChatCount = 0;
        var subChats = GatherSubChats(query);

        // The production source is already a server-filtered page. Tests and offline fixtures can
        // still provide a complete local source, so applying the same predicate here also gives
        // immediate visual feedback while a new server query is in flight.
        foreach (var group in _source)
        {
            List<RemoteChat>? visibleChats = null;

            foreach (var chat in group.Chats)
            {
                if (_showCompanionShortcut && chat.IsCompanion)
                {
                    if (_serverPaged)
                        matchingChatCount--;
                    continue;
                }

                if (!MatchesFilter(chat, query))
                    continue;

                if (!_serverPaged)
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
                projected.Add((group.Label, group.Status, visibleChats));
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
            var (label, status, chats) = projected[i];

            var existingGroup = Groups.FirstOrDefault(group => group.Label == label);
            if (existingGroup is null)
                Groups.Insert(i, new ChatGroupViewModel(label, status) { IsPinnedGroup = label == _pinnedGroupLabel });
            else
            {
                existingGroup.Status = status;
                if (!ReferenceEquals(Groups[i], existingGroup))
                    Groups.Move(Groups.IndexOf(existingGroup), i);
            }

            var target = Groups[i].Chats;
            for (var j = 0; j < chats.Count; j++)
            {
                var sourceChat = chats[j];
                if (_realizedChats.TryGetValue(sourceChat.Id, out var chat))
                {
                    var isRenamed = chat.Title != sourceChat.Title;
                    chat.Update(sourceChat);
                    if (isRenamed)
                        TitleChanged?.Invoke(chat.Id, chat.Title);
                }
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

        _matchingChatCount = Math.Max(0, matchingChatCount);
        _visibleChatCount = visibleChatCount;
        OnPropertyChanged(nameof(MatchingChatCount));
        OnPropertyChanged(nameof(VisibleChatCount));
        OnPropertyChanged(nameof(HasMoreChats));
        OnPropertyChanged(nameof(VisibleChatCountLabel));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowRefreshingBar));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ResultsLabel));
        Rebuilt?.Invoke();
    }

    /// <summary>Raised whenever the loaded rows were laid out again, so what the shell shows of them can follow.</summary>
    public event Action? Rebuilt;

    /// <summary>A chat the list shows got another title.</summary>
    public event Action<Guid, string>? TitleChanged;

    /// <summary>The user unfolded a parent, and the list shows its sub-chats.</summary>
    public event Action<Guid>? SubChatsExpanded;

    private bool MatchesFilter(RemoteChat chat, string query)
    {
        // The project filter is a hard gate: a chat outside the active project is not in the
        // list at all, however well it matches the search text.
        if (ProjectFilterId is { } projectId && chat.ProjectId != projectId)
        {
            return false;
        }

        return MatchesQuery(chat, query);
    }

    internal static bool MatchesQuery(RemoteChat chat, string query) =>
        query.Length == 0 ||
        chat.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        (chat.Preview?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (chat.ProjectName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (chat.Tag?.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>Folds a parent's sub-chats away, or brings them back, as its pill does on the PC.</summary>
    [RelayCommand]
    private void ToggleSubChats(ChatListItemViewModel? parent)
    {
        if (parent is null)
            return;

        var isUnfolding = _foldedParents.Remove(parent.Id);
        if (!isUnfolding)
            _foldedParents.Add(parent.Id);
        Rebuild();
        if (isUnfolding)
            SubChatsExpanded?.Invoke(parent.Id);
    }

    /// <summary>
    /// The sub-chats this list nests, by parent: those whose parent it shows too. The PC sends each family together,
    /// newest first, but a push puts a new chat at the top of its group, so they are gathered wherever they arrived,
    /// in the order the list holds them: a live update changes a row where it is, never the order under the user's
    /// finger. Search results stand alone, as the PC's search lists them.
    /// </summary>
    private Dictionary<Guid, List<RemoteChat>> GatherSubChats(string query)
    {
        var subChats = new Dictionary<Guid, List<RemoteChat>>();
        if (query.Length > 0)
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
        row.ListSpansProjects = ProjectFilterId is null;
        ShowFoldedState(row, children);
    }

    /// <summary>A folded parent's pill shows what its hidden sub-chats would: their most urgent dot, and the open chat.</summary>
    private void ShowFoldedState(ChatListItemViewModel parent, IReadOnlyList<RemoteChat>? children)
    {
        IReadOnlyList<RemoteChat> hidden = parent.AreSubChatsFolded && children is not null ? children : [];
        parent.CollapsedSubChatState = ChatStates.OfFolded(hidden.Select(ChatListItemViewModel.StateOf));
        parent.HoldsActiveSubChat = hidden.Any(child => child.Id == SelectedChatId);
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
        if (IsRefreshing || !HasMoreChats)
            return;

        if (_serverPaged && _pageSink is not null)
        {
            var generation = Volatile.Read(ref _reloadGeneration);
            var offset = _loadedChatCount;
            var query = SearchText.Trim();
            var projectId = ProjectFilterId;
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
                    Filter with { Retain = _retainedChatId },
                    cancellationToken);
                if (page is not null
                    && generation == Volatile.Read(ref _reloadGeneration)
                    && offset == _loadedChatCount
                    && string.Equals(query, SearchText.Trim(), StringComparison.Ordinal)
                    && projectId == ProjectFilterId
                    && page.Offset == offset
                    && string.Equals(page.Query ?? "", query, StringComparison.Ordinal)
                    && page.ProjectId == projectId)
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
                    FinishRefresh();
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

    private void RefreshFilteredWindow()
    {
        if (_pageSink is null)
            return;
        if (IsRefreshing)
            _pendingFilterRefresh = true;
        else
            _ = ReloadServerAsync(debounce: true, preserveWindow: true);
    }

    private void FinishRefresh()
    {
        IsRefreshing = false;
        if (_pendingFilterRefresh && TracksFilterChanges)
        {
            _pendingFilterRefresh = false;
            RefreshFilteredWindow();
        }
    }

    private async Task ReloadServerAsync(bool debounce, bool preserveWindow = false)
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

            // This request includes any changes that arrived during the debounce.
            _pendingFilterRefresh = false;
            var requested = preserveWindow ? Math.Max(InitialVisibleChatLimit, _loadedChatCount) : InitialVisibleChatLimit;
            var filter = Filter with { Retain = _retainedChatId };
            RemoteChatPage? window = null;
            var offset = 0;
            do
            {
                var page = await _pageSink!.GetChatPageAsync(offset, Math.Min(requested - offset, RemoteProtocol.MaxChatPageSize),
                    SearchText, ProjectFilterId, filter, cancellationToken);
                if (generation != Volatile.Read(ref _reloadGeneration) || cancellationToken.IsCancellationRequested)
                    return;
                if (page is null || page.Offset != offset || page.ProjectId != ProjectFilterId
                    || !string.Equals(page.Query ?? "", SearchText.Trim(), StringComparison.Ordinal))
                {
                    LoadErrorText = Strings.Get("UpdateChatsFailed");
                    return;
                }
                if (window is null)
                    window = page;
                else
                {
                    window.Groups.AddRange(page.Groups);
                    window.HasMore = page.HasMore;
                    window.TotalCount = page.TotalCount;
                }
                var received = page.Groups.Sum(group => group.Chats.Count);
                if (!page.HasMore || received == 0)
                    break;
                offset += received;
            }
            while (offset < requested);
            ApplyPage(window, reset: true, keepOrder: preserveWindow);
            applied = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            EndFirstPageRead(readStartedAt, applied);
            if (generation == Volatile.Read(ref _reloadGeneration))
                FinishRefresh();
        }
    }

    private void MergePage(RemoteChatPage page)
    {
        var incomingIds = page.Groups.SelectMany(group => group.Chats).Select(chat => chat.Id).ToHashSet();
        foreach (var group in _source)
            group.Chats.RemoveAll(chat => incomingIds.Contains(chat.Id));
        _source.RemoveAll(group => group.Chats.Count == 0);
        foreach (var incomingGroup in page.Groups)
        {
            var label = incomingGroup.Status is { } status ? Strings.FilterStatus(status) : incomingGroup.Label;
            var target = _source.FirstOrDefault(group =>
                string.Equals(group.Label, label, StringComparison.Ordinal));
            if (target is null)
            {
                target = new RemoteChatGroup { Label = label, Status = incomingGroup.Status };
                _source.Add(target);
            }
            else if (incomingGroup.Status is not null)
            {
                target.Status = incomingGroup.Status;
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
    Task<RemoteChatPage?> GetChatPageAsync(
        int offset,
        int limit,
        string? query,
        Guid? projectId,
        CancellationToken cancellationToken);

    Task<RemoteChatPage?> GetChatPageAsync(
        int offset, int limit, string? query, Guid? projectId, RemoteChatFilter filter, CancellationToken cancellationToken) =>
        filter.IsActive ? throw new NotSupportedException("This chat page source does not support filters.")
            : GetChatPageAsync(offset, limit, query, projectId, cancellationToken);

    /// <summary>The latest chats already known, newest first. Empty when only the PC can say.</summary>
    IReadOnlyList<ChatListItemViewModel> KnownRecentChats => [];
}
