using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Capabilities;
using Lumi.Services.LocalApi;

namespace Lumi.ViewModels;

public sealed class ChatSessionStore : IDisposable
{
    private const int DefaultMaxIdleCachedSurfaces = 8;
    // Every cached surface is a recently used parallel-work chat, so keep its Copilot session warm.
    // The surface LRU is the hard process bound: the ninth idle chat evicts and destroys the oldest.

    // Keep the most recent chat's hydrated data for quick switch-back. No idle surface owns views.
    private const int MaxHydratedIdleSurfaces = 1;

    private readonly DataStore _dataStore;
    private readonly CopilotService? _copilotService;
    private readonly AgentRuntimeRegistry _agentRuntimes;
    private readonly ChatSurfaceRegistry _registry;
    // Owned for the store's entire lifetime so every surface (and every window sharing this store)
    // drives the same manage_chats backend; no per-window owner can dispose it out from under another.
    private readonly ChatOrchestrationService _orchestrationService;
    private readonly GlobalSearchService? _globalSearchService;
    private readonly Lumi.Services.Byok.ISecureKeyStore? _secureKeyStore;
    private readonly ChatEventHub _chatEvents;
    private readonly CapabilityCatalog _capabilityCatalog;
    private readonly bool _ownsCapabilityCatalog;
    private readonly ByokRateLimiter _byokRateLimiter;
    private readonly Func<ChatViewModel, Chat, Task> _loadChatAsync;
    private readonly int _maxIdleCachedSurfaces;
    private readonly int _maxWarmIdleSessions;
    private readonly Dictionary<Guid, ChatViewModel> _sessionsByChatId = [];
    private readonly object _mcpProxyReleaseGate = new();
    private readonly Dictionary<Guid, Task> _mcpProxyReleaseTasks = [];
    private readonly Dictionary<ChatViewModel, int> _hostCounts = [];
    private readonly HashSet<ChatViewModel> _surfaces = [];
    private readonly LinkedList<ChatViewModel> _idleSurfacesLru = new();
    private readonly SemaphoreSlim _acquireChatLock = new(1, 1);
    private readonly DispatcherTimer _idleSessionTimer;
    private readonly Dictionary<Guid, object> _pendingMessageReleases = [];
    private Task _evictedMessagesRelease = Task.CompletedTask;
    private bool _isDisposed;

    public ChatSessionStore(
        DataStore dataStore,
        CopilotService copilotService,
        ChatSurfaceRegistry registry,
        GlobalSearchService? globalSearchService = null,
        Lumi.Services.Byok.ISecureKeyStore? secureKeyStore = null,
        ChatEventHub? chatEvents = null,
        CapabilityCatalog? capabilityCatalog = null)
        : this(
            dataStore,
            copilotService,
            registry,
            static (surface, chat) => surface.LoadChatAsync(chat),
            globalSearchService: globalSearchService,
            secureKeyStore: secureKeyStore,
            chatEvents: chatEvents,
            capabilityCatalog: capabilityCatalog)
    {
    }

