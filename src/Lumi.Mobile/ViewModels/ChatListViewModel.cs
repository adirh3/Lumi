using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Localization;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class ChatListItemViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    private string _title = "";
    [ObservableProperty] private string? _preview;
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
    private bool _isRunning;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundActivity))]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    [NotifyPropertyChangedFor(nameof(ShowsBackgroundActivity))]
    private bool _isSessionActive;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    [NotifyPropertyChangedFor(nameof(ReadStateActionLabel))]
    [NotifyPropertyChangedFor(nameof(ShowsStateDot))]
    [NotifyPropertyChangedFor(nameof(StateDotNeedsYou))]
    [NotifyPropertyChangedFor(nameof(ShowsBackgroundActivity))]
    private bool _hasUnreadMessages;
    /// <summary>The PC's session is blocked on the user: a question, form or approval.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    [NotifyPropertyChangedFor(nameof(ShowsStateDot))]
    [NotifyPropertyChangedFor(nameof(StateDotNeedsYou))]
    [NotifyPropertyChangedFor(nameof(StateDotPulses))]
    [NotifyPropertyChangedFor(nameof(ShowsBackgroundActivity))]
    private bool _isAwaitingInput;
    /// <summary>The latest reply ends with a form or a pick the user hasn't answered.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    [NotifyPropertyChangedFor(nameof(StateDotNeedsYou))]
    private bool _replyAwaitsInput;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private int _messageCount;
    [ObservableProperty] private DateTimeOffset _updatedAt;
    [ObservableProperty] private string? _lastModelUsed;
    /// <summary>The row is My Lumi: its face leads it, and it stays first.</summary>
    [ObservableProperty] private bool _isCompanion;
    [ObservableProperty] private CompanionFace? _companionFace;

    public Guid Id { get; private set; }

    public bool HasProject => !string.IsNullOrWhiteSpace(ProjectName);

    public bool HasAgent => !string.IsNullOrWhiteSpace(AgentName);

    public bool HasBackgroundActivity => IsSessionActive && !IsRunning;

    // The row's one dot, in the desktop's order (Chat.ListState): waiting on the user now (orange,
    // pulsing), working (blue, pulsing), a reply that asks for input (orange), unread (blue).
    public bool ShowsStateDot => IsAwaitingInput || IsRunning || HasUnreadMessages;
    public bool StateDotNeedsYou => IsAwaitingInput || !IsRunning && HasUnreadMessages && ReplyAwaitsInput;
    public bool StateDotPulses => IsAwaitingInput || IsRunning;

    /// <summary>The background ring shows only once nothing louder is.</summary>
    public bool ShowsBackgroundActivity => HasBackgroundActivity && !HasUnreadMessages && !IsAwaitingInput;

    public string ReadStateActionLabel => Strings.Get(HasUnreadMessages ? "MarkAsRead" : "MarkAsUnread");

    public string AccessibilityName => Title
        + (IsAwaitingInput || StateDotNeedsYou ? Strings.Get("WaitingForYouSuffix") : "")
        + (IsRunning && !IsAwaitingInput ? Strings.Get("RunningSuffix") : "")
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
        AgentId = chat.AgentId;
        AgentName = chat.AgentName;
        AgentGlyph = chat.AgentGlyph ?? "";
        IsPinned = chat.IsPinned;
        IsRunning = chat.IsRunning;
        IsSessionActive = chat.IsSessionActive || chat.IsRunning;
        HasUnreadMessages = chat.HasUnreadMessages;
        IsAwaitingInput = chat.IsAwaitingInput;
        ReplyAwaitsInput = chat.ReplyAwaitsInput;
        MessageCount = chat.MessageCount;
        UpdatedAt = chat.UpdatedAt;
        LastModelUsed = chat.LastModelUsed;
        IsCompanion = chat.IsCompanion;
        CompanionFace = chat.IsCompanion ? CompanionFace.From(chat.Companion) : null;
        if (hadProject != HasProject)
            OnPropertyChanged(nameof(HasProject));
        if (hadAgent != HasAgent)
            OnPropertyChanged(nameof(HasAgent));
    }
}

