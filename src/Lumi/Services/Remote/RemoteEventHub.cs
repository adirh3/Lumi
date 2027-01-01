using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.ViewModels;

namespace Lumi.Services.Remote;

/// <summary>
/// Fans live desktop state out to connected phones over Server-Sent Events.
/// </summary>
/// <remarks>
/// SSE rather than WebSockets on purpose: <see cref="HttpListener"/>'s WebSocket support is
/// Windows-only, and Lumi ships on Linux and macOS too. SSE is a plain chunked HTTP response, so
/// the same server code works on every desktop platform and every mobile client.
///
/// The hub only ever pushes small notifications — status, a coalesced "this transcript changed"
/// tick, and hot streaming text. Bulk data is pulled over the regular request endpoints. That keeps
/// a dropped or slow phone from ever back-pressuring the UI thread.
/// </remarks>
internal sealed class RemoteEventHub : IDisposable
{
    /// <summary>Matches the desktop's own streaming UI throttle so phones feel the same cadence.</summary>
    private static readonly TimeSpan CoalesceInterval = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Phones keep a background stream for at most a minute so a short app switch resumes without a
    /// reconnect. Nothing is written to background streams, so one still open after this long was
    /// abandoned (app killed or frozen, network gone) and would otherwise hold a connection slot.
    /// </summary>
    internal static readonly TimeSpan BackgroundStreamLimit = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<Guid, RemoteEventClient> _clients = new();
    private readonly DataStore _dataStore;
    private readonly MainViewModel _main;
    private readonly Func<IReadOnlyList<string>> _modelsProvider;
    private readonly string? _revisionEpoch;
    private readonly TimeProvider _time;
    private readonly DispatcherTimer _coalesceTimer;
    private readonly ITimer _keepAliveTimer;
    private readonly Dictionary<ChatViewModel, SurfaceObserver> _surfaceObservers =
        new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Guid> _statusDirtyChatIds = [];
    private readonly HashSet<Guid> _transcriptDirtyChatIds = [];
    private readonly HashSet<Guid> _agentWorkChatIds = [];
    private readonly HashSet<Guid> _legacyWorkChatIds = [];
    private readonly Dictionary<Guid, int> _agentRows = [];
    private readonly Dictionary<Guid, long> _toldRevisions = [];
    /// <summary>Chats where Lumi started or stopped working since phones were last told. A step can do both.</summary>
    private readonly HashSet<Guid> _workMovedChatIds = [];
    private readonly HashSet<Guid> _deletedChatIds = [];
    private HashSet<Guid> _archivedChatIds = [];
    private readonly HashSet<Guid> _chatsWithSenderLinks = [];
    private readonly HashSet<Guid> _chatStateDirtyIds = [];
    private readonly HashSet<Guid> _linkedChatIds = [];
    private readonly Dictionary<Guid, ChatRowState> _chatRowStates = [];
    private readonly ConcurrentDictionary<Guid, long> _chatVersions = new();

    private bool _chatsDirty;
    private bool _libraryDirty;
    private bool _snapshotDirty;
    private string? _lastLibraryJson;
    // The pinned models phones were last told about, as one comparable string.
    private string? _publishedFavoriteModels;
    private string? _publishedNeedsYou;
    // Row hashes of the last whole first page sent to phones without row patches.
    private IReadOnlyDictionary<Guid, ulong>? _lastFullPageRows;
    private long _revision;
    private bool _disposed;

    public RemoteEventHub(
        DataStore dataStore,
        MainViewModel main,
        Func<IReadOnlyList<string>> modelsProvider,
        string? revisionEpoch = null,
        TimeProvider? time = null)
    {
        _dataStore = dataStore;
        _main = main;
        _modelsProvider = modelsProvider;
        _revisionEpoch = revisionEpoch;
        _time = time ?? TimeProvider.System;

        _coalesceTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = CoalesceInterval };
        _coalesceTimer.Tick += (_, _) => FlushPending();

        _keepAliveTimer = _time.CreateTimer(
            _ => SweepKeepAlive(),
            null,
            KeepAliveInterval,
            KeepAliveInterval);