    internal ChatSessionStore(
        DataStore dataStore,
        CopilotService? copilotService,
        ChatSurfaceRegistry registry,
        Func<ChatViewModel, Chat, Task> loadChatAsync,
        int maxIdleCachedSurfaces = DefaultMaxIdleCachedSurfaces,
        int? maxWarmIdleSessions = null,
        GlobalSearchService? globalSearchService = null,
        Lumi.Services.Byok.ISecureKeyStore? secureKeyStore = null,
        ChatEventHub? chatEvents = null,
        CapabilityCatalog? capabilityCatalog = null,
        AgentRuntimeRegistry? agentRuntimes = null)
    {
        if (maxIdleCachedSurfaces < 0)
            throw new ArgumentOutOfRangeException(nameof(maxIdleCachedSurfaces));
        var warmIdleSessionLimit = maxWarmIdleSessions ?? maxIdleCachedSurfaces;
        if (warmIdleSessionLimit < 0 || warmIdleSessionLimit > maxIdleCachedSurfaces)
            throw new ArgumentOutOfRangeException(nameof(maxWarmIdleSessions));

        _dataStore = dataStore;
        _copilotService = copilotService;
        _agentRuntimes = agentRuntimes ?? new AgentRuntimeRegistry(copilotService, dataStore.Data.Settings);
        _registry = registry;
        _globalSearchService = globalSearchService;
        _secureKeyStore = secureKeyStore;
        _byokRateLimiter = copilotService?.ByokRateLimiter ?? new();
        _chatEvents = chatEvents ?? new ChatEventHub();
        _ownsCapabilityCatalog = capabilityCatalog is null;
        _capabilityCatalog = capabilityCatalog ?? CapabilityCatalog.ForChats(dataStore, copilotService);
        _loadChatAsync = loadChatAsync;
        _maxIdleCachedSurfaces = maxIdleCachedSurfaces;
        _maxWarmIdleSessions = warmIdleSessionLimit;
        // Pass `this`: the service only stores the reference (it makes no store calls during construction).
        _orchestrationService = new ChatOrchestrationService(dataStore, registry, this);
        OrchestrationService = _orchestrationService;
        Strategies = new ChatStrategies(dataStore, this);
        var localServer = new LocalChatServer(_orchestrationService, DataStore.UsesIsolatedProfile ? 0 : LocalChatServer.DefaultPort);
        ProgrammaticAccess = new ProgrammaticAccessViewModel(dataStore, localServer);
        if (copilotService is not null)
        {
            copilotService.Reconnected += OnCopilotReconnected;
            copilotService.PluginsChanged += OnPluginsChanged;
        }
        _idleSessionTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _idleSessionTimer.Tick += OnIdleSessionTimer;
        _idleSessionTimer.Start();
    }

    /// <summary>
    /// Raised when any tracked surface reports a feature-management change (a project, skill,
    /// agent, MCP server, memory, or job created/updated/deleted through a chat tool).
    /// This lets the main window refresh its bound collections regardless of which surface
    /// executed the change — including chats running in the background, background-job chats,
    /// and detached chat windows.
    /// </summary>
    public event Action? SurfaceFeatureManagementStateChanged;
    internal BackgroundJobService? BackgroundJobs { get; set; }
    internal List<SettingsViewModel> SettingsWindows { get; } = [];

    /// <summary>Raised when an approval card in any surface remembered an approval for a chat or project.</summary>
    public event Action? SurfaceApprovalsRemembered;

    internal event Action<Chat>? SurfaceChatChanged;

    /// <summary>
    /// The chat-orchestration backend shared with every surface this store creates, so any chat
    /// (foreground, background, or detached) can drive the <c>manage_chats</c> tool. Created and
    /// owned by the store (disposed with it) so its lifetime tracks the store rather than any single
    /// window that happens to share it; tests may replace it with an instrumented instance.
    /// </summary>
    public ChatOrchestrationService OrchestrationService { get; set; }

    internal ChatStrategies Strategies { get; }
    internal ProgrammaticAccessViewModel ProgrammaticAccess { get; }
    internal ChatEventHub ChatEvents => _chatEvents;
    internal AgentRuntime RuntimeFor(Chat chat) => _agentRuntimes.ForChat(chat);
    internal AgentRuntimeRegistry AgentRuntimes => _agentRuntimes;

    /// <summary>The capability catalog every surface reads; Customize lists external items from it too.</summary>
    internal CapabilityCatalog CapabilityCatalog => _capabilityCatalog;