public sealed partial class ChatGroupViewModel : ObservableObject
{
    [ObservableProperty] private string _label = "";

    public ObservableCollection<ChatListItemViewModel> Chats { get; } = [];

    public ChatGroupViewModel(string label) => Label = label;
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
    private bool _serverHasMore;
    private int _loadedChatCount;
    private int _visibleLimit = InitialVisibleChatLimit;
    private int _totalChatCount;
    private int _matchingChatCount;
    private int _visibleChatCount;
    private string _pinnedGroupLabel = Strings.Get("Pinned");
    private string _todayGroupLabel = Strings.Get("Today");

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
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyDescription))]
    private Guid? _projectFilterId;

    partial void OnProjectFilterIdChanged(Guid? value) => QueueServerReload(debounce: false);

    public ChatListViewModel(IRemoteCommandSink sink)
    {
        _pageSink = sink as IRemoteChatPageSink;
        Rows = new ChatListRows(Groups);
    }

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

    public bool ShowEmptyState => IsEmpty && !IsRefreshing && string.IsNullOrEmpty(LoadErrorText);

    public string EmptyTitle => Strings.Get(HasSearchQuery ? "NoChatsFound" : "NextIdeaStartsHere");

    public string EmptyDescription => HasSearchQuery
        ? Strings.Get("TryDifferentSearch")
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

    /// <summary>Raised once the rows were rebuilt from the loaded chats.</summary>
    internal event Action? RowsChanged;

    internal IReadOnlyList<RemoteChatGroup> SnapshotLoadedGroups() =>
        _source.Select(group => new RemoteChatGroup
        {
            Label = group.Label,
            Chats = [.. group.Chats]
        }).ToList();

    public void Apply(IEnumerable<RemoteChatGroup> groups)
    {
        LoadErrorText = null;
        _serverPaged = false;
        _serverHasMore = false;
        var hadChats = TotalChats > 0;
        var previousIds = _source.SelectMany(group => group.Chats).Select(chat => chat.Id).ToHashSet();
        _source = groups.ToList();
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

    public void Apply(RemoteChatPage page, bool reset = true)
    {
        LoadErrorText = null;
        _serverPaged = true;
        _pinnedGroupLabel = page.PinnedGroupLabel;
        _todayGroupLabel = page.TodayGroupLabel;
        if (reset)
            _source = [];

        MergePage(page);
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
        if (replace && ProjectFilterId is null && string.IsNullOrWhiteSpace(SearchText))
            Apply(page);
        else
            MergeLive(page);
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
        var filtered = query.Length > 0 || ProjectFilterId is not null;
        var rowLeft = false;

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

        var arriving = new List<(string Label, RemoteChat Chat)>();
        foreach (var incomingGroup in page.Groups)
        {
            foreach (var incoming in incomingGroup.Chats)
            {
                var current = groupOf.GetValueOrDefault(incoming.Id);
                var index = current?.Chats.FindIndex(chat => chat.Id == incoming.Id) ?? -1;
                if (current is null || index < 0)
                {
                    if (!filtered)
                        arriving.Add((incomingGroup.Label, incoming));
                }
                else if (!filtered && !string.Equals(current.Label, incomingGroup.Label, StringComparison.Ordinal))
                {
                    current.Chats.RemoveAt(index);
                    groupOf.Remove(incoming.Id);
                    arriving.Add((incomingGroup.Label, incoming));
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
            var (label, chat) = arriving[i];
            GetOrAddGroup(label, chat).Chats.Insert(0, chat);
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
            QueueServerReload(debounce: false);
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
        foreach (var chat in _source.SelectMany(group => group.Chats).Where(chat => chat.Id == chatId))
            chat.HasUnreadMessages = hasUnreadMessages;
        if (_realizedChats.TryGetValue(chatId, out var realized))
            realized.HasUnreadMessages = hasUnreadMessages;
    }

    /// <summary>The visible row for a chat, if this list currently shows it.</summary>
    public ChatListItemViewModel? FindChat(Guid chatId) =>
        _realizedChats.TryGetValue(chatId, out var realized) ? realized : null;

    /// <summary>The loaded summary for a chat, whether or not its row is realized.</summary>
    public RemoteChat? FindLoadedChat(Guid chatId) =>
        _source.SelectMany(group => group.Chats).FirstOrDefault(chat => chat.Id == chatId);

    public void SetRunning(Guid chatId, bool isRunning)
    {
        foreach (var chat in _source.SelectMany(group => group.Chats).Where(chat => chat.Id == chatId))
            chat.IsRunning = isRunning;
        if (_realizedChats.TryGetValue(chatId, out var realized))
            realized.IsRunning = isRunning;
    }

    /// <summary>A pin made from the open chat, held until the PC's list arrives with it.</summary>
    public void SetPinned(Guid chatId, bool isPinned)
    {
        foreach (var chat in _source.SelectMany(group => group.Chats).Where(chat => chat.Id == chatId))
            chat.IsPinned = isPinned;
        if (_realizedChats.TryGetValue(chatId, out var realized))
            realized.IsPinned = isPinned;
    }

    public void SetSessionActive(Guid chatId, bool isSessionActive)
    {
        foreach (var chat in _source.SelectMany(group => group.Chats).Where(chat => chat.Id == chatId))
            chat.IsSessionActive = isSessionActive;
        if (_realizedChats.TryGetValue(chatId, out var realized))
            realized.IsSessionActive = isSessionActive;
    }

    /// <summary>What the chat waits on the user for, as the PC's list and status say.</summary>
    public void SetAwaitingUser(Guid chatId, bool isAwaitingInput, bool replyAwaitsInput)
    {
        foreach (var chat in _source.SelectMany(group => group.Chats).Where(chat => chat.Id == chatId))
        {
            chat.IsAwaitingInput = isAwaitingInput;
            chat.ReplyAwaitsInput = replyAwaitsInput;
        }
        if (_realizedChats.TryGetValue(chatId, out var realized))
        {
            realized.IsAwaitingInput = isAwaitingInput;
            realized.ReplyAwaitsInput = replyAwaitsInput;
        }
    }

    public void PromoteChat(RemoteChat incoming, bool isNewChat = false)
    {
        RemoteChat? existing = null;
        foreach (var group in _source)
        {
            var index = group.Chats.FindIndex(chat => chat.Id == incoming.Id);
            if (index < 0)
                continue;
            existing = group.Chats[index];
            existing = group.Chats[index];
            group.Chats.RemoveAt(index);
            break;
        }
        _source.RemoveAll(group => group.Chats.Count == 0);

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
            IsSessionActive = incoming.IsSessionActive || incoming.IsRunning,
            HasUnreadMessages = existing?.HasUnreadMessages ?? incoming.HasUnreadMessages,
            LastModelUsed = incoming.LastModelUsed ?? existing?.LastModelUsed,
            IsCompanion = incoming.IsCompanion || existing?.IsCompanion == true,
            Companion = incoming.Companion ?? existing?.Companion
        };

        // As the PC lists them: My Lumi is pinned whatever its own pin says, and stays the first pinned chat.
        var pinned = promoted.IsPinned || promoted.IsCompanion;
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
        target.Chats.Insert(!promoted.IsCompanion && target.Chats is [{ IsCompanion: true }, ..] ? 1 : 0, promoted);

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

    partial void OnSearchTextChanged(string value) => QueueServerReload(debounce: true);

    partial void OnSelectedChatIdChanged(Guid oldValue, Guid newValue)
    {
        if (_realizedChats.TryGetValue(oldValue, out var oldChat))
            oldChat.IsSelected = false;

        if (_realizedChats.TryGetValue(newValue, out var newChat))
            newChat.IsSelected = true;
    }

    private void ResetPageAndRebuild()
    {
        _visibleLimit = InitialVisibleChatLimit;
        Rebuild();
    }

    private void Rebuild()
    {
        var query = SearchText.Trim();
        var projected = new List<(string Label, List<RemoteChat> Chats)>();
        var remainingVisibleSlots = _visibleLimit;
        var matchingChatCount = _serverPaged ? _totalChatCount : 0;
        var visibleChatCount = 0;

        // The production source is already a server-filtered page. Tests and offline fixtures can
        // still provide a complete local source, so applying the same predicate here also gives
        // immediate visual feedback while a new server query is in flight.
        foreach (var group in _source)
        {
            List<RemoteChat>? visibleChats = null;

            foreach (var chat in group.Chats)
            {
                if (!MatchesFilter(chat, query))
                    continue;

                if (!_serverPaged)
                    matchingChatCount++;
                if (remainingVisibleSlots == 0)
                    continue;

                (visibleChats ??= []).Add(chat);
                remainingVisibleSlots--;
                visibleChatCount++;
            }

            if (visibleChats is not null)
                projected.Add((group.Label, visibleChats));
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
            var (label, chats) = projected[i];

            var existingGroup = Groups.FirstOrDefault(group => group.Label == label);
            if (existingGroup is null)
                Groups.Insert(i, new ChatGroupViewModel(label));
            else if (!ReferenceEquals(Groups[i], existingGroup))
                Groups.Move(Groups.IndexOf(existingGroup), i);

            var target = Groups[i].Chats;
            for (var j = 0; j < chats.Count; j++)
            {
                var sourceChat = chats[j];
                if (_realizedChats.TryGetValue(sourceChat.Id, out var chat))
                {
                    chat.Update(sourceChat);
                }
                else
                {
                    chat = new ChatListItemViewModel(sourceChat);
                    _realizedChats.Add(sourceChat.Id, chat);
                }

                chat.IsSelected = sourceChat.Id == SelectedChatId;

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

        _matchingChatCount = matchingChatCount;
        _visibleChatCount = visibleChatCount;
        OnPropertyChanged(nameof(MatchingChatCount));
        OnPropertyChanged(nameof(VisibleChatCount));
        OnPropertyChanged(nameof(HasMoreChats));
        OnPropertyChanged(nameof(VisibleChatCountLabel));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowRefreshingBar));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ResultsLabel));
        RowsChanged?.Invoke();
    }

    private bool MatchesFilter(RemoteChat chat, string query)
    {
        // The project filter is a hard gate: a chat outside the active project is not in the
        // list at all, however well it matches the search text.
        if (ProjectFilterId is { } projectId && chat.ProjectId != projectId)
        {
            return false;
        }

        return query.Length == 0 ||
               chat.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               (chat.Preview?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (chat.ProjectName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    [RelayCommand]
    private async Task LoadMoreChatsAsync()
    {
        if (!HasMoreChats)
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

            var page = await _pageSink!.GetChatPageAsync(
                0,
                InitialVisibleChatLimit,
                SearchText,
                ProjectFilterId,
                cancellationToken);
            if (page is not null
                && generation == Volatile.Read(ref _reloadGeneration)
                && !cancellationToken.IsCancellationRequested
                && page.Offset == 0
                && string.Equals(page.Query ?? "", SearchText.Trim(), StringComparison.Ordinal)
                && page.ProjectId == ProjectFilterId)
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
        foreach (var group in _source)
            group.Chats.RemoveAll(chat => incomingIds.Contains(chat.Id));
        _source.RemoveAll(group => group.Chats.Count == 0);
        foreach (var incomingGroup in page.Groups)
        {
            var target = _source.FirstOrDefault(group =>
                string.Equals(group.Label, incomingGroup.Label, StringComparison.Ordinal));
            if (target is null)
            {
                target = new RemoteChatGroup { Label = incomingGroup.Label };
                _source.Add(target);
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
}