        Dispatcher.UIThread.Post(Attach);
    }

    /// <summary>Monotonic transcript revision so clients can drop stale renders.</summary>
    public long Revision => Interlocked.Read(ref _revision);

    /// <summary>
    /// Bumped whenever this chat's transcript projection may have changed (message add/remove/update,
    /// rebuild or save). Together with a fingerprint of in-memory messages it versions transcripts.
    /// </summary>
    internal long GetChatVersion(Guid chatId) =>
        _chatVersions.TryGetValue(chatId, out var version) ? version : 0;

    public int ClientCount => _clients.Count;

    // ── Client registry ─────────────────────────────────────────────────────────────────────

    public RemoteEventClient AddClient(
        Stream stream,
        string deviceId,
        RemoteEventFrame? initialFrame = null,
        RemoteEventSubscription? subscription = null,
        string? initialCatalogVersion = null,
        string? initialLaunchpadVersion = null)
    {
        var client = new RemoteEventClient(
            stream,
            deviceId,
            subscription ?? new RemoteEventSubscription(),
            _time);
        // Bootstrap is never coalesced with later partial catalog snapshots. The first frame defines
        // the client's complete cache and must be delivered exactly once.
        if (initialFrame is { } frame && !client.Enqueue(frame))
        {
            client.Dispose();
            throw new InvalidDataException("The initial remote snapshot exceeds the event queue limit.");
        }
        client.RememberCatalogVersion(initialCatalogVersion);
        client.RememberLaunchpadVersion(initialLaunchpadVersion);
        _clients[client.Id] = client;
        Dispatcher.UIThread.Post(() =>
        {
            ReconcileMessageObservers();
            SendOpenWork(client);
        });
        return client;
    }

    public void RemoveClient(RemoteEventClient client)
    {
        _clients.TryRemove(client.Id, out _);
        client.Dispose();
        Dispatcher.UIThread.Post(ReconcileMessageObservers);
    }

    /// <summary>
    /// Pings foreground phones so a dead link is found by its failed write, and closes background
    /// streams held past <see cref="BackgroundStreamLimit"/>, which are never written to.
    /// </summary>
    internal void SweepKeepAlive()
    {
        var ping = new RemoteEventFrame(RemoteProtocol.Events.Ping, "{}");
        foreach (var client in _clients.Values)
        {
            if (client.IsForeground
                    ? !client.Enqueue(ping, RemoteProtocol.Events.Ping)
                    : client.IsAbandonedInBackground(BackgroundStreamLimit))
            {
                RemoveClient(client);
            }
        }
    }

    public async Task UpdateSubscriptionAsync(
        string deviceId,
        RemoteEventSubscription subscription)
    {
        var changes = new List<SubscriptionChange>();
        foreach (var client in _clients.Values)
        {
            if (string.Equals(client.DeviceId, deviceId, StringComparison.Ordinal)
                && client.WindowId == subscription.WindowId
                && client.TryUpdateSubscription(subscription, out var previous, out var current))
            {
                changes.Add(new SubscriptionChange(client, previous, current));
            }
        }

        if (changes.Count == 0)
            return;

        // A phone coming back to the foreground on its existing stream needs proof the stream is
        // still alive; a ping is the cheapest frame that provides it.
        foreach (var change in changes)
        {
            if (!change.Previous.IsForeground
                && change.Current.IsForeground
                && !change.Client.Enqueue(
                    new RemoteEventFrame(RemoteProtocol.Events.Ping, "{}"),
                    RemoteProtocol.Events.Ping))
            {
                RemoveClient(change.Client);
            }
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (changes.Any(static change =>
                    ObservedChatId(change.Previous) != ObservedChatId(change.Current)))
            {
                ReconcileMessageObservers();
            }

            foreach (var change in changes)
            {
                if (!change.Previous.IsForeground && change.Current.IsForeground)
                    CatchUpReturningClient(change.Client);
                PrimeNewChatScope(change);
                SendOpenWork(change.Client);
                var latest = change.Client.SnapshotSubscription();
                if (change.Client.UsesScopedPayloads && change.Client.WantsNewChatExperience
                    && !(change.Previous.IsForeground && change.Previous.IncludeLaunchpad))
                {
                    SendLaunchpad(change.Client, LaunchpadFrame());
                    _ = _main.ChatVM.RefreshAgentModelsAsync();
                }
                if (LatestWantsList(latest) && !LatestWantsList(change.Previous))
                {
                    var page = RemoteProjector.BuildChatPage(_dataStore, _main, 0, RemoteProtocol.ChatPageSize, null, null);
                    var frame = new RemoteEventFrame(RemoteProtocol.Events.Chats,
                        JsonSerializer.Serialize(page, RemoteJsonContext.Default.RemoteChatPage));
                    if (!change.Client.EnqueueChatPage(BuildChatPageFrames(page, frame), replace: true))
                        RemoveClient(change.Client);
                }
            }
        });

        static bool LatestWantsList(RemoteEventSubscription value) =>
            value.IsForeground && value.ScopedPayloads && value.IncludeChatList && value.LoadUnfilteredChatList;
    }

    private void PrimeNewChatScope(SubscriptionChange change)
    {
        var previousChatId = ObservedChatId(change.Previous);
        var currentChatId = ObservedChatId(change.Current);
        if (currentChatId is not { } chatId || currentChatId == previousChatId)
            return;
        if (_dataStore.Data.Chats.FirstOrDefault(chat => chat.Id == chatId) is { } chat
            && !change.Client.EnqueueStatus(BuildStatusFrames(chat, includeSlim: false, workCards: change.Client.HasWorkCards)))
        {
            RemoveClient(change.Client);
        }
    }

    /// <summary>
    /// Serializes one status for every phone, except for pauses on phones from before the shared cards.
    /// Compact-status phones that already hold the same plan and composer catalogs receive the slim frame instead.
    /// </summary>
    private RemoteStatusFrames BuildStatusFrames(Chat chat, bool includeSlim, bool workCards)
    {
        var owner = RemoteProjector.ResolveChatOwner(_main, chat.Id);
        var status = RemoteProjector.BuildStatus(_dataStore, owner ?? _main.ChatVM, chat, workCards);
        status.DetailsVersion = RemoteContentVersions.StatusDetails(status);
        var full = StatusFrameBytes(status);

        var catalogs = new RemoteContentHash();
        catalogs.Add(status.HasComposerCatalogs);
        foreach (var chips in new[]
                 {
                     status.AvailableAgents, status.AvailableSkills,
                     status.AvailableMcps, status.AvailableProjects
                 })
        {
            catalogs.Add(chips.Count);
            foreach (var chip in chips)
            {
                catalogs.Add(chip.Name);
                catalogs.Add(chip.Glyph);
                catalogs.Add(chip.Description);
                catalogs.Add(chip.Value);
                catalogs.Add(chip.Source);
            }
        }

        var plan = new RemoteContentHash();
        plan.Add(status.PlanContent);

        byte[]? slim = null;
        if (includeSlim)
        {
            RemoteContentVersions.OmitStatusDetails(status);
            slim = StatusFrameBytes(status);
        }

        var isWorking = status.IsBusy || status.IsStreaming;
        return new RemoteStatusFrames(
            chat.Id,
            full,
            slim,
            catalogs.Value,
            plan.Value,
            new ChatListActivity(
                isWorking,
                status.IsSessionActive || isWorking,
                status.HasUnreadMessages,
                status.IsAwaitingInput,
                status.ReplyAwaitsInput,
                status.IsPaused));

        static byte[] StatusFrameBytes(RemoteChatStatus value) =>
            Encoding.UTF8.GetBytes(new RemoteEventFrame(
                RemoteProtocol.Events.ChatStatus,
                JsonSerializer.Serialize(value, RemoteJsonContext.Default.RemoteChatStatus)).ToWire());
    }

    /// <summary>
    /// Hashes each first-page row together with its group, so a regrouped row counts as changed. A
    /// running chat's activity time, preview and message count move at every agent step; they count
    /// once the run ends, so a busy chat does not wake every phone that shows the chat list.
    /// </summary>
    internal static RemoteChatPageFrames BuildChatPageFrames(RemoteChatPage page, RemoteEventFrame fullFrame)
    {
        var rows = new Dictionary<Guid, ulong>();
        Guid? companionId = null;
        foreach (var group in page.Groups)
        {
            foreach (var chat in group.Chats)
            {
                if (chat.IsCompanion)
                    companionId = chat.Id;
                var hash = new RemoteContentHash();
                hash.Add(group.Label);
                hash.Add(JsonSerializer.SerializeToUtf8Bytes(
                    chat.IsRunning ? WithoutStepActivity(chat) : chat,
                    RemoteJsonContext.Default.RemoteChat));
                rows[chat.Id] = hash.Value;
            }
        }

        return new RemoteChatPageFrames(page, rows, Encoding.UTF8.GetBytes(fullFrame.ToWire()), companionId)
        {
            InboxHash = page.Inbox is { } inbox
                ? RemoteContentHash.Of(JsonSerializer.SerializeToUtf8Bytes(inbox, RemoteJsonContext.Default.RemoteChatInbox))
                : null
        };
    }

    /// <summary>A running row without the fields every agent step moves. Copies every other field.</summary>
    private static RemoteChat WithoutStepActivity(RemoteChat chat) => new()
    {
        Id = chat.Id,
        Title = chat.Title,
        ProjectId = chat.ProjectId,
        ProjectName = chat.ProjectName,
        Tag = chat.Tag,
        AgentId = chat.AgentId,
        AgentName = chat.AgentName,
        AgentGlyph = chat.AgentGlyph,
        IsPinned = chat.IsPinned,
        IsRunning = chat.IsRunning,
        IsPaused = chat.IsPaused,
        IsSessionActive = chat.IsSessionActive,
        IsAwaitingInput = chat.IsAwaitingInput,
        ReplyAwaitsInput = chat.ReplyAwaitsInput,
        HasUnreadMessages = chat.HasUnreadMessages,
        LastModelUsed = chat.LastModelUsed,
        IsCompanion = chat.IsCompanion,
        Companion = chat.Companion,
        ParentChatId = chat.ParentChatId,
        ParentChatTitle = chat.ParentChatTitle,
        SubChatCount = chat.SubChatCount
    };

    private static bool HaveSameRows(
        IReadOnlyDictionary<Guid, ulong> rows,
        IReadOnlyDictionary<Guid, ulong>? previous) =>
        previous is not null
        && rows.Count == previous.Count
        && rows.All(row => previous.TryGetValue(row.Key, out var hash) && hash == row.Value);

    private static Guid? ObservedChatId(RemoteEventSubscription subscription) =>
        subscription.IsForeground && subscription.TranscriptInterest != RemoteTranscriptInterest.Covered
            ? subscription.ChatId
            : null;

    public void Broadcast(
        RemoteEventFrame frame,
        string? coalesceKey = null,
        Func<RemoteEventClient, bool>? predicate = null)
    {
        if (_clients.IsEmpty)
            return;

        foreach (var client in _clients.Values)
        {
            if (predicate is not null && !predicate(client))
                continue;
            if (!client.Enqueue(frame, coalesceKey))
                RemoveClient(client);
        }
    }

    public void BroadcastJson<T>(
        string eventName,
        T payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        string? coalesceKey = null,
        Func<RemoteEventClient, bool>? predicate = null)
    {
        if (_clients.IsEmpty)
            return;

        Broadcast(
            new RemoteEventFrame(eventName, JsonSerializer.Serialize(payload, typeInfo)),
            coalesceKey,
            predicate);
    }

    internal bool HasChatSubscriber(Guid chatId) =>
        _clients.Values.Any(client => client.WantsChat(chatId));

    /// <summary>A phone has the chat on screen, rather than only keeping it current behind its list.</summary>
    internal bool IsChatOnPhoneScreen(Guid chatId) =>
        _clients.Values.Any(client => client.WindowId is null && client.IsShowingChat(chatId));

    /// <summary>Lumi is open on a phone: one of its streams is in the foreground.</summary>
    internal bool HasForegroundClient() =>
        _clients.Values.Any(static client => client.WindowId is null && client.IsForeground);

    internal bool HasChatListSubscriber() =>
        _clients.Values.Any(static client => client.WantsChatList);

    internal bool HasLibrarySubscriber() =>
        _clients.Values.Any(static client => client.WantsLibrary);

    // ── Desktop state subscriptions ─────────────────────────────────────────────────────────

    private void Attach()
    {
        if (_disposed)
            return;

        _main.PropertyChanged += OnMainPropertyChanged;
        _main.SettingsVM.PropertyChanged += OnSettingsPropertyChanged;
        _main.ChatFilterCountsChanged += MarkChatsDirty;
        _main.MyLumi.PropertyChanged += OnMyLumiChanged;
        _main.MyLumi.Profile.PropertyChanged += OnMyLumiProfileChanged;
        _main.ChatDeleted += OnChatDeleted;
        _main.ChatActivityOrReadStateChanged += OnChatActivityOrReadStateChanged;
        _main.ChatEvents.SuggestionsSettled += OnSuggestionsSettled;
        _main.ChatEvents.CopilotUsageChanged += OnCopilotUsageChanged;
        _main.ChatEvents.AttentionRaised += OnAttentionRaised;
        _main.ChatEvents.AttentionResolved += OnAttentionResolved;
        _dataStore.ChatContentChanged += OnChatContentChanged;
        _dataStore.IndexSaved += OnLibraryChanged;
        _publishedFavoriteModels = FavoriteModelsSignature();
        _publishedNeedsYou = NeedsYouSignature();

        ReconcileSurfaces();

        _coalesceTimer.Start();
    }

    private void Detach()
    {
        _main.PropertyChanged -= OnMainPropertyChanged;
        _main.SettingsVM.PropertyChanged -= OnSettingsPropertyChanged;
        _main.ChatFilterCountsChanged -= MarkChatsDirty;
        _main.MyLumi.PropertyChanged -= OnMyLumiChanged;
        _main.MyLumi.Profile.PropertyChanged -= OnMyLumiProfileChanged;
        _main.ChatDeleted -= OnChatDeleted;
        _main.ChatActivityOrReadStateChanged -= OnChatActivityOrReadStateChanged;
        _main.ChatEvents.SuggestionsSettled -= OnSuggestionsSettled;
        _main.ChatEvents.CopilotUsageChanged -= OnCopilotUsageChanged;
        _main.ChatEvents.AttentionRaised -= OnAttentionRaised;
        _main.ChatEvents.AttentionResolved -= OnAttentionResolved;
        _dataStore.ChatContentChanged -= OnChatContentChanged;
        _dataStore.IndexSaved -= OnLibraryChanged;

        foreach (var observer in _surfaceObservers.Values.ToList())
            DetachSurface(observer);

        _coalesceTimer.Stop();
    }

    /// <summary>
    /// Tracks every registered chat surface, including detached windows. The registry deliberately
    /// has no event stream, so the existing 100 ms coalescing tick also reconciles additions/removals.
    /// </summary>
    private void ReconcileSurfaces()
    {
        var active = new HashSet<ChatViewModel>(
            _main.ChatSurfaceRegistry.SnapshotSurfaces(),
            ReferenceEqualityComparer.Instance);
        foreach (var observer in _surfaceObservers.Values
                     .Where(observer => !active.Contains(observer.Surface))
                     .ToList())
        {
            DetachSurface(observer);
        }

        foreach (var surface in active)
        {
            if (!_surfaceObservers.ContainsKey(surface))
                AttachSurface(surface);
        }
    }

    private void AttachSurface(ChatViewModel surface)
    {
        var observer = new SurfaceObserver(this, surface);
        _surfaceObservers.Add(surface, observer);

        surface.PropertyChanged += observer.PropertyChanged;
        surface.Messages.CollectionChanged += observer.MessagesChanged;
        surface.ActiveSkillChips.CollectionChanged += observer.ComposerChipsChanged;
        surface.ActiveMcpChips.CollectionChanged += observer.ComposerChipsChanged;
        surface.AvailableAgentChips.CollectionChanged += observer.ComposerChipsChanged;
        surface.AvailableSkillChips.CollectionChanged += observer.ComposerChipsChanged;
        surface.AvailableMcpChips.CollectionChanged += observer.ComposerChipsChanged;
        surface.AvailableProjectChips.CollectionChanged += observer.ComposerChipsChanged;
        surface.ChatUpdated += observer.ChatUpdated;
        surface.ModelSwitchStateChanged += OnModelSwitchStateChanged;
        surface.TranscriptRebuilt += observer.TranscriptRebuilt;
        surface.FeatureManagementStateChanged += observer.LibraryChanged;

        SynchronizeObservedMessages(observer);
    }

    private void DetachSurface(SurfaceObserver observer)
    {
        if (!_surfaceObservers.Remove(observer.Surface))
            return;

        var surface = observer.Surface;
        surface.PropertyChanged -= observer.PropertyChanged;
        surface.Messages.CollectionChanged -= observer.MessagesChanged;
        surface.ActiveSkillChips.CollectionChanged -= observer.ComposerChipsChanged;
        surface.ActiveMcpChips.CollectionChanged -= observer.ComposerChipsChanged;
        surface.AvailableAgentChips.CollectionChanged -= observer.ComposerChipsChanged;
        surface.AvailableSkillChips.CollectionChanged -= observer.ComposerChipsChanged;
        surface.AvailableMcpChips.CollectionChanged -= observer.ComposerChipsChanged;
        surface.AvailableProjectChips.CollectionChanged -= observer.ComposerChipsChanged;
        surface.ChatUpdated -= observer.ChatUpdated;
        surface.ModelSwitchStateChanged -= OnModelSwitchStateChanged;
        surface.TranscriptRebuilt -= observer.TranscriptRebuilt;
        surface.FeatureManagementStateChanged -= observer.LibraryChanged;

        foreach (var message in observer.Messages)
            message.PropertyChanged -= observer.MessagePropertyChanged;
        observer.Messages.Clear();
    }

    private static void ObserveMessage(SurfaceObserver observer, ChatMessageViewModel message)
    {
        if (observer.Messages.Add(message))
            message.PropertyChanged += observer.MessagePropertyChanged;
    }

    private void SynchronizeObservedMessages(SurfaceObserver observer)
    {
        if (observer.CurrentChatId is not { } chatId || !HasChatSubscriber(chatId))
        {
            foreach (var message in observer.Messages.ToArray())
            {
                message.PropertyChanged -= observer.MessagePropertyChanged;
                observer.Messages.Remove(message);
            }
            return;
        }

        var activeMessages = new HashSet<ChatMessageViewModel>(
            observer.Surface.Messages,
            ReferenceEqualityComparer.Instance);
        foreach (var message in observer.Messages.Where(message => !activeMessages.Contains(message)).ToArray())
        {
            message.PropertyChanged -= observer.MessagePropertyChanged;
            observer.Messages.Remove(message);
        }

        foreach (var message in activeMessages)
            ObserveMessage(observer, message);
    }

    private void ReconcileMessageObservers()
    {
        if (_disposed)
            return;

        foreach (var observer in _surfaceObservers.Values)
            SynchronizeObservedMessages(observer);
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsConnected):
            case nameof(MainViewModel.ConnectionStatus):
                BroadcastConnection();
                break;
            case nameof(MainViewModel.ActiveChatId):
            case nameof(MainViewModel.FilterTags):
                MarkChatsDirty();
                break;
            case nameof(MainViewModel.ChatVM):
                ReconcileSurfaces();
                MarkChatsDirty();
                MarkStatusDirty(_main.ChatVM.CurrentChat?.Id);
                MarkTranscriptDirty(_main.ChatVM.CurrentChat?.Id);
                break;
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.PreferredModel)
            or nameof(SettingsViewModel.DefaultModel)
            or nameof(SettingsViewModel.DeviceName)
            or nameof(SettingsViewModel.ReasoningEffort)
            or nameof(SettingsViewModel.ResponseDetail)
            or nameof(SettingsViewModel.SuggestFollowUps)
            or nameof(SettingsViewModel.MyLumiModel))
            _snapshotDirty = true;
    }

    private void OnMyLumiChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MyLumiViewModel.IsEnabled) or nameof(MyLumiViewModel.Chat))
            MarkChatsDirty();
        if (e.PropertyName is nameof(MyLumiViewModel.IsEnabled) or nameof(MyLumiViewModel.IsInviteDismissed)
            or nameof(MyLumiViewModel.Chat))
            _snapshotDirty = true;
    }

    private void OnMyLumiProfileChanged(object? sender, PropertyChangedEventArgs e)
    {
        MarkChatsDirty();
        MarkTranscriptDirty(_main.MyLumi.Chat?.Id);
        _snapshotDirty = true;
    }

    private void OnChatActivityOrReadStateChanged(Guid chatId)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnChatActivityOrReadStateChanged(chatId));
            return;
        }

        if (HasChatListSubscriber())
        {
            _chatStateDirtyIds.Add(chatId);
            MarkChatsDirty();
        }
        MarkStatusDirty(chatId);
        // A participant's state is also on the other participants' headers. Only refresh chats
        // someone is following, never open the family's pages to find them.
        if (!_clients.IsEmpty && _dataStore.FindChat(chatId) is { } changed && _main.ChatVM.Strategies?.For(changed) is { } strategy)
        {
            foreach (var client in _clients.Values)
                if (ObservedChatId(client.SnapshotSubscription()) is { } id && id != chatId
                    && _dataStore.FindChat(id) is { } other && (other.ParentChatId ?? id) == (changed.ParentChatId ?? chatId)
                    && _main.ChatVM.Strategies.For(other) == strategy)
                    _statusDirtyChatIds.Add(id);
        }
        // A reply read leaves the chats the new chat says need the user.
        MarkNeedsYouDirty();
        MarkLinkedChatDirty(chatId);
    }

    /// <summary>A chat a card in My Lumi's transcript opens. From now on, how it stands is part of that transcript.</summary>
    internal void FollowLinkedChat(Guid chatId) => _linkedChatIds.Add(chatId);

    private void MarkLinkedChatDirty(Guid chatId)
    {
        if (_linkedChatIds.Contains(chatId))
            MarkTranscriptDirty(_main.MyLumi.Chat?.Id);
    }

    private void OnAttentionRaised(ChatAttention attention)
    {
        MarkNeedsYouDirty();
        // The native card can fill in an SDK message the phone already read, without changing the
        // observable message collection. Its answer or cancellation can settle in place too.
        if (attention.Kind is ChatAttentionKind.Question or ChatAttentionKind.Input)
            MarkTranscriptDirty(attention.ChatId);
        // An approval is never a message: it travels with the chat's status, also when another one already waits there.
        else if (attention.Kind is ChatAttentionKind.Approval)
            MarkStatusDirty(attention.ChatId);
    }

    private void OnAttentionResolved(Guid chatId, string requestId)
    {
        MarkNeedsYouDirty();
        MarkStatusDirty(chatId);
        var chat = _dataStore.Data.Chats.Find(candidate => candidate.Id == chatId);
        if (chat?.Messages.FindLast(message => message.QuestionId == requestId) is not null)
            MarkTranscriptDirty(chatId);
    }

    /// <summary>
    /// The new chat lists the chats that need the user. A question asked or answered, or a reply read, changes that
    /// list without saving the chat index, so phones on the new chat are sent it again once it really changed (a turn
    /// starting or ending elsewhere leaves it alone).
    /// </summary>
    private void MarkNeedsYouDirty()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(MarkNeedsYouDirty);
            return;
        }

        if (!_clients.Values.Any(static client => client.WantsNewChatExperience))
            return;

        var signature = NeedsYouSignature();
        if (string.Equals(signature, _publishedNeedsYou, StringComparison.Ordinal))
            return;

        _publishedNeedsYou = signature;
        _snapshotDirty = true;
    }

    private string NeedsYouSignature()
    {
        var needsYou = LaunchpadPlanner.SelectNeedsYou(
            _dataStore.Data.Chats.ToArray(), RemoteProjector.MaxLaunchpadNeedsYouChats, out var total);
        var signature = new StringBuilder().Append(total);
        foreach (var (chat, state) in needsYou)
            signature.Append(';').Append(chat.Id.ToString("N")).Append(':').Append((int)state);
        return signature.ToString();
    }

    internal void NoteSenderLinks(Guid chatId) => _chatsWithSenderLinks.Add(chatId);

    private void OnChatDeleted(Guid chatId)
    {
        MarkLinkedChatDirty(chatId);
        // A cached window can now link to a missing chat. Its next projection checks the links again.
        _chatsWithSenderLinks.Remove(chatId);
        foreach (var recipient in _chatsWithSenderLinks)
            MarkTranscriptDirty(recipient);
        _chatsWithSenderLinks.Clear();

        if (!HasChatListSubscriber())
            return;

        _deletedChatIds.Add(chatId);
        MarkChatsDirty();
    }

    /// <summary>Active skills / MCP servers are collections, so they never raise PropertyChanged.</summary>
    private void OnComposerChipsChanged(SurfaceObserver observer) =>
        MarkStatusDirty(observer.Surface.CurrentChat?.Id);

    private void OnChatPropertyChanged(SurfaceObserver observer, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ChatViewModel.IsBusy) or nameof(ChatViewModel.IsStreaming)
            && observer.Surface.CurrentChat?.Id is { } workingId && HasChatSubscriber(workingId))
            _workMovedChatIds.Add(workingId);

        switch (e.PropertyName)
        {
            case nameof(ChatViewModel.IsBusy):
            case nameof(ChatViewModel.IsAwaitingInput):
            case nameof(ChatViewModel.IsSessionActive):
                MarkChatsDirty();
                MarkStatusDirty(observer.Surface.CurrentChat?.Id);
                break;
            case nameof(ChatViewModel.IsStreaming):
            case nameof(ChatViewModel.HasUsedBrowser):
            case nameof(ChatViewModel.HasQueuedSends):
            case nameof(ChatViewModel.PauseStatusTitle):
            case nameof(ChatViewModel.PauseStatusDescription):
            case nameof(ChatViewModel.HeaderRunningText):
            case nameof(ChatViewModel.HeaderRunningAgents):
            case nameof(ChatViewModel.StatusText):
            case nameof(ChatViewModel.SelectedModel):
            case nameof(ChatViewModel.ContextCurrentTokens):
            case nameof(ChatViewModel.ContextTokenLimit):
            case nameof(ChatViewModel.SessionCostDisplay):
            case nameof(ChatViewModel.PlanContent):
            case nameof(ChatViewModel.SuggestionA):
            case nameof(ChatViewModel.SuggestionB):
            case nameof(ChatViewModel.SuggestionC):
            // Composer configuration. Without these the phone's pickers would show whatever was
            // true when it last opened the chat and never notice a change made on the PC. The
            // quality and context-window tiers in particular have no other trigger: changing them
            // on the desktop touches neither the transcript nor the chat list.
            case nameof(ChatViewModel.SelectedQuality):
            case nameof(ChatViewModel.QualityLevels):
            case nameof(ChatViewModel.SelectedContextWindowTier):
            case nameof(ChatViewModel.ContextWindowTiers):
            case nameof(ChatViewModel.SelectedAgentName):
            case nameof(ChatViewModel.SelectedAgentGlyph):
            case nameof(ChatViewModel.SelectedProjectName):
            case nameof(ChatViewModel.StrategyPage):
            case nameof(ChatViewModel.ComposerRunOptions):
                MarkStatusDirty(observer.Surface.CurrentChat?.Id);
                break;
            case nameof(ChatViewModel.ModelCatalogVersion):
                _snapshotDirty = true;
                break;
            case nameof(ChatViewModel.CurrentChat):
            {
                var previousChatId = observer.CurrentChatId;
                observer.CurrentChatId = observer.Surface.CurrentChat?.Id;
                MarkChatsDirty();
                MarkStatusDirty(previousChatId);
                MarkStatusDirty(observer.CurrentChatId);
                MarkTranscriptDirty(previousChatId);
                MarkTranscriptDirty(observer.CurrentChatId);
                SynchronizeObservedMessages(observer);
                break;
            }
        }
    }

    private void OnMessagesChanged(SurfaceObserver observer, NotifyCollectionChangedEventArgs change)
    {
        SynchronizeObservedMessages(observer);
        var chatId = observer.Surface.CurrentChat?.Id;
        if (change is { Action: NotifyCollectionChangedAction.Add, NewItems: { } added }
            && added.OfType<ChatMessageViewModel>().All(static message => ToolDisplayHelper.IsAgentStep(message.Message)))
            MarkAgentWorkDirty(chatId);
        else
            MarkTranscriptDirty(chatId);
    }

    private void OnMessagePropertyChanged(
        SurfaceObserver observer,
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (sender is not ChatMessageViewModel message)
            return;

        var chatId = observer.Surface.CurrentChat?.Id ?? observer.CurrentChatId;
        var hasChatSubscriber = chatId is { } observedChatId && HasChatSubscriber(observedChatId);

        // Only a live transition to Completed counts. Hydration and reconnect both start with
        // completed messages, and must not take over the workspace the user has open.
        if (e.PropertyName == nameof(ChatMessageViewModel.ToolStatus) && message.ToolStatus == "Completed"
            && hasChatSubscriber && chatId is { } delivering && !ToolDisplayHelper.IsAgentStep(message.Message)
            && RemoteProjector.AnnouncedFile(message.Message, previewOnly: true) is { } file)
        {
            BroadcastJson(RemoteProtocol.Events.FilePreview, new RemoteFilePreviewRequest(delivering, file),
                RemoteJsonContext.Default.RemoteFilePreviewRequest, $"file-preview:{delivering:N}",
                client => client.WindowId.HasValue && client.IsShowingChat(delivering) && client.WantsStreamText(delivering));
        }

        // Streaming assistant/reasoning text goes out on the hot path without pulling the whole
        // transcript. Each phone keeps its own slot: the frame is built when that phone's writer
        // reaches it, from the text the phone already received, so a backlog merges instead of
        // dropping a chunk.
        if (e.PropertyName == nameof(ChatMessageViewModel.Content)
            && message.IsStreaming
            && hasChatSubscriber
            && chatId is { } streamingChatId)
        {
            // My Lumi shows nothing while words stream (its phone shows Lumi typing), and its bubbles arrive
            // with the transcript once each message is whole.
            if (observer.Surface.CurrentChat?.IsCompanion == true)
                return;

            var isReasoning = message.Message.Role == "reasoning";
            if (isReasoning && !_dataStore.Data.Settings.ShowReasoning)
                return;

            var bounded = RemoteProtocol.TruncateForMobile(
                              message.Content,
                              isReasoning
                                  ? RemoteProtocol.MobileReasoningTextLimit
                                  : RemoteProtocol.MobileAssistantTextLimit)
                          ?? "";
            var messageId = message.Message.Id;
            // A phone's card names a live thought by its first line, so it hears of the thought once more, when
            // that line is whole, instead of every word. Those go to a phone that has the thought open.
            var isNamed = isReasoning && observer.NamedThoughtId != messageId && HasWholeFirstLine(message.Content);
            if (isNamed)
                observer.NamedThoughtId = messageId;
            if (isReasoning)
                StreamOpenWork(observer, message, streamingChatId);
            foreach (var client in _clients.Values)
            {
                if (!client.WantsStreamText(streamingChatId)
                    || (isReasoning && client.WantsCompactTranscript))
                {
                    if ((!isReasoning || isNamed) && client.WantsChat(streamingChatId))
                        EnqueueTranscriptChange(client, streamingChatId);
                    continue;
                }

                if (!client.EnqueueStreamText(streamingChatId, messageId, bounded, isReasoning))
                    RemoveClient(client);
            }

            return;
        }

        if (ToolDisplayHelper.IsAgentStep(message.Message) || ToolDisplayHelper.IsAgentAtWork(message.Message))
        {
            MarkAgentWorkDirty(chatId);
            return;
        }

        if (e.PropertyName == nameof(ChatMessage.ToolOutput)
            && hasChatSubscriber
            && chatId is { } workingChatId
            && StreamConsole(observer, message, workingChatId))
        {
            return;
        }

        MarkTranscriptDirty(chatId);
    }

    /// <summary>
    /// What a command at work prints goes to the phones that have its console open. To the others only its first words
    /// matter, which make it something to open. False when every phone has to refresh: for those words and when
    /// the command stops. A phone without cards still needs to read each change.
    /// </summary>
    private bool StreamConsole(SurfaceObserver observer, ChatMessageViewModel command, Guid chatId)
    {
        var message = command.Message;
        var isAtWork = message.ToolStatus == "InProgress"
                       || message.ToolCallId is { } call && observer.Surface.GetRunningBackgroundShellIds(chatId).Contains(call);
        if (!isAtWork || string.IsNullOrEmpty(message.ToolOutput))
        {
            observer.Printing.Remove(message.Id);
            return false;
        }

        StreamOpenWork(observer, command, chatId);
        if (observer.Printing.Add(message.Id))
            return false;
        if (_clients.Values.Any(client => !client.HasWorkCards && client.WantsChat(chatId)))
            MarkTranscriptDirty(chatId, legacyOnly: true);
        return true;
    }

    /// <summary>Sends what a thought or a command says by now to the phones that have it open, or to <paramref name="only"/> one.</summary>
    private void StreamOpenWork(
        SurfaceObserver observer, ChatMessageViewModel message, Guid chatId, RemoteEventClient? only = null)
    {
        var isConsole = message.Message.Role == "tool";
        (string Id, string Text)? work = null;
        foreach (var client in only is null ? _clients.Values : [only])
        {
            if (!client.HasOpenWork(chatId))
                continue;

            var (id, text) = work ??= isConsole
                ? RemoteWorkCards.ConsoleOf(message.Message)
                : RemoteWorkCards.ThoughtOf(observer.Surface.Messages, message);
            if (client.HasOpenWork(chatId, id) && !client.EnqueueWorkText(chatId, id, text, isConsole))
                RemoveClient(client);
        }
    }

    /// <summary>
    /// A phone that opens a thought or a console, or comes back to one, gets what it says by now, and what it says next
    /// follows. So a phone never asks for it again, and never shows less than there is.
    /// </summary>
    private void SendOpenWork(RemoteEventClient client)
    {
        foreach (var observer in _surfaceObservers.Values)
        {
            if (observer.Surface.CurrentChat?.Id is not { } chatId || !client.HasOpenWork(chatId))
                continue;

            foreach (var message in observer.Surface.Messages)
            {
                if (message is { IsStreaming: true, Message.Role: "reasoning" } || message.Message.ToolOutput is { Length: > 0 })
                    StreamOpenWork(observer, message, chatId, client);
            }
        }
    }

    /// <summary>A thought whose first line is whole by now is read with its name, which is then no news.</summary>
    private void NoteNamedThought(Guid chatId)
    {
        if (_surfaceObservers.Values.FirstOrDefault(observer => observer.CurrentChatId == chatId) is { Surface.Messages: [.., { Message.Role: "reasoning" } thought] } observer
            && HasWholeFirstLine(thought.Content))
            observer.NamedThoughtId = thought.Message.Id;
    }

    private static bool HasWholeFirstLine(string thought)
    {
        var text = thought.AsSpan().TrimStart();
        return text.Length >= RemoteProtocol.WorkCardTextLimit || text.Contains('\n');
    }

    private void OnChatUpdated(SurfaceObserver observer)
    {
        MarkChatListDirtyIfChanged(observer.Surface.CurrentChat?.Id);
        MarkStatusDirty(observer.Surface.CurrentChat?.Id);
    }

    private void OnModelSwitchStateChanged(Guid chatId) => MarkStatusDirty(chatId);

    private void OnTranscriptRebuilt(SurfaceObserver observer) =>
        MarkTranscriptDirty(observer.Surface.CurrentChat?.Id);

    private void OnLibraryChanged() => MarkLibraryDirty();

    /// <summary>
    /// Queues a library broadcast. Three unrelated paths can change the library and none of them knows
    /// about the others: the agent raises <c>FeatureManagementStateChanged</c>, a phone edit goes
    /// straight through <see cref="RemoteCommandRouter"/>, and a desktop CRUD page just mutates
    /// <c>AppData</c> and saves. All three are funnelled here, so the phone never shows a stale list.
    /// </summary>
    internal void MarkLibraryDirty()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(MarkLibraryDirty);
            return;
        }

        _libraryDirty = true;
        // A backgrounded phone's new-chat setups and pickers depend on the library too.
        MarkCatalogsMissedInBackground();
        // Pins live in settings, yet every phone's picker lists them first, including a phone with a
        // chat open, which hears no new-chat setups: a pin made anywhere reaches every phone.
        if (TakeFavoriteModelsChange() || _clients.Values.Any(static client => client.WantsNewChatExperience))
            _snapshotDirty = true;
    }

    private string FavoriteModelsSignature() =>
        string.Join('\n', _dataStore.Data.Settings.FavoriteModelIds ?? []);

    /// <summary>True once for each change to the pinned models since phones were last told.</summary>
    private bool TakeFavoriteModelsChange()
    {
        var signature = FavoriteModelsSignature();
        if (string.Equals(signature, _publishedFavoriteModels, StringComparison.Ordinal))
            return false;

        _publishedFavoriteModels = signature;
        return true;
    }

    /// <summary>Phones backgrounded on a kept stream receive the catalogs when they return.</summary>
    private void MarkCatalogsMissedInBackground()
    {
        foreach (var client in _clients.Values)
        {
            if (!client.IsForeground)
                client.MarkCatalogsMissed();
        }
    }

    private void OnChatContentChanged(Storage.ChatContentChange change)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnChatContentChanged(change));
            return;
        }

        MarkChatListDirtyIfChanged(change.ChatId);
        // Most saves hold what phones were told as it happened, or what agents did, which doesn't show.
        if (change.Revision > _toldRevisions.GetValueOrDefault(change.ChatId))
            MarkTranscriptDirty(change.ChatId);
    }

    private void OnSuggestionsSettled(Guid chatId, IReadOnlyList<string> suggestions)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnSuggestionsSettled(chatId, suggestions));
            return;
        }
        MarkStatusDirty(chatId);
    }

    private void OnCopilotUsageChanged(Guid chatId)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnCopilotUsageChanged(chatId));
            return;
        }

        if (!HasChatSubscriber(chatId)
            || _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId) is not { } chat)
            return;

        // Unlike full chat status, this must not repeat the unread flag and trigger a transcript refresh.
        BroadcastJson(RemoteProtocol.Events.ChatCopilotUsage,
            new RemoteChatCopilotUsage(chatId, RemoteProjector.BuildCopilotUsage(_dataStore, chat)),
            RemoteJsonContext.Default.RemoteChatCopilotUsage,
            coalesceKey: $"copilot-usage:{chatId:N}", predicate: client => client.WantsChat(chatId));
    }

    private void MarkChatListDirtyIfChanged(Guid? chatId)
    {
        if (!HasChatListSubscriber())
            return;

        if (chatId is not { } id)
            return;

        var chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == id);
        if (chat is null)
        {
            _chatRowStates.Remove(id);
            MarkChatsDirty();
            return;
        }

        var state = BuildChatRowState(chat);
        if (!_chatRowStates.TryGetValue(id, out var previous) || previous != state)
        {
            _chatRowStates[id] = state;
            MarkChatsDirty();
        }
    }

    private void MarkChatsDirty()
    {
        if (HasChatListSubscriber())
            _chatsDirty = true;
    }

    private static ChatRowState BuildChatRowState(Chat chat) => new(
        chat.Title,
        chat.UpdatedAt,
        chat.ProjectId,
        chat.TagId,
        chat.AgentId,
        chat.IsPinned,
        chat.HasUnreadMessages,
        chat.LastModelUsed,
        chat.ParentChatId);

    private void MarkStatusDirty(Guid? chatId)
    {
        if (chatId is { } id && HasChatSubscriber(id))
            _statusDirtyChatIds.Add(id);
    }

    private void MarkTranscriptDirty(Guid? chatId, bool legacyOnly = false)
    {
        Interlocked.Increment(ref _revision);
        if (chatId is not { } id)
            return;

        _chatVersions.AddOrUpdate(id, 1, static (_, version) => version + 1);
        if (HasChatSubscriber(id))
            (legacyOnly ? _legacyWorkChatIds : _transcriptDirtyChatIds).Add(id);
    }

    /// <summary>
    /// An agent took a step or wrote on. That stays in its run, so phones are told only if their rows changed by it
    /// (<see cref="TellOfAgentWork"/>). Whoever reads the chat next still gets all of it.
    /// </summary>
    private void MarkAgentWorkDirty(Guid? chatId)
    {
        Interlocked.Increment(ref _revision);
        if (chatId is not { } id)
            return;

        _chatVersions.AddOrUpdate(id, 1, static (_, version) => version + 1);
        if (HasChatSubscriber(id))
            _agentWorkChatIds.Add(id);
    }

    /// <summary>
    /// Agents take several steps a second and write on in between. Compared once those are in the transcript, their rows
    /// rarely changed. Phones from before cards list the steps themselves, so they hear of each.
    /// </summary>
    private void TellOfAgentWork()
    {
        foreach (var chatId in _agentWorkChatIds)
        {
            if (!HasChatSubscriber(chatId))
                continue;

            if (NoteAgentRows(chatId))
                _transcriptDirtyChatIds.Add(chatId);
            else
                _legacyWorkChatIds.Add(chatId);
        }
        _agentWorkChatIds.Clear();

        // What else changed moves the rows too, and is told now. The next step is compared with that.
        foreach (var chatId in _transcriptDirtyChatIds.Where(_agentRows.ContainsKey))
            NoteAgentRows(chatId);
    }

    /// <summary>Whether agents' rows are others than the phones know, which they are about to be told.</summary>
    private bool NoteAgentRows(Guid chatId)
    {
        if (_surfaceObservers.Values.FirstOrDefault(observer => observer.CurrentChatId == chatId) is not { Surface: var surface })
            return true;

        var rows = RemoteWorkCards.AgentRowsOf(surface.TranscriptTurns);
        if (_agentRows.TryGetValue(chatId, out var told) && told == rows)
            return false;
        _agentRows[chatId] = rows;
        return true;
    }

    // ── Coalesced flush ─────────────────────────────────────────────────────────────────────

    private void FlushPending()
    {
        ReconcileSurfaces();

        if (_clients.IsEmpty)
        {
            _chatsDirty = _libraryDirty = _snapshotDirty = false;
            _statusDirtyChatIds.Clear();
            _transcriptDirtyChatIds.Clear();
            _agentWorkChatIds.Clear();
            _legacyWorkChatIds.Clear();
            _workMovedChatIds.Clear();
            _deletedChatIds.Clear();
            _chatStateDirtyIds.Clear();
            return;
        }

        if (_chatsDirty)
        {
            _chatsDirty = false;
            if (HasChatListSubscriber())
            {
                var page = RemoteProjector.BuildChatPage(
                    _dataStore,
                    _main,
                    offset: 0,
                    limit: RemoteProtocol.ChatPageSize,
                    query: null,
                    projectId: null);
                foreach (var chat in _dataStore.Data.Chats)
                    _chatRowStates[chat.Id] = BuildChatRowState(chat);
                page.RemovedChatIds = [.. _deletedChatIds];
                // An archived chat leaves the list too. A patch can't say so: what it removes, a phone lets go of for good.
                var archived = _dataStore.Data.Chats.Where(static chat => chat.IsArchived).Select(static chat => chat.Id).ToHashSet();
                var isAnyArchived = !archived.IsSubsetOf(_archivedChatIds);
                _archivedChatIds = archived;
                var pageJson = JsonSerializer.Serialize(page, RemoteJsonContext.Default.RemoteChatPage);
                var fullFrame = new RemoteEventFrame(RemoteProtocol.Events.Chats, pageJson);
                var rowFrames = BuildChatPageFrames(page, fullFrame);
                // Older phones re-sort their whole list on every page, so a page whose rows only
                // moved through agent steps is not sent to them at all.
                var fullPageChanged = page.RemovedChatIds.Count > 0
                                      || !HaveSameRows(rowFrames.RowHashes, _lastFullPageRows);
                var sentFullPage = false;
                foreach (var client in _clients.Values)
                {
                    if (!client.WantsChatList)
                        continue;

                    // Row-patch phones merge pushes, so they receive only rows that changed since
                    // their own previous page; older phones receive the whole first page.
                    bool queued;
                    if (client.WantsChatRowPatches)
                    {
                        queued = client.EnqueueChatPage(rowFrames, replace: isAnyArchived);
                    }
                    else if (fullPageChanged)
                    {
                        queued = client.Enqueue(fullFrame, RemoteProtocol.Events.Chats);
                        sentFullPage = true;
                    }
                    else
                    {
                        continue;
                    }

                    if (!queued)
                        RemoveClient(client);
                }

                if (sentFullPage)
                    _lastFullPageRows = rowFrames.RowHashes;
            }
            _deletedChatIds.Clear();
        }

        if (_snapshotDirty)
        {
            _snapshotDirty = false;
            // Marked first: a phone that returns during this flush is either marked or included.
            MarkCatalogsMissedInBackground();
            foreach (var group in _clients.Values.Where(client => client.IsForeground).GroupBy(client => client.UsesScopedPayloads))
            {
                var (frame, version) = CatalogFrame(group.Key);
                var launchpadClients = group.Key ? group.Where(client => client.WantsNewChatExperience).ToArray() : [];
                foreach (var client in group)
                    if (!client.EnqueueCatalog(frame, version))
                        RemoveClient(client);
                if (launchpadClients.Length > 0)
                {
                    var launchpad = LaunchpadFrame();
                    foreach (var client in launchpadClients)
                        SendLaunchpad(client, launchpad);
                }
            }
        }

        if (_statusDirtyChatIds.Count > 0 || _chatStateDirtyIds.Count > 0)
        {
            var dirtyChatIds = _statusDirtyChatIds.Union(_chatStateDirtyIds).ToArray();
            _statusDirtyChatIds.Clear();
            foreach (var chatId in dirtyChatIds)
            {
                // A first-page list patch cannot update an older row the phone has already paged in.
                // Reuse per-chat coalescing so these read/running transitions are not lost when a
                // slower client replaces its pending first-page patch.
                var includeChatList = _chatStateDirtyIds.Contains(chatId);
                if (!HasChatSubscriber(chatId) && !(includeChatList && HasChatListSubscriber()))
                    continue;

                var chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId);
                if (chat is null)
                    continue;

                bool Wants(RemoteEventClient client) =>
                    client.WantsChat(chatId) || (includeChatList && client.WantsChatList);
                var includeSlim = _clients.Values.Any(client => client.WantsCompactStatus && Wants(client));
                var frames = BuildStatusFrames(chat, includeSlim, workCards: true);
                RemoteStatusFrames? legacyPause = null;
                // Lumi's last words are the turn's answer once it is done, which none of its messages says.
                if (_workMovedChatIds.Remove(chatId) && !frames.ListActivity.IsRunning)
                    MarkTranscriptDirty(chatId);
                foreach (var client in _clients.Values)
                {
                    // A phone that shows only the list hears about this chat when its row's running
                    // or unread state changes; the running flag that flickers at every agent step does not.
                    if (!Wants(client))
                        continue;
                    var status = chat.IsPaused && !client.HasWorkCards
                        ? legacyPause ??= BuildStatusFrames(chat, includeSlim, workCards: false)
                        : frames;
                    if (!client.EnqueueStatus(status, listOnly: !client.WantsChat(chatId)))
                    {
                        RemoveClient(client);
                    }
                }
            }
            _chatStateDirtyIds.Clear();
        }

        TellOfAgentWork();
        foreach (var chatId in _legacyWorkChatIds)
        {
            if (_transcriptDirtyChatIds.Contains(chatId))
                continue;
            foreach (var client in _clients.Values)
                if (!client.HasWorkCards && client.WantsChat(chatId))
                    EnqueueTranscriptChange(client, chatId);
        }
        _legacyWorkChatIds.Clear();
        if (_transcriptDirtyChatIds.Count > 0)
        {
            var dirtyChatIds = _transcriptDirtyChatIds.ToArray();
            _transcriptDirtyChatIds.Clear();
            foreach (var chatId in dirtyChatIds)
            {
                if (!HasChatSubscriber(chatId))
                    continue;

                // It covers what changed silently since the chat was marked, which a window read in between lacks.
                _toldRevisions[chatId] = ChatMessage.LastRevision;
                _chatVersions.AddOrUpdate(chatId, 1, static (_, version) => version + 1);
                NoteNamedThought(chatId);
                var frame = TranscriptChange(chatId);
                foreach (var client in _clients.Values)
                    EnqueueTranscriptChange(client, chatId, frame);
            }
        }

        if (_libraryDirty)
        {
            _libraryDirty = false;
            if (!HasLibrarySubscriber())
            {
                _lastLibraryJson = null;
                return;
            }

            var libraryJson = JsonSerializer.Serialize(
                RemoteProjector.BuildLibrary(_dataStore),
                RemoteJsonContext.Default.RemoteLibrary);
            if (!string.Equals(libraryJson, _lastLibraryJson, StringComparison.Ordinal))
            {
                _lastLibraryJson = libraryJson;
                Broadcast(
                    new RemoteEventFrame(RemoteProtocol.Events.Library, libraryJson),
                    RemoteProtocol.Events.Library,
                    static client => client.WantsLibrary);
            }
        }
    }

    private RemoteEventFrame TranscriptChange(Guid chatId) => new(
        RemoteProtocol.Events.TranscriptInvalidated,
        JsonSerializer.Serialize(new RemoteTranscriptInvalidated
        {
            ChatId = chatId,
            RevisionEpoch = _revisionEpoch,
            Revision = Revision
        }, RemoteJsonContext.Default.RemoteTranscriptInvalidated));

    private void EnqueueTranscriptChange(RemoteEventClient client, Guid chatId, RemoteEventFrame? frame = null)
    {
        if (!client.EnqueueTranscriptChange(chatId, frame ?? TranscriptChange(chatId)))
            RemoveClient(client);
    }

    private void BroadcastConnection()
    {
        if (!_clients.IsEmpty)
            Broadcast(ConnectionFrame(), RemoteProtocol.Events.Connection, static client => client.IsForeground);
    }

    private RemoteEventFrame ConnectionFrame() => new(
        RemoteProtocol.Events.Connection,
        JsonSerializer.Serialize(
            new RemoteConnectionStatus
            {
                IsConnected = _main.IsConnected,
                Status = _main.ConnectionStatus
            },
            RemoteJsonContext.Default.RemoteConnectionStatus));

    /// <summary>The partial snapshot carrying model and composer catalogs and the new-chat setup.</summary>
    private (RemoteEventFrame Frame, string? Version) CatalogFrame(bool scoped)
    {
        var catalogs = RemoteProjector.BuildSnapshot(
            _dataStore,
            _main,
            _modelsProvider(),
            includeChatList: false,
            includeLibrary: false,
            isPartial: true,
            scoped: scoped);
        RemoteContentVersions.ApplySectionVersions(catalogs);
        return (new RemoteEventFrame(
            RemoteProtocol.Events.Snapshot,
            JsonSerializer.Serialize(catalogs, RemoteJsonContext.Default.RemoteSnapshot)), catalogs.SettingsVersion);
    }

    private (RemoteEventFrame Frame, string Version) LaunchpadFrame()
    {
        var experience = RemoteProjector.BuildNewChatExperience(_dataStore, _main.ChatVM);
        var json = JsonSerializer.Serialize(experience, RemoteJsonContext.Default.RemoteNewChatExperience);
        return (new RemoteEventFrame(RemoteProtocol.Events.Launchpad, json),
            RemoteContentVersions.Version(Encoding.UTF8.GetBytes(json)));
    }

    private void SendLaunchpad(RemoteEventClient client, (RemoteEventFrame Frame, string Version) launchpad)
    {
        if (!client.EnqueueLaunchpad(launchpad.Frame, launchpad.Version))
            RemoveClient(client);
    }

    /// <summary>
    /// A phone returning on its kept stream missed what is pushed to foreground phones only: the
    /// desktop's connection state and, if they changed meanwhile, the catalogs.
    /// </summary>
    private void CatchUpReturningClient(RemoteEventClient client)
    {
        var queued = client.Enqueue(ConnectionFrame(), RemoteProtocol.Events.Connection);
        if (queued && client.TakeMissedCatalogs())
        {
            var (frame, version) = CatalogFrame(client.UsesScopedPayloads);
            queued = client.EnqueueCatalog(frame, version);
        }
        if (!queued)
            RemoveClient(client);
    }

    private sealed class SurfaceObserver
    {
        public SurfaceObserver(RemoteEventHub owner, ChatViewModel surface)
        {
            Surface = surface;
            CurrentChatId = surface.CurrentChat?.Id;
            PropertyChanged = (_, args) => owner.OnChatPropertyChanged(this, args);
            MessagesChanged = (_, args) => owner.OnMessagesChanged(this, args);
            ComposerChipsChanged = (_, _) => owner.OnComposerChipsChanged(this);
            MessagePropertyChanged = (sender, args) =>
                owner.OnMessagePropertyChanged(this, sender, args);
            ChatUpdated = () => owner.OnChatUpdated(this);
            TranscriptRebuilt = () => owner.OnTranscriptRebuilt(this);
            LibraryChanged = owner.OnLibraryChanged;
        }

        public ChatViewModel Surface { get; }
        public Guid? CurrentChatId { get; set; }
        public Guid NamedThoughtId { get; set; }
        /// <summary>The commands at work whose first words the phones were told of.</summary>
        public HashSet<Guid> Printing { get; } = [];
        public HashSet<ChatMessageViewModel> Messages { get; } =
            new(ReferenceEqualityComparer.Instance);
        public PropertyChangedEventHandler PropertyChanged { get; }
        public NotifyCollectionChangedEventHandler MessagesChanged { get; }
        public NotifyCollectionChangedEventHandler ComposerChipsChanged { get; }
        public PropertyChangedEventHandler MessagePropertyChanged { get; }
        public Action ChatUpdated { get; }
        public Action TranscriptRebuilt { get; }
        public Action LibraryChanged { get; }
    }

    private readonly record struct ChatRowState(
        string Title,
        DateTimeOffset UpdatedAt,
        Guid? ProjectId,
        Guid? TagId,
        Guid? AgentId,
        bool IsPinned,
        bool HasUnreadMessages,
        string? LastModelUsed,
        Guid? ParentChatId);

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _keepAliveTimer.Dispose();

        if (Dispatcher.UIThread.CheckAccess())
            Detach();
        else
            Dispatcher.UIThread.Post(Detach);

        foreach (var client in _clients.Values)
            client.Dispose();
        _clients.Clear();
    }

    private readonly record struct SubscriptionChange(
        RemoteEventClient Client,
        RemoteEventSubscription Previous,
        RemoteEventSubscription Current);
}