    public ChatViewModel AcquireDraft(Guid? projectId, Action<ChatViewModel>? configure = null)
    {
        ThrowIfDisposed();

        var surface = CreateTrackedSurface(configure);
        // Retain BEFORE seeding the draft's project context. SetDraftProjectContext raises a
        // PropertyChanged the store listens to (OnSurfacePropertyChanged -> CacheOrReleaseIfIdleAndUnhosted).
        // A brand-new draft has no CurrentChat and hostCount 0, so that callback would treat it as an idle,
        // uncacheable, unhosted surface and dispose it on the spot — handing the caller a disposed surface
        // that then throws ObjectDisposedException on first send. Retaining first (hostCount = 1) makes the
        // callback treat it as hosted and leave it alive.
        Retain(surface);
        SetDraftProjectContext(surface, projectId);
        return surface;
    }

    public async Task<ChatViewModel> AcquireChatAsync(Chat chat, Action<ChatViewModel>? configure = null)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(chat);

        await _acquireChatLock.WaitAsync();
        try
        {
            ThrowIfDisposed();
            _pendingMessageReleases.Remove(chat.Id);

            if (!_sessionsByChatId.TryGetValue(chat.Id, out var surface))
            {
                surface = CreateTrackedSurface(configure);
                _sessionsByChatId[chat.Id] = surface;
            }

            Retain(surface);
            if (surface.CurrentChat?.Id != chat.Id)
            {
                try
                {
                    await _loadChatAsync(surface, chat);
                }
                catch
                {
                    Release(surface);
                    throw;
                }
            }

            return surface;
        }
        finally
        {
            _acquireChatLock.Release();
        }
    }

    public void Retain(ChatViewModel surface)
    {
        ThrowIfDisposed();
        TrackSurface(surface);
        RemoveFromIdleCache(surface);
        _hostCounts[surface] = _hostCounts.TryGetValue(surface, out var count) ? count + 1 : 1;
    }

    public void Release(ChatViewModel surface)
    {
        if (!_hostCounts.TryGetValue(surface, out var count))
            return;

        if (count > 1)
        {
            _hostCounts[surface] = count - 1;
            return;
        }

        _hostCounts[surface] = 0;
        surface.SuspendWorkspaceHistoryLoad();
        CacheOrReleaseIfIdleAndUnhosted(surface);
    }

    public void CleanupChat(Guid chatId)
    {
        if (_dataStore.FindChat(chatId) is { } chat)
            Strategies.Leave(chat);

        foreach (var surface in _surfaces.ToArray())
        {
            if (surface.CurrentChat?.Id == chatId
                || surface.OwnsLiveChat(chatId)
                || surface.HasBrowserService(chatId))
                surface.CleanupSession(chatId);
        }

        if (_sessionsByChatId.TryGetValue(chatId, out var mappedSurface)
            && _hostCounts.GetValueOrDefault(mappedSurface) == 0)
        {
            UntrackSurface(mappedSurface, dispose: true);
        }
    }

    public Task BeginMcpProxyCleanupAsync(Guid chatId)
    {
        foreach (var surface in _surfaces.ToArray())
            surface.TryBeginMcpProxyCleanup(chatId, out _);

        lock (_mcpProxyReleaseGate)
        {
            return _mcpProxyReleaseTasks.TryGetValue(chatId, out var releaseTask)
                ? releaseTask
                : Task.CompletedTask;
        }
    }

    public IReadOnlyList<ChatViewModel> SnapshotSurfaces() => _surfaces.ToArray();
    internal int MaxIdleCachedSurfaces => _maxIdleCachedSurfaces;

    internal async Task ReleaseIdleSessionsAsync(DateTimeOffset utcNow)
    {
        if (_isDisposed)
            return;

        var idleTimeout = TimeSpan.FromMinutes(_dataStore.Data.Settings.IdleSessionTimeoutMinutes);
        foreach (var surface in _surfaces.ToArray())
            surface.ReleaseIdleSessionRuntimes(utcNow, idleTimeout);
        if (_copilotService is not null)
            await _copilotService.ReleaseIdleSuggestionSessionAsync(utcNow, idleTimeout);
    }

    private async void OnIdleSessionTimer(object? sender, EventArgs args)
    {
        try
        {
            await ReleaseIdleSessionsAsync(DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("[Chat] Could not release idle Copilot sessions: {0}", ex);
        }
    }

    /// <summary>User commands respect the chat's control scope. Internal transitions always target one session.</summary>
    public Task<string?> SetChatPausedAsync(Chat chat, bool paused)
        => Strategies.Configuration(chat)?.PauseTarget?.SetPausedAsync(paused) ?? SetOneChatPausedAsync(chat, paused);

    internal async Task<string?> SetOneChatPausedAsync(Chat chat, bool paused, bool resumeInterrupted = false)
    {
        ThrowIfDisposed();
        if (!paused && resumeInterrupted && NeedsResume(chat))
        {
            var interrupted = await AcquireChatAsync(chat);
            try { return await interrupted.ResumeInterruptedTurnAsync(chat); }
            finally { Release(interrupted); }
        }

        if (_sessionsByChatId.TryGetValue(chat.Id, out var owner))
            return await owner.TrySetChatPausedAsync(chat, paused);

        if (!paused && chat.IsPaused)
        {
            var surface = await AcquireChatAsync(chat);
            try { return await surface.TrySetChatPausedAsync(chat, false); }
            finally { Release(surface); }
        }

        chat.IsPaused = paused;
        chat.IsPausePending = false;
        _dataStore.MarkChatChanged(chat);
        if (_dataStore.Data.Settings.AutoSaveChats)
            _ = _dataStore.SaveAsync();
        return null;
    }

    internal bool NeedsResume(Chat chat) =>
        chat is { IsPaused: false, IsRunning: false, IsSessionActive: false }
        && (chat is { UnfinishedTurn: not UnfinishedChatTurn.None, RuntimeSessionId.Length: > 0 }
            || chat.PendingInputId is not null || ChatQueue.Next(chat) is not null)
        && !_surfaces.Any(surface => surface.IsChatRuntimeActive(chat.Id));

    public void ApplyToSurfaces(Action<ChatViewModel> action)
    {
        foreach (var surface in _surfaces.ToArray())
            action(surface);
    }

    /// <summary>
    /// Moves a chat to another project, as Move to Project does. A family shares its project
    /// (<see cref="KeepFamilyTogether"/>), so a parent takes its sub-chats along and a sub-chat moved on its
    /// own leaves its parent for the top level. False, moving nothing, while a send is reserved for any chat
    /// that would move.
    /// </summary>
    internal bool TryMoveChatToProject(Chat chat, Guid? projectId) =>
        TryMoveChatToProject(chat, projectId, _dataStore.GetSubChats(chat.Id), _dataStore.FindChat(chat.ParentChatId));

    internal bool TryMoveChatToProject(Chat chat, Guid? projectId, IEnumerable<Chat> children, Chat? parent)
    {
        if (!CanMoveChatToProject(chat, projectId, children))
            return false;

        TryApplyProject(chat, projectId);
        KeepFamilyTogether(chat, children, parent);
        return true;
    }

    internal bool CanMoveChatToProject(Chat chat, Guid? projectId, IEnumerable<Chat>? children = null) =>
        !(children ?? _dataStore.GetSubChats(chat.Id)).Prepend(chat)
            .Any(member => member.ProjectId != projectId && IsSendReserved(member));

    /// <summary>
    /// After <paramref name="chat"/> moved to another project (here, from its composer or from a phone): its
    /// sub-chats follow it, and a sub-chat no longer in its parent's project leaves its parent for the top level.
    /// </summary>
    internal void KeepFamilyTogether(Chat chat) =>
        KeepFamilyTogether(chat, _dataStore.GetSubChats(chat.Id), _dataStore.FindChat(chat.ParentChatId));

    private void KeepFamilyTogether(Chat chat, IEnumerable<Chat> children, Chat? parent)
    {
        if (chat.ParentChatId is not null)
        {
            if (parent is null || parent.ProjectId != chat.ProjectId)
                DetachSubChat(chat);
            return;
        }

        foreach (var subChat in children)
        {
            // A send reserved for a sub-chat keeps it where it is (only a move made in place, as the composer's,
            // can meet one), so it leaves the family instead.
            if (!TryApplyProject(subChat, chat.ProjectId))
                DetachSubChat(subChat);
        }
    }

    /// <summary>Takes a sub-chat out of its family to the top level; where it shows, its "Sub-chat of" link goes.</summary>
    internal void DetachSubChat(Chat chat)
    {
        if (chat.ParentChatId is null)
            return;

        Strategies.Leave(chat);
        chat.ParentChatId = null;
        _dataStore.MarkChatChanged(chat);
        ApplyToSurfaces(surface =>
        {
            if (surface.CurrentChat?.Id == chat.Id)
                surface.RefreshChatOrigin();
        });
    }

    private bool TryApplyProject(Chat chat, Guid? projectId)
    {
        if (chat.ProjectId == projectId)
            return true;
        if (IsSendReserved(chat))
            return false;

        chat.ProjectId = projectId;
        _dataStore.MarkChatChanged(chat);
        // Refresh before saving so the project and any session changes are saved together.
        ApplyToSurfaces(surface =>
        {
            if (surface.CurrentChat?.Id == chat.Id)
                surface.OnCurrentChatProjectChangedExternally();
            else
                surface.OnBackgroundChatProjectChanged(chat);
        });
        return true;
    }

    internal bool IsStarting(Chat chat) => _sessionsByChatId.TryGetValue(chat.Id, out var owner)
        && (owner.IsResumePending || owner.IsExternalSendReserved(chat.Id));

    private bool IsSendReserved(Chat chat) => _surfaces.Any(surface => surface.IsExternalSendReserved(chat.Id));

    public void RefreshCapabilitiesAfterConnectionChange()
    {
        if (_isDisposed)
            return;

        _capabilityCatalog.Reset();
        ApplyToSurfaces(static surface => surface.RefreshCapabilities());
    }

    public void ApplyPersonalSkillDirectoriesChange()
    {
        if (_isDisposed)
            return;

        _capabilityCatalog.Reset();
        ApplyToSurfaces(static surface =>
        {
            surface.InvalidateSystemPromptSession();
            surface.RefreshCapabilities();
        });
    }

    public void ApplyMcpConfigurationChange()
    {
        McpProxyRuntime.Shared.RetireUserRegistrationsExcept(_dataStore.Data.McpServers
            .Where(server => server.IsEnabled
                             && !string.Equals(server.ServerType, "remote", StringComparison.OrdinalIgnoreCase))
            .Select(server => server.Id));
        ApplyToSurfaces(surface =>
        {
            surface.InvalidateMcpSession();
            surface.PopulateDefaultMcps();
            surface.RefreshComposerCatalogs();
        });
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        _idleSessionTimer.Stop();
        _idleSessionTimer.Tick -= OnIdleSessionTimer;
        if (_copilotService is not null)
        {
            _copilotService.Reconnected -= OnCopilotReconnected;
            _copilotService.PluginsChanged -= OnPluginsChanged;
        }
        ProgrammaticAccess.Dispose();
        if (_ownsCapabilityCatalog)
            _capabilityCatalog.Dispose();
        foreach (var surface in _surfaces.ToArray())
            UntrackSurface(surface, dispose: true);
        _pendingMessageReleases.Clear();
        lock (_mcpProxyReleaseGate)
            _mcpProxyReleaseTasks.Clear();
        Strategies.Dispose();
        _orchestrationService.Dispose();
        _acquireChatLock.Dispose();
    }

    public static void SetDraftProjectContext(ChatViewModel surface, Guid? projectId)
    {
        if (projectId.HasValue)
            surface.SetProjectId(projectId.Value);
        else
            surface.ClearProjectId();
    }

    private ChatViewModel CreateTrackedSurface(Action<ChatViewModel>? configure = null)
    {
        var surface = new ChatViewModel(
            new VoiceInputService(),
            _dataStore,
            _copilotService,
            _globalSearchService,
            _secureKeyStore,
            _byokRateLimiter,
            _chatEvents,
            _capabilityCatalog,
            _agentRuntimes)
        {
            SendWithEnter = _dataStore.Data.Settings.SendWithEnter,
            OrchestrationService = OrchestrationService,
            Strategies = Strategies,
            SettingsWindows = SettingsWindows,
            GetBackgroundJobService = () => BackgroundJobs
        };
        // Seed the model catalog from an already-populated surface. Surfaces acquired without a
        // MainViewModel configure callback — notably background orchestration executors resolved by
        // ChatOrchestrationService and background-job runners — would otherwise start with an empty
        // catalog. ModelSelectionHelper.NormalizeEffort() then returns null for every model, so an
        // explicit per-send reasoning-effort override (manage_chats) is silently dropped even though
        // the model is preserved. Copying the catalog keeps effort normalization working everywhere.
        var catalogSource = _surfaces.FirstOrDefault(existing => existing.AvailableModels.Count > 0);
        if (catalogSource is not null)
            surface.CopyModelCatalogFrom(catalogSource);
        configure?.Invoke(surface);
        TrackSurface(surface);
        return surface;
    }

    private void OnCopilotReconnected() => _capabilityCatalog.Reset();

    /// <summary>
    /// A plugin was added, updated or removed: rediscover what the runtime offers, and rebuild each
    /// chat's session configuration before its next message so the plugin's parts load (or stop
    /// loading) without disturbing a turn already running.
    /// </summary>
    private void OnPluginsChanged()
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            ApplyPluginsChange();
        else
            Avalonia.Threading.Dispatcher.UIThread.Post(ApplyPluginsChange);
    }

    private void ApplyPluginsChange()
    {
        if (_isDisposed)
            return;

        _capabilityCatalog.Reset();
        ApplyToSurfaces(static surface =>
        {
            surface.InvalidateMcpSession();
            surface.RefreshCapabilities();
        });
    }

    private void TrackSurface(ChatViewModel surface)
    {
        if (!_surfaces.Add(surface))
            return;

        _hostCounts.TryAdd(surface, 0);
        _registry.Attach(surface);
        surface.PropertyChanged += OnSurfacePropertyChanged;
        surface.FeatureManagementStateChanged += OnSurfaceFeatureManagementStateChanged;
        surface.FeatureCatalogChanged += OnSurfaceFeatureCatalogChanged;
        surface.ApprovalsRemembered += OnSurfaceApprovalsRemembered;
        surface.McpProxyReleaseStarted += OnMcpProxyReleaseStarted;
        surface.ChatProjectChanged += KeepFamilyTogether;
        if (surface.CurrentChat is { } chat)
            RegisterChatOwner(surface, chat.Id);
    }

    private void UntrackSurface(ChatViewModel surface, bool dispose, bool releaseMessages = false)
    {
        if (!_surfaces.Remove(surface))
            return;
        var chat = surface.CurrentChat;
        surface.PropertyChanged -= OnSurfacePropertyChanged;
        surface.FeatureManagementStateChanged -= OnSurfaceFeatureManagementStateChanged;
        surface.FeatureCatalogChanged -= OnSurfaceFeatureCatalogChanged;
        surface.ApprovalsRemembered -= OnSurfaceApprovalsRemembered;
        surface.ChatProjectChanged -= KeepFamilyTogether;
        _registry.Detach(surface);
        _hostCounts.Remove(surface);
        RemoveFromIdleCache(surface);
        RemoveChatOwner(surface);

        if (dispose)
            surface.Dispose();
        surface.McpProxyReleaseStarted -= OnMcpProxyReleaseStarted;

        if (releaseMessages && chat is not null)
        {
            var release = new object();
            _pendingMessageReleases[chat.Id] = release;
            _evictedMessagesRelease = PersistAndUnloadEvictedMessagesAsync(chat, release, _evictedMessagesRelease);
        }
    }

    private async Task PersistAndUnloadEvictedMessagesAsync(Chat chat, object release, Task previousRelease)
    {
        try
        {
            // Navigation can outrun disk writes. Clone only one evicted history at a time.
            try
            {
                await previousRelease;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The previous chat's failure was reported there; it must not stop this one.
            }

            if (!CanUnloadEvictedMessages(chat, release)
                || !_dataStore.Data.Settings.AutoSaveChats
                || chat.Messages.Count == 0
                || !_dataStore.PersistsTranscripts)
                return;

            var messageCount = chat.Messages.Count;
            await _dataStore.SaveChatAsync(chat);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Reopening invalidates this attempt even if the new owner has already left again.
                if (!CanUnloadEvictedMessages(chat, release)
                    || !_dataStore.Data.Settings.AutoSaveChats
                    || chat.Messages.Count != messageCount)
                    return;

                // The store keeps anything changed since the save.
                _dataStore.TryReleaseChatMessages(chat);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                       or Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
        {
            Trace.TraceWarning("[Chat] Could not persist evicted chat {0}; keeping its messages in memory: {1}", chat.Id, ex);
        }
        finally
        {
            if (ReferenceEquals(_pendingMessageReleases.GetValueOrDefault(chat.Id), release))
                _pendingMessageReleases.Remove(chat.Id);
        }
    }

    private bool CanUnloadEvictedMessages(Chat chat, object release)
        => !_isDisposed
           && ReferenceEquals(_pendingMessageReleases.GetValueOrDefault(chat.Id), release)
           && _dataStore.Data.Chats.Contains(chat)
           && !_sessionsByChatId.ContainsKey(chat.Id)
           && !_surfaces.Any(surface => surface.CurrentChat?.Id == chat.Id || surface.OwnsLiveChat(chat.Id));

    private void OnSurfaceFeatureManagementStateChanged() => SurfaceFeatureManagementStateChanged?.Invoke();

    private void OnSurfaceApprovalsRemembered() => SurfaceApprovalsRemembered?.Invoke();

    private void OnMcpProxyReleaseStarted(Guid chatId, Task releaseTask)
    {
        Task barrierTask;
        lock (_mcpProxyReleaseGate)
        {
            barrierTask = _mcpProxyReleaseTasks.TryGetValue(chatId, out var pendingTask)
                ? Task.WhenAll(pendingTask, releaseTask)
                : releaseTask;
            _mcpProxyReleaseTasks[chatId] = barrierTask;
        }

        _ = barrierTask.ContinueWith(
            completedTask =>
            {
                if (!completedTask.IsCompletedSuccessfully)
                    return;

                lock (_mcpProxyReleaseGate)
                {
                    if (_mcpProxyReleaseTasks.TryGetValue(chatId, out var trackedTask)
                        && ReferenceEquals(trackedTask, barrierTask))
                    {
                        _mcpProxyReleaseTasks.Remove(chatId);
                    }
                }
            },
            TaskScheduler.Default);
    }

    private void OnSurfaceFeatureCatalogChanged(ChatViewModel source, FeatureChangeResult result)
    {
        foreach (var surface in _surfaces.ToArray())
        {
            if (!ReferenceEquals(surface, source))
                surface.RefreshFeatureCatalogState(result);
        }
    }

    private void OnSurfacePropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is not ChatViewModel surface)
            return;

        if (args.PropertyName == nameof(ChatViewModel.CurrentChat))
        {
            RemoveChatOwner(surface);
            if (surface.CurrentChat is { } chat)
            {
                RegisterChatOwner(surface, chat.Id);
                SurfaceChatChanged?.Invoke(chat);
            }
        }

        if (args.PropertyName == nameof(ChatViewModel.IsSessionActive))
        {
            // Session completion is published inside SDK cleanup; never evict the owner reentrantly.
            Dispatcher.UIThread.Post(() => CacheOrReleaseIfIdleAndUnhosted(surface));
            return;
        }

        if (args.PropertyName is nameof(ChatViewModel.CurrentChat)
            or nameof(ChatViewModel.IsBusy)
            or nameof(ChatViewModel.IsStreaming))
            CacheOrReleaseIfIdleAndUnhosted(surface);
    }

    private void RegisterChatOwner(ChatViewModel surface, Guid chatId)
    {
        if (_sessionsByChatId.TryGetValue(chatId, out var existing)
            && !ReferenceEquals(existing, surface)
            && _hostCounts.GetValueOrDefault(existing) == 0
            && !existing.OwnsAnyLiveChat())
        {
            UntrackSurface(existing, dispose: true);
        }

        _sessionsByChatId[chatId] = surface;
    }

    private void RemoveChatOwner(ChatViewModel surface)
    {
        foreach (var chatId in _sessionsByChatId
                     .Where(pair => ReferenceEquals(pair.Value, surface))
                     .Select(pair => pair.Key)
                     .ToList())
            _sessionsByChatId.Remove(chatId);
    }

    private void CacheOrReleaseIfIdleAndUnhosted(ChatViewModel surface)
    {
        if (_isDisposed
            || !_surfaces.Contains(surface))
            return;

        if (_hostCounts.GetValueOrDefault(surface) > 0 || surface.OwnsAnyLiveChat())
        {
            RemoveFromIdleCache(surface);
            return;
        }

        if (CanCacheIdleSurface(surface))
        {
            AddToIdleCache(surface);
            TrimIdleCache();
            TrimWarmIdleSessions();
            ReleaseDeepIdleHistory();
            return;
        }

        UntrackSurface(surface, dispose: true, releaseMessages: true);
    }

    private bool CanCacheIdleSurface(ChatViewModel surface)
        => _maxIdleCachedSurfaces > 0 && surface.CurrentChat is not null;

    private void AddToIdleCache(ChatViewModel surface)
    {
        RemoveFromIdleCache(surface);
        _idleSurfacesLru.AddLast(surface);
    }

    private void RemoveFromIdleCache(ChatViewModel surface)
    {
        var node = _idleSurfacesLru.Find(surface);
        if (node is not null)
            _idleSurfacesLru.Remove(node);
    }

    private void TrimIdleCache()
    {
        while (_idleSurfacesLru.Count > _maxIdleCachedSurfaces)
        {
            var surface = _idleSurfacesLru.First!.Value;
            _idleSurfacesLru.RemoveFirst();

            if (!_surfaces.Contains(surface)
                || _hostCounts.GetValueOrDefault(surface) > 0
                || surface.OwnsAnyLiveChat())
            {
                continue;
            }

            UntrackSurface(surface, dispose: true, releaseMessages: true);
        }
    }

    private void TrimWarmIdleSessions()
    {
        var warmSurfaces = _idleSurfacesLru
            .Where(surface =>
                _surfaces.Contains(surface)
                && _hostCounts.GetValueOrDefault(surface) == 0
                && !surface.OwnsAnyLiveChat()
                && surface.HasLiveRuntimeForCurrentChat())
            .ToList();
        var excessWarmSessions = warmSurfaces.Count - _maxWarmIdleSessions;
        if (excessWarmSessions <= 0)
            return;

        // The LRU enumeration is oldest-first. Cold surfaces do not consume the warm budget and
        // therefore cannot displace the only live idle session.
        foreach (var surface in warmSurfaces.Take(excessWarmSessions))
            surface.ReleaseIdleCachedChatRuntime();
    }

    private void ReleaseDeepIdleHistory()
    {
        var count = _idleSurfacesLru.Count - MaxHydratedIdleSurfaces;
        for (var node = _idleSurfacesLru.First; count > 0 && node is not null; node = node.Next, count--)
            node.Value.ReleaseIdleHistory();
    }

    private void ThrowIfDisposed()
    {
        if (_isDisposed)
            throw new ObjectDisposedException(nameof(ChatSessionStore));
    }
}
