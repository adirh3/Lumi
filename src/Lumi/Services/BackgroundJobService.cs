using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services.Sources;
using Lumi.ViewModels;

namespace Lumi.Services;

internal sealed class BackgroundJobDeliveryInvalidatedException : Exception
{
}

public sealed class BackgroundJobService : IDisposable
{
    /// <summary>How a time job's wake begins; a job wake in the transcript reads it as a scheduled run.</summary>
    internal const string ScheduledRunContextPrefix = Lumi.UI.JobWakeWords.ScheduledPrefix;

    /// <summary>How a chat-event job run from the Jobs page begins its wake.</summary>
    internal const string ManualChatEventRunContextPrefix = Lumi.UI.JobWakeWords.RunManuallyPrefix;

    private static readonly TimeSpan MaxWallClockWaitSlice = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SchedulerRetryDelay = TimeSpan.FromSeconds(15);
    private static readonly Encoding ScriptEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    // Windows PowerShell reads a script without a byte order mark in the ANSI code page.
    private static readonly Encoding PowerShellScriptEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    private readonly DataStore _dataStore;
    private readonly ChatSurfaceRegistry _chatSurfaceRegistry;
    private readonly bool _ownsChatSurfaceRegistry;
    private readonly ChatViewModel? _fallbackChatViewModel;
    private readonly ChatSessionStore? _chatSessionStore;
    private readonly ChatEventHub _chatEvents;
    private readonly Func<BackgroundJob, string, CancellationToken, Task>? _invokeChatOverride;
    private readonly Func<Guid, bool>? _isChatBusyOverride;
    private readonly BrowserTriggerRunner _browserTriggerRunner = new();
    private SourceEngine? _sources;
    /// <summary>The sources every chat, job and window share.</summary>
    internal SourceEngine Sources
    {
        get => _sources ??= new(new(_dataStore), new SourceBrowser(_browserTriggerRunner));
        init => _sources = value;
    }

    private readonly CancellationTokenSource _disposeCts = new();
    private readonly SemaphoreSlim _scanLock = new(1, 1);
    private readonly object _chatInvocationLocksSync = new();
    private readonly Dictionary<Guid, SemaphoreSlim> _chatInvocationLocks = [];
    private readonly object _chatEventQueuesSync = new();
    private readonly Dictionary<Guid, Queue<ChatEventDelivery>> _chatEventQueues = [];
    private readonly HashSet<Guid> _activeChatEventQueueTargets = [];
    private readonly object _rescheduleSync = new();
    private CancellationTokenSource _rescheduleCts = new();
    private Task? _runnerTask;
    // Detect reschedules raised before the scheduler has attached its next wait token.
    private long _rescheduleVersion;
    private int _started;
    private int _stopping;

    public event Action? JobsChanged;

    public BackgroundJobService(DataStore dataStore, ChatViewModel chatViewModel)
        : this(dataStore, CreateSingleSurfaceRegistry(chatViewModel), chatViewModel)
    {
        _ownsChatSurfaceRegistry = true;
    }

    public BackgroundJobService(
        DataStore dataStore,
        ChatSurfaceRegistry chatSurfaceRegistry,
        ChatSessionStore chatSessionStore)
    {
        _dataStore = dataStore;
        _chatSurfaceRegistry = chatSurfaceRegistry;
        _chatSessionStore = chatSessionStore;
        _chatEvents = chatSessionStore.ChatEvents;
        _chatEvents.EventPublished += OnChatEventPublished;
    }

    public BackgroundJobService(
        DataStore dataStore,
        ChatSurfaceRegistry chatSurfaceRegistry,
        ChatViewModel fallbackChatViewModel)
    {
        _dataStore = dataStore;
        _chatSurfaceRegistry = chatSurfaceRegistry;
        _fallbackChatViewModel = fallbackChatViewModel;
        _chatEvents = fallbackChatViewModel.ChatEvents;
        _chatEvents.EventPublished += OnChatEventPublished;
    }

    internal BackgroundJobService(
        DataStore dataStore,
        ChatEventHub chatEvents,
        Func<BackgroundJob, string, CancellationToken, Task> invokeChatOverride,
        Func<Guid, bool>? isChatBusyOverride = null,
        BrowserTriggerRunner? browserTriggerRunner = null)
    {
        _dataStore = dataStore;
        _chatSurfaceRegistry = new ChatSurfaceRegistry();
        _ownsChatSurfaceRegistry = true;
        _chatEvents = chatEvents;
        _invokeChatOverride = invokeChatOverride;
        _isChatBusyOverride = isChatBusyOverride;
        if (browserTriggerRunner is not null)
            _browserTriggerRunner = browserTriggerRunner;
        _chatEvents.EventPublished += OnChatEventPublished;
    }

    private static ChatSurfaceRegistry CreateSingleSurfaceRegistry(ChatViewModel chatViewModel)
    {
        ArgumentNullException.ThrowIfNull(chatViewModel);
        var registry = new ChatSurfaceRegistry();
        registry.Attach(chatViewModel);
        return registry;
    }

    private ChatViewModel ResolveChatExecutor(Guid chatId)
    {
        if (_chatSurfaceRegistry.TryGetLiveOwner(chatId, out var liveSurface))
            return liveSurface;

        if (_chatSurfaceRegistry.TryGetOwner(chatId, out var visibleSurface))
            return visibleSurface;

        if (_fallbackChatViewModel is not null)
            return _fallbackChatViewModel;

        throw new InvalidOperationException($"No chat executor is available for chat {chatId}.");
    }

    private async Task<(ChatViewModel Executor, bool ReleaseWhenDone)> ResolveChatExecutorForInvocationAsync(Guid chatId)
    {
        if (_chatSurfaceRegistry.TryGetLiveOwner(chatId, out var liveSurface))
        {
            _chatSessionStore?.Retain(liveSurface);
            return (liveSurface, _chatSessionStore is not null);
        }

        if (_chatSurfaceRegistry.TryGetOwner(chatId, out var visibleSurface))
        {
            if (_chatSessionStore is not null)
            {
                _chatSessionStore.Retain(visibleSurface);
                return (visibleSurface, true);
            }

            return (visibleSurface, false);
        }

        if (_chatSessionStore is not null)
        {
            var chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId)
                ?? throw new InvalidOperationException($"Background job chat not found: {chatId}");
            return (await _chatSessionStore.AcquireChatAsync(chat), true);
        }

        if (_fallbackChatViewModel is not null)
            return (_fallbackChatViewModel, false);

        throw new InvalidOperationException($"No chat executor is available for chat {chatId}.");
    }

    internal ChatViewModel ResolveChatExecutorForTest(Guid chatId) => ResolveChatExecutor(chatId);

    private bool IsChatBusy(Guid chatId, bool chatUpdate)
    {
        var owner = _chatSurfaceRegistry.TryGetLiveOwner(chatId, out var live) ? live
            : _chatSurfaceRegistry.TryGetOwner(chatId, out var visible) ? visible : _fallbackChatViewModel;
        if (owner?.IsChatBusyForSend(chatId) == true)
            return true;

        // A subscription must stay here, where it can still be withdrawn, until the inbox can take it.
        if (!chatUpdate || _dataStore.FindChat(chatId) is not { } chat)
            return false;
        return owner is not null
            ? owner.CanQueueChatUpdate(chat)
            : ChatStrategies.HasBackgroundInbox(_dataStore, chat) && (chat.IsPaused || _chatSessionStore?.NeedsResume(chat) == true);
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
            return;

#if DEBUG
        // The automatic scheduler is intentionally disabled in Debug builds. When Lumi is
        // debugged from multiple git worktrees, every open debug window would otherwise fire
        // each scheduled job, running it many times over. Manual "Run now" (RunDueJobsNowAsync)
        // still works for testing jobs while debugging, and --run-background-jobs turns the
        // scheduler on for one window whose profile's own jobs are paused.
        if (!Program.RunBackgroundJobs)
            return;
#endif
        _runnerTask = Task.Run(RunAsync);
    }

    public async Task RunDueJobsNowAsync(CancellationToken cancellationToken = default)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        try
        {
            await RunDueJobsAsync(linkedCts.Token);
        }

        finally
        {
            Reschedule();
        }
    }

    internal async Task<BrowserScriptResult> TestBrowserJobAsync(BackgroundJob job, CancellationToken ct)
    {
        BrowserScriptProbe probe;
        long configurationVersion;
        lock (job.SyncRoot)
        {
            if (!job.IsBrowserScriptTriggered)
                throw new InvalidOperationException("Only browser script jobs can be tested without waking the chat.");
            if (BrowserScriptProbe.ValidationKey(job.BrowserUrl, job.ScriptContent) is { } error)
                throw new InvalidOperationException(Loc.GetEnglish(error));
            probe = new BrowserScriptProbe(job.BrowserUrl, job.BrowserReadySelector?.Trim() ?? "",
                Math.Clamp(job.BrowserTimeoutSeconds, 5, 60), job.ScriptContent);
            configurationVersion = job.ConfigurationVersion;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, ct);
        bool IsCurrent() => job.ConfigurationVersion == configurationVersion
            && _dataStore.SnapshotBackgroundJobs().Contains(job);
        var state = DataStore.ReadBrowserJobState(job.Id, probe.Url);
        var result = await _browserTriggerRunner.RunAsync(probe, state, IsCurrent, linked.Token);
        if (!IsCurrent())
            throw new BackgroundJobDeliveryInvalidatedException();
        return result;
    }

    private Task EnqueueChatEventDelivery(ChatEventDelivery delivery)
    {
        var startDrain = false;
        lock (_chatEventQueuesSync)
        {
            if (IsStopping)
            {
                delivery.Completion.TrySetCanceled();
                return delivery.Completion.Task;
            }

            if (!_chatEventQueues.TryGetValue(delivery.TargetChatId, out var queue))
            {
                queue = new Queue<ChatEventDelivery>();
                _chatEventQueues[delivery.TargetChatId] = queue;
            }

            queue.Enqueue(delivery);
            startDrain = _activeChatEventQueueTargets.Add(delivery.TargetChatId);
        }

        if (startDrain)
            _ = Task.Run(() => DrainChatEventQueueAsync(delivery.TargetChatId), CancellationToken.None);

        return delivery.Completion.Task;
    }

    private async Task DrainChatEventQueueAsync(Guid targetChatId)
    {
        while (true)
        {
            ChatEventDelivery? delivery;
            lock (_chatEventQueuesSync)
            {
                if (!_chatEventQueues.TryGetValue(targetChatId, out var queue)
                    || queue.Count == 0)
                {
                    _chatEventQueues.Remove(targetChatId);
                    _activeChatEventQueueTargets.Remove(targetChatId);
                    return;
                }

                delivery = queue.Dequeue();
            }

            try
            {
                await ExecuteChatEventDeliveryAsync(delivery, _disposeCts.Token);
                delivery.Completion.TrySetResult();
            }
            catch (OperationCanceledException) when (IsStopping)
            {
                delivery.Completion.TrySetCanceled();
            }
            catch (Exception ex)
            {
                delivery.Completion.TrySetException(ex);
            }
        }
    }

    public void Reschedule()
    {
        if (IsStopping)
            return;

        lock (_rescheduleSync)
        {
            if (IsStopping)
                return;

            var previous = _rescheduleCts;
            _rescheduleCts = new CancellationTokenSource();
            Interlocked.Increment(ref _rescheduleVersion);
            previous.Cancel();
            previous.Dispose();
        }
    }

    /// <summary>Broadcasts external job edits (e.g. chat-menu bulk pause/resume or chat deletion) to all windows.</summary>
    public void NotifyJobsChanged() => JobsChanged?.Invoke();

    private void OnChatEventPublished(ChatLifecycleEvent chatEvent)
        => _ = DispatchChatEventSafelyAsync(chatEvent);

    private async Task DispatchChatEventSafelyAsync(ChatLifecycleEvent chatEvent)
    {
        try
        {
            await DispatchChatEventAsync(chatEvent, _disposeCts.Token);
        }
        catch (OperationCanceledException) when (IsStopping)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError(
                $"[BackgroundJobs] Chat event dispatch failed for {chatEvent.ChatId}/{chatEvent.EventType}: {FlattenException(ex)}");
        }
    }

    internal async Task DispatchChatEventAsync(
        ChatLifecycleEvent chatEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatEvent);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linkedCts.Token;
        var deliveries = new List<Task>();
        var changed = false;

        await _scanLock.WaitAsync(ct);
        try
        {
            var jobs = _dataStore.SnapshotBackgroundJobs();
            foreach (var job in jobs)
            {
                ct.ThrowIfCancellationRequested();
                ChatEventDelivery? delivery = null;
                lock (job.SyncRoot)
                {
                    BackgroundJobSchedule.Normalize(job);
                    if (job.TriggerType != BackgroundJobTriggerTypes.ChatEvent
                        || !job.IsEnabled
                        || job.SourceChatId != chatEvent.ChatId
                        || !ChatLifecycleEventTypes.Matches(job.ChatEventTypes, chatEvent.EventType))
                    {
                        continue;
                    }

                    if (!JobHasValidChat(job))
                    {
                        job.IsEnabled = false;
                        job.NextRunAt = null;
                        job.LastRunStatus = BackgroundJobRunStatuses.Failed;
                        job.LastRunSummary = Loc.Jobs_LinkedChatsUnavailable;
                        job.UpdatedAt = DateTimeOffset.Now;
                        changed = true;
                        continue;
                    }

                    if (BackgroundJobSchedule.WouldCreateChatEventCycle(
                            jobs.Where(candidate => candidate.IsEnabled),
                            chatEvent.ChatId,
                            job.ChatId,
                            excludedJobId: job.Id))
                    {
                        job.IsEnabled = false;
                        job.NextRunAt = null;
                        job.LastRunStatus = BackgroundJobRunStatuses.Failed;
                        job.LastRunSummary = Loc.Jobs_EventCyclePaused;
                        job.UpdatedAt = DateTimeOffset.Now;
                        changed = true;
                        continue;
                    }

                    delivery = CreateChatEventDelivery(job, chatEvent);
                }

                if (delivery is not null)
                    deliveries.Add(EnqueueChatEventDelivery(delivery));
            }
        }
        finally
        {
            _scanLock.Release();
        }

        if (changed)
            await SaveAndNotifyAsync(ct);

        if (deliveries.Count > 0)
            await Task.WhenAll(deliveries);
    }

    private static ChatEventDelivery CreateChatEventDelivery(
        BackgroundJob job,
        ChatLifecycleEvent sourceEvent)
    {
        return new ChatEventDelivery(
            job,
            job.ConfigurationVersion,
            job.ChatId,
            SnapshotInvocationJob(job, sourceEvent.ChatId),
            sourceEvent,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    private static BackgroundJob SnapshotInvocationJob(BackgroundJob job, Guid? sourceChatId = null) => new()
    {
        Id = job.Id,
        ChatId = job.ChatId,
        SourceChatId = sourceChatId,
        Name = job.Name,
        Description = job.Description,
        Prompt = job.Prompt,
        TriggerType = job.TriggerType,
        IsEnabled = job.IsEnabled,
        IsTemporary = job.IsTemporary,
        NoChangeBehavior = job.NoChangeBehavior,
        LastReportedStatus = job.LastReportedStatus
    };

    private async Task ExecuteChatEventDeliveryAsync(
        ChatEventDelivery delivery,
        CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsChatEventDeliveryStillRunnable(delivery))
                return;

            var startedAt = default(DateTimeOffset);
            lock (delivery.Job.SyncRoot)
            {
                if (!IsChatEventDeliveryConfigurationCurrent(delivery))
                    return;

                if (!delivery.Job.IsRunning)
                {
                    startedAt = DateTimeOffset.Now;
                    StartJobRun(delivery.Job, startedAt);
                }
            }

            if (startedAt != default)
            {
                await ExecuteJobAsync(
                    delivery.Job,
                    startedAt,
                    ct,
                    BuildChatEventTriggerContext(delivery.SourceEvent),
                    delivery);
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        }
    }

    private async Task RunAsync()
    {
        while (!_disposeCts.IsCancellationRequested)
        {
            try
            {
                var rescheduleVersion = Volatile.Read(ref _rescheduleVersion);
                var nextRunAt = await RunDueJobsAsync(_disposeCts.Token);
                await WaitForNextScheduleAsync(nextRunAt, rescheduleVersion, _disposeCts.Token);
            }
            catch (OperationCanceledException) when (IsStopping)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                // Jobs changed; loop immediately to recompute the next precise wake-up.
            }
            catch (Exception ex)
            {
                Trace.TraceError($"[BackgroundJobs] Scheduler scan failed: {FlattenException(ex)}");
                try
                {
                    await Task.Delay(SchedulerRetryDelay, _disposeCts.Token);
                }
                catch (OperationCanceledException) when (IsStopping)
                {
                    return;
                }
            }
        }
    }

    private async Task<DateTimeOffset?> RunDueJobsAsync(CancellationToken ct)
    {
        await _scanLock.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.Now;
            var changed = false;
            DateTimeOffset? nextRunAt = null;

            foreach (var job in _dataStore.SnapshotBackgroundJobs())
            {
                ct.ThrowIfCancellationRequested();
                string triggerType;
                BrowserJobRun? browserRun = null;
                lock (job.SyncRoot)
                {
                    BackgroundJobSchedule.Normalize(job);

                    if (!JobHasValidChat(job))
                    {
                        var unavailableChatSummary = Loc.Jobs_LinkedChatsUnavailable;
                        // Saving also wakes the scheduler, so only persist a real state transition.
                        if (!job.IsEnabled
                            && job.NextRunAt is null
                            && job.LastRunStatus == BackgroundJobRunStatuses.Failed
                            && job.LastRunSummary == unavailableChatSummary)
                        {
                            continue;
                        }

                        job.IsEnabled = false;
                        job.NextRunAt = null;
                        job.LastRunStatus = BackgroundJobRunStatuses.Failed;
                        job.LastRunSummary = unavailableChatSummary;
                        job.UpdatedAt = now;
                        changed = true;
                        continue;
                    }

                    if (TryRearmInterruptedRun(job, now))
                        changed = true;

                    if (!job.IsEnabled || job.IsRunning)
                        continue;

                    var previousNextRun = job.NextRunAt;
                    var nextRun = BackgroundJobSchedule.EnsureNextRun(job, now);
                    if (previousNextRun != job.NextRunAt)
                        changed = true;

                    if (nextRun is null)
                        continue;

                    if (nextRun > now)
                    {
                        nextRunAt = Earlier(nextRunAt, nextRun.Value);
                        continue;
                    }

                    StartJobRun(job, now);
                    triggerType = job.TriggerType;
                    if (job.ChecksWebsite)
                    {
                        browserRun = new BrowserJobRun(
                            job.ConfigurationVersion,
                            SnapshotInvocationJob(job),
                            new BrowserScriptProbe(job.BrowserUrl, job.BrowserReadySelector, job.BrowserTimeoutSeconds, job.ScriptContent),
                            job.IsSourceTriggered ? job.Watch : null);
                    }
                    changed = true;
                }

                _ = QueueJobExecution(job, now, triggerType, browserRun);
            }

            if (changed)
                await SaveAndNotifyAsync(ct);

            return nextRunAt;
        }
        finally
        {
            _scanLock.Release();
        }
    }

    internal static TimeSpan? GetSchedulerDelay(DateTimeOffset? nextRunAt, DateTimeOffset now)
    {
        if (nextRunAt is null)
            return null;

        if (nextRunAt.Value <= now)
            return TimeSpan.Zero;

        var delay = nextRunAt.Value - now;
        return delay > MaxWallClockWaitSlice ? MaxWallClockWaitSlice : delay;
    }

    private async Task WaitForNextScheduleAsync(
        DateTimeOffset? nextRunAt,
        long observedRescheduleVersion,
        CancellationToken disposeToken)
    {
        while (true)
        {
            if (Volatile.Read(ref _rescheduleVersion) != observedRescheduleVersion)
                return;

            var delay = GetSchedulerDelay(nextRunAt, DateTimeOffset.Now);
            if (delay == TimeSpan.Zero)
                return;

            // .NET timers measure awake time, so long delays pause while a laptop sleeps.
            // Rechecking the wall clock in short slices catches overdue jobs promptly after resume.
            using var waitCts = CreateSchedulerWaitToken(disposeToken);
            if (Volatile.Read(ref _rescheduleVersion) != observedRescheduleVersion)
                return;
            await Task.Delay(delay ?? Timeout.InfiniteTimeSpan, waitCts.Token);
        }
    }

    private CancellationTokenSource CreateSchedulerWaitToken(CancellationToken disposeToken)
    {
        lock (_rescheduleSync)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(disposeToken, _rescheduleCts.Token);
        }
    }

    private static DateTimeOffset Earlier(DateTimeOffset? current, DateTimeOffset candidate)
        => current is null || candidate < current.Value ? candidate : current.Value;

    private bool JobHasValidChat(BackgroundJob job)
    {
        if (!_dataStore.Data.Chats.Any(chat => chat.Id == job.ChatId))
            return false;

        return job.TriggerType != BackgroundJobTriggerTypes.ChatEvent
            || job.SourceChatId is { } sourceChatId
            && sourceChatId != job.ChatId
            && _dataStore.Data.Chats.Any(chat => chat.Id == sourceChatId);
    }

    private bool IsJobStillRunnable(BackgroundJob job, string triggerType, long? configurationVersion, Guid? targetChatId)
    {
        if (!_dataStore.SnapshotBackgroundJobs().Any(candidate => ReferenceEquals(candidate, job)))
            return false;

        lock (job.SyncRoot)
            return (configurationVersion is null || job.ConfigurationVersion == configurationVersion)
                && job.TriggerType == triggerType
                && (targetChatId is null || job.ChatId == targetChatId)
                && job.IsEnabled && JobHasValidChat(job)
                && !IsSleepingCompanion(job.ChatId);
    }

    // My Lumi turned off keeps its chat and its jobs, but nothing wakes it until it is turned on again.
    private bool IsSleepingCompanion(Guid chatId)
        => !_dataStore.Data.Settings.MyLumi.Enabled
           && _dataStore.Data.Settings.MyLumi.IsAsleep(_dataStore.Data.Chats.Find(chat => chat.Id == chatId));

    private bool IsChatEventDeliveryStillRunnable(ChatEventDelivery delivery)
    {
        if (!_dataStore.SnapshotBackgroundJobs().Any(candidate => ReferenceEquals(candidate, delivery.Job)))
            return false;

        lock (delivery.Job.SyncRoot)
            return IsChatEventDeliveryConfigurationCurrent(delivery) && !IsSleepingCompanion(delivery.TargetChatId);
    }

    private bool IsChatEventDeliveryConfigurationCurrent(ChatEventDelivery delivery)
    {
        var job = delivery.Job;
        return job.ConfigurationVersion == delivery.ConfigurationVersion
            && job.IsEnabled
            && JobHasValidChat(job)
            && BackgroundJobSchedule.NormalizeTriggerType(job.TriggerType) == BackgroundJobTriggerTypes.ChatEvent
            && job.ChatId == delivery.TargetChatId
            && job.SourceChatId == delivery.SourceEvent.ChatId
            && ChatLifecycleEventTypes.Matches(job.ChatEventTypes, delivery.SourceEvent.EventType);
    }

    internal static bool TryRearmInterruptedRun(BackgroundJob job, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(job);

        // IsRunning is runtime-only, so an active persisted status means the prior process
        // stopped before it could finish this run.
        if (!job.IsEnabled
            || job.IsRunning
            || job.LastRunStatus is not (BackgroundJobRunStatuses.Running
                or BackgroundJobRunStatuses.Watching
                or BackgroundJobRunStatuses.Waiting))
        {
            return false;
        }

        job.NextRunAt = now;
        job.UpdatedAt = now;
        return true;
    }

    private static void StartJobRun(BackgroundJob job, DateTimeOffset startedAt)
    {
        job.IsRunning = true;
        job.LastRunStartedAt = startedAt;
        job.LastRunStatus = job.TriggerType == BackgroundJobTriggerTypes.Script
            ? BackgroundJobRunStatuses.Watching
            : BackgroundJobRunStatuses.Running;
        job.LastRunSummary = job.TriggerType switch
        {
            BackgroundJobTriggerTypes.Script => Loc.Jobs_WaitingForScript,
            BackgroundJobTriggerTypes.BrowserScript or BackgroundJobTriggerTypes.Source => Loc.Get("Jobs_BrowserChecking"),
            BackgroundJobTriggerTypes.ChatEvent => Loc.Jobs_EventMatched,
            _ => Loc.Jobs_RunStarting
        };
        job.NextRunAt = null;
        job.LastScriptExitCode = null;
        if (job.IsScriptTriggered || job.ChecksWebsite)
            job.LastScriptOutput = "";
        job.UpdatedAt = startedAt;
    }

    private Task QueueJobExecution(
        BackgroundJob job,
        DateTimeOffset startedAt,
        string triggerType,
        BrowserJobRun? browserRun)
    {
        var disposeToken = _disposeCts.Token;
        return Task.Run(async () =>
        {
            try
            {
                await ExecuteJobAsync(job, startedAt, disposeToken, triggerType: triggerType, browserRun: browserRun);
            }
            catch (OperationCanceledException) when (IsStopping)
            {
            }
            catch (Exception ex)
            {
                Trace.TraceError(
                    $"[BackgroundJobs] Unhandled execution failure for '{job.Name}' ({job.Id}): {FlattenException(ex)}");
            }
        }, CancellationToken.None);
    }

    private async Task ExecuteJobAsync(
        BackgroundJob job,
        DateTimeOffset startedAt,
        CancellationToken ct,
        string? triggerContext = null,
        ChatEventDelivery? chatEventDelivery = null,
        string? triggerType = null,
        BrowserJobRun? browserRun = null)
    {
        triggerType ??= job.TriggerType;
        var configurationVersion = chatEventDelivery?.ConfigurationVersion ?? browserRun?.ConfigurationVersion;
        var capturedInvocation = chatEventDelivery?.InvocationJob ?? browserRun?.InvocationJob;
        bool StillRunnable(Guid? targetChatId = null) => chatEventDelivery is not null
            ? IsChatEventDeliveryStillRunnable(chatEventDelivery)
            : IsJobStillRunnable(job, triggerType, configurationVersion, targetChatId);
        void Complete(string status, string summary, bool pause = false) =>
            CompleteRun(job, status, summary, DateTimeOffset.Now, triggerType, configurationVersion, pause);
        void SkipChanged() => Complete(BackgroundJobRunStatuses.Skipped, Loc.Jobs_ChangedBeforeInvocation);

        try
        {
            if (chatEventDelivery is not null)
                await SaveAndNotifyAsync(ct);

            triggerContext ??= triggerType == BackgroundJobTriggerTypes.ChatEvent
                ? $"{ManualChatEventRunContextPrefix}{startedAt:yyyy-MM-dd HH:mm:ss zzz}."
                : $"{ScheduledRunContextPrefix}{startedAt:yyyy-MM-dd HH:mm:ss zzz}.";
            ScriptTriggerResult? scriptResult = null;
            BrowserScriptResult? browserResult = null;

            if (browserRun is not null)
            {
                if (!StillRunnable())
                    throw new BackgroundJobDeliveryInvalidatedException();
                if (browserRun.Watch is null && BrowserScriptProbe.ValidationKey(browserRun.Probe.Url, browserRun.Probe.Script) is { } error)
                {
                    Complete(BackgroundJobRunStatuses.Failed, Loc.Get(error), pause: !NativeBrowserLogic.IsBrowserScriptAvailable);
                    return;
                }

                var state = DataStore.ReadBrowserJobState(job.Id, browserRun.StateKey);
                var result = browserRun.Watch is { } watch
                    ? await new SourceWatcher(Sources).CheckAsync(watch, state, ct)
                    : await _browserTriggerRunner.RunAsync(browserRun.Probe, state, () => StillRunnable(), ct);
                lock (job.SyncRoot)
                {
                    if (!StillRunnable())
                        throw new BackgroundJobDeliveryInvalidatedException();
                    job.LastScriptOutput = Preview(result.Detail, 1200);
                    if (result.Outcome != BrowserScriptOutcome.Invoke && result.StateJson is { } update
                        && !_dataStore.TrySaveBrowserJobState(job, browserRun.StateKey, update))
                        throw new BackgroundJobDeliveryInvalidatedException();
                    if (result.Outcome == BrowserScriptOutcome.AuthRequired)
                    {
                        // A source job picks up by itself once its account is connected again.
                        var signInSummary = Loc.Get(browserRun.Watch is null ? "Jobs_BrowserAuthRequired" : "Sources_SignInNeeded");
                        if (result.Detail.Length > 0)
                            signInSummary += " " + Preview(result.Detail, 120);
                        Complete(BackgroundJobRunStatuses.AuthRequired, signInSummary, pause: browserRun.Watch is null);
                        return;
                    }
                    if (result.Outcome == BrowserScriptOutcome.Skip)
                    {
                        Complete(BackgroundJobRunStatuses.Skipped, result.Detail.Length > 0
                            ? Preview(result.Detail, 220) : Loc.Get("Jobs_BrowserUnchanged"));
                        return;
                    }
                }
                browserResult = result;
                triggerContext = result.WakeContext();
            }
            else if (triggerType == BackgroundJobTriggerTypes.Script)
            {
                scriptResult = await RunScriptTriggerAsync(job, startedAt, ct);
                lock (job.SyncRoot)
                {
                    job.LastScriptOutput = scriptResult.OutputPreview;
                    job.LastScriptExitCode = scriptResult.ExitCode;
                }

                if (!scriptResult.ShouldInvoke)
                {
                    Complete(BackgroundJobRunStatuses.Skipped, scriptResult.Summary);
                    return;
                }

                triggerContext = scriptResult.Context;
            }

            if (configurationVersion is not null && !StillRunnable())
            {
                SkipChanged();
                return;
            }

            var chatUpdate = chatEventDelivery?.InvocationJob.HasQuietDelivery == false;
            while (true)
            {
                Guid targetChatId;
                lock (job.SyncRoot)
                {
                    if (chatEventDelivery is null && !JobHasValidChat(job))
                        throw new InvalidOperationException(Loc.Jobs_LinkedChatDeleted);
                    targetChatId = capturedInvocation?.ChatId ?? job.ChatId;
                }

                bool CanDeliver() => StillRunnable(targetChatId);
                // An inbox waiting for Resume mustn't hold up an eligible reminder for the same chat.
                if (await WaitForChatAvailableAsync(job, CanDeliver, targetChatId, ct, chatUpdate))
                {
                    var chatInvocationLock = GetChatInvocationLock(targetChatId);
                    await chatInvocationLock.WaitAsync(ct);
                    try
                    {
                        // Another job could have started a turn while we waited for the lock.
                        if (await IsChatBusyAsync(targetChatId, ct, chatUpdate))
                            continue;

                        BackgroundJob invocationJob;
                        lock (job.SyncRoot)
                            invocationJob = capturedInvocation ?? SnapshotInvocationJob(job);
                        if (invocationJob.ChatId == targetChatId
                            && await InvokeChatAsync(invocationJob, triggerContext, CanDeliver, ct))
                            break;
                    }
                    finally
                    {
                        chatInvocationLock.Release();
                    }
                }

                // Time and shell wakes follow the latest linked chat. Browser and chat-event
                // results belong to the configuration that produced them and must not be rerouted.
                if (configurationVersion.HasValue || !StillRunnable())
                {
                    SkipChanged();
                    return;
                }
            }

            var summary = scriptResult is null
                ? string.Format(Loc.Jobs_InvokedAt, DateTimeOffset.Now)
                : string.Format(Loc.Jobs_ScriptWokeAt, scriptResult.ExitCode, DateTimeOffset.Now);
            lock (job.SyncRoot)
            {
                // A failed or interrupted delivery must not consume the watched change. This one arrived. A script that was
                // edited meanwhile may read the state differently, but what a source job watches has a state of its own.
                if (browserRun is not null && browserResult?.StateJson is { } update && (browserRun.Watch is not null || StillRunnable()))
                    _dataStore.TrySaveBrowserJobState(job, browserRun.StateKey, update);
                Complete(BackgroundJobRunStatuses.Completed, summary);
            }
        }
        catch (BackgroundJobDeliveryInvalidatedException)
        {
            SkipChanged();
        }
        catch (OperationCanceledException) when (IsStopping)
        {
            throw;
        }
        catch (Exception ex)
        {
            lock (job.SyncRoot)
            {
                var error = FlattenException(ex);
                if (browserRun is not null)
                {
                    if (job.ConfigurationVersion != configurationVersion)
                    {
                        SkipChanged();
                        return;
                    }
                    job.LastScriptOutput = Preview(error, 1200);
                }
                Complete(BackgroundJobRunStatuses.Failed, Preview(error, 220));
            }
        }
        finally
        {
            lock (job.SyncRoot)
                job.IsRunning = false;

            await SaveAndNotifyAsync(CancellationToken.None);
        }
    }

    private SemaphoreSlim GetChatInvocationLock(Guid chatId)
    {
        lock (_chatInvocationLocksSync)
        {
            if (!_chatInvocationLocks.TryGetValue(chatId, out var chatLock))
            {
                chatLock = new SemaphoreSlim(1, 1);
                _chatInvocationLocks[chatId] = chatLock;
            }

            return chatLock;
        }
    }

    private void CompleteRun(
        BackgroundJob job,
        string status,
        string summary,
        DateTimeOffset finishedAt,
        string triggerType,
        long? configurationVersion,
        bool pause)
    {
        lock (job.SyncRoot)
        {
            job.LastRunAt = finishedAt;
            job.RunCount++;
            job.LastRunStatus = status;
            job.LastRunSummary = summary;

            var canApplyConfigurationOutcome = job.TriggerType == triggerType
                && (configurationVersion is null || job.ConfigurationVersion == configurationVersion);
            if (!canApplyConfigurationOutcome)
            {
                job.UpdatedAt = finishedAt;
                return;
            }

            if (pause || job.IsScriptTriggered)
            {
                job.IsEnabled = false;
                job.NextRunAt = null;
                if (job.IsScriptTriggered && status != BackgroundJobRunStatuses.Failed)
                    job.LastRunSummary = string.Format(Loc.Jobs_ScriptCompleteSummary, summary);
            }
            else if (job.IsTemporary && status is BackgroundJobRunStatuses.Completed)
            {
                job.IsEnabled = false;
                job.NextRunAt = null;
                job.LastRunSummary = string.Format(Loc.Jobs_TemporaryCompleteSummary, summary);
            }
            else
            {
                job.NextRunAt = BackgroundJobSchedule.ComputeNextRun(job, finishedAt, afterRun: true);
            }

            job.UpdatedAt = finishedAt;
        }
    }

    private async Task<bool> InvokeChatAsync(
        BackgroundJob job,
        string triggerContext,
        Func<bool> stillRunnable,
        CancellationToken ct)
    {
        if (!stillRunnable())
            return false;

        if (_invokeChatOverride is not null)
        {
            await _invokeChatOverride(job, triggerContext, ct);
            return true;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                var (executor, releaseWhenDone) = await ResolveChatExecutorForInvocationAsync(job.ChatId);
                try
                {
                    if (!stillRunnable())
                    {
                        tcs.TrySetResult(false);
                        return;
                    }

                    await executor.SendBackgroundJobMessageAsync(
                        job,
                        triggerContext,
                        ct,
                        () =>
                        {
                            if (!stillRunnable())
                                throw new BackgroundJobDeliveryInvalidatedException();
                        });
                }
                finally
                {
                    if (releaseWhenDone)
                        _chatSessionStore?.Release(executor);
                }

                tcs.TrySetResult(true);
            }
            catch (BackgroundJobDeliveryInvalidatedException)
            {
                tcs.TrySetResult(false);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        return await tcs.Task;
    }

    private async Task<bool> WaitForChatAvailableAsync(
        BackgroundJob job,
        Func<bool> stillRunnable,
        Guid targetChatId,
        CancellationToken ct,
        bool chatUpdate)
    {
        var savedWaitingState = false;
        while (true)
        {
            if (!stillRunnable())
                return false;
            if (!await IsChatBusyAsync(targetChatId, ct, chatUpdate))
            {
                return stillRunnable();
            }

            if (!savedWaitingState)
            {
                lock (job.SyncRoot)
                {
                    job.LastRunStatus = BackgroundJobRunStatuses.Waiting;
                    job.LastRunSummary = Loc.Jobs_WaitingForBusyChat;
                    job.UpdatedAt = DateTimeOffset.Now;
                }

                await SaveAndNotifyAsync(ct);
                savedWaitingState = true;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    private async Task<bool> IsChatBusyAsync(Guid chatId, CancellationToken ct, bool chatUpdate)
    {
        if (_isChatBusyOverride is not null)
            return _isChatBusyOverride(chatId);
        if (_invokeChatOverride is not null)
            return false;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                tcs.TrySetResult(IsChatBusy(chatId, chatUpdate));
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        return await tcs.Task.WaitAsync(ct);
    }

    private async Task<ScriptTriggerResult> RunScriptTriggerAsync(BackgroundJob job, DateTimeOffset startedAt, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(job.ScriptContent))
            return new ScriptTriggerResult(false, Loc.Jobs_ScriptEmpty, "", "", null);

        var language = BackgroundJobSchedule.NormalizeScriptLanguage(job.ScriptLanguage);
        var extension = GetScriptExtension(language);
        var scriptPath = Path.Combine(Path.GetTempPath(), $"lumi-job-{job.Id:N}{extension}");
        var scriptEncoding = extension == ".ps1" ? PowerShellScriptEncoding : ScriptEncoding;
        await File.WriteAllTextAsync(scriptPath, job.ScriptContent, scriptEncoding, ct);

        try
        {
            var psi = BuildScriptProcessStartInfo(language, scriptPath);

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException(string.Format(Loc.Jobs_ScriptStartFailed, language));

            Task<byte[]>? stdoutTask = null;
            Task<byte[]>? stderrTask = null;
            try
            {
                var stdoutEncoding = process.StandardOutput.CurrentEncoding;
                var stderrEncoding = process.StandardError.CurrentEncoding;
                stdoutTask = ReadAllBytesAsync(process.StandardOutput.BaseStream);
                stderrTask = ReadAllBytesAsync(process.StandardError.BaseStream);

                lock (job.SyncRoot)
                {
                    job.LastRunSummary = string.Format(Loc.Jobs_WatchingProcess, process.Id);
                    job.UpdatedAt = DateTimeOffset.Now;
                }

                await SaveAndNotifyAsync(ct);
                await process.WaitForExitAsync(ct);

                var stdout = DecodeScriptOutput(await stdoutTask, stdoutEncoding);
                var stderr = DecodeScriptOutput(await stderrTask, stderrEncoding);
                var completedAt = DateTimeOffset.Now;
                return ParseScriptOutput(stdout, stderr, process.ExitCode, language, startedAt, completedAt);
            }
            catch
            {
                KillProcess(process);
                await DrainTerminatedProcessAsync(process, stdoutTask, stderrTask);
                throw;
            }
        }
        finally
        {
            try { File.Delete(scriptPath); }
            catch { /* best effort cleanup */ }
        }
    }

    private static string GetScriptExtension(string language)
    {
        return language switch
        {
            BackgroundJobScriptLanguages.Python => ".py",
            BackgroundJobScriptLanguages.Node => ".js",
            BackgroundJobScriptLanguages.Command => OperatingSystem.IsWindows() ? ".cmd" : ".sh",
            _ => ".ps1"
        };
    }

    private static ProcessStartInfo BuildScriptProcessStartInfo(string language, string scriptPath)
    {
        var psi = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        switch (language)
        {
            case BackgroundJobScriptLanguages.Python:
                // macOS ships only "python3"; "python" is frequently absent on Linux too.
                psi.FileName = OperatingSystem.IsWindows() ? "python" : "python3";
                psi.ArgumentList.Add(scriptPath);
                break;
            case BackgroundJobScriptLanguages.Node:
                psi.FileName = "node";
                psi.ArgumentList.Add(scriptPath);
                break;
            case BackgroundJobScriptLanguages.Command:
                if (OperatingSystem.IsWindows())
                {
                    psi.FileName = "cmd.exe";
                    psi.ArgumentList.Add("/d");
                    psi.ArgumentList.Add("/c");
                    psi.ArgumentList.Add(scriptPath);
                }
                else
                {
                    psi.FileName = "/bin/sh";
                    psi.ArgumentList.Add(scriptPath);
                }
                break;
            default:
                psi.FileName = OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh";
                psi.ArgumentList.Add("-NoProfile");
                psi.ArgumentList.Add("-ExecutionPolicy");
                psi.ArgumentList.Add("Bypass");
                psi.ArgumentList.Add("-File");
                psi.ArgumentList.Add(scriptPath);
                break;
        }

        // GUI-launched Lumi has a truncated PATH on macOS/Linux; ensure job interpreters
        // (python3/node/pwsh) resolve the same way they would in the user's terminal. No-op on Windows.
        UnixShellPath.ApplyTo(psi);

        return psi;
    }

    private static void KillProcess(Process process)
    {
        if (process.HasExited)
            return;

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process exited between the HasExited check and Kill call.
        }
    }

    private static async Task DrainTerminatedProcessAsync(
        Process process,
        Task<byte[]>? stdoutTask,
        Task<byte[]>? stderrTask)
    {
        try
        {
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            if (stdoutTask is not null && stderrTask is not null)
                await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        catch (IOException)
        {
        }
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    /// <summary>
    /// Decodes what a script wrote to stdout or stderr. A script and the commands it runs can write
    /// different encodings to the same stream: Node writes UTF-8 whatever the console's code page,
    /// while Windows PowerShell, cmd and other console programs write the console's code page unless
    /// the script switches it to UTF-8. Each line recognizably in UTF-8 is read as UTF-8, and every
    /// other line as the stream's own encoding, as before.
    /// </summary>
    internal static string DecodeScriptOutput(byte[] bytes, Encoding streamEncoding)
    {
        // The stream's reader followed a UTF-16 or UTF-32 byte order mark; so does this.
        if (bytes is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..] or [0x00, 0x00, 0xFE, 0xFF, ..])
        {
            using var reader = new StreamReader(new MemoryStream(bytes), streamEncoding, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

        ReadOnlySpan<byte> rest = bytes;
        var markedUtf8 = rest.StartsWith(Encoding.UTF8.Preamble);
        if (markedUtf8)
            rest = rest[Encoding.UTF8.Preamble.Length..];

        // Chinese, Japanese and Korean code pages, the ones that take two bytes for U+4E00, write
        // many characters as bytes that are also valid two-byte UTF-8: GBK's D7 B4 CC AC, U+72B6
        // U+6001, would read as U+05F4 U+032C. On them, unless a UTF-8 byte order mark marked the
        // stream, a line is read as UTF-8 only when it holds a character of three or four bytes,
        // as CJK text and emoji do in UTF-8.
        var needsLongCharacter = !markedUtf8 && streamEncoding.GetByteCount("\u4E00") == 2;
        if (!needsLongCharacter && Utf8.IsValid(rest))
            return Encoding.UTF8.GetString(rest);

        // A line feed is never part of a multibyte character, in UTF-8 or in a console code page.
        var text = new StringBuilder(rest.Length);
        while (!rest.IsEmpty)
        {
            var lineLength = rest.IndexOf((byte)'\n') + 1;
            var line = lineLength == 0 ? rest : rest[..lineLength];
            var isUtf8 = Utf8.IsValid(line) && (!needsLongCharacter || line.ContainsAnyInRange((byte)0xE0, (byte)0xFF));
            text.Append(isUtf8 ? Encoding.UTF8.GetString(line) : streamEncoding.GetString(line));
            rest = rest[line.Length..];
        }

        return text.ToString();
    }

    internal static ScriptTriggerResult ParseScriptOutput(
        string stdout,
        string stderr,
        int exitCode,
        string language,
        DateTimeOffset startedAt,
        DateTimeOffset completedAt)
    {
        var formattedOutput = FormatScriptWakeOutput(stdout, stderr, exitCode, language, startedAt, completedAt);
        var outputPreview = Preview(formattedOutput, 1200);
        var rawOutput = string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout}\n{stderr}";
        var trimmed = rawOutput.Trim();
        var defaultContext = BuildScriptWakeContext(trimmed, formattedOutput, exitCode, startedAt, completedAt);

        var lines = trimmed
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        var invokeLine = lines.FirstOrDefault(line => line.StartsWith("LUMI_INVOKE:", StringComparison.OrdinalIgnoreCase));
        if (invokeLine is not null)
        {
            var context = invokeLine["LUMI_INVOKE:".Length..].Trim();
            if (string.IsNullOrWhiteSpace(context))
                context = defaultContext;
            return new ScriptTriggerResult(true, Loc.Jobs_ScriptRequested, BuildScriptWakeContext(context, formattedOutput, exitCode, startedAt, completedAt), outputPreview, exitCode);
        }

        var skipLine = lines.FirstOrDefault(line => line.StartsWith("LUMI_SKIP:", StringComparison.OrdinalIgnoreCase));
        if (skipLine is not null)
        {
            var reason = skipLine["LUMI_SKIP:".Length..].Trim();
            if (string.IsNullOrWhiteSpace(reason))
                reason = Loc.Jobs_ScriptExitedWithoutWake;
            return new ScriptTriggerResult(false, reason, "", outputPreview, exitCode);
        }

        var jsonOutput = string.IsNullOrWhiteSpace(stdout) ? trimmed : stdout.Trim();
        if (jsonOutput.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(jsonOutput);
                var root = document.RootElement;
                if (root.TryGetProperty("invoke", out var invokeProperty))
                {
                    if (invokeProperty.ValueKind == JsonValueKind.False)
                    {
                        var reason = TryGetJsonString(root, "reason") ?? Loc.Jobs_ScriptDidNotRequest;
                        return new ScriptTriggerResult(false, reason, "", outputPreview, exitCode);
                    }

                    if (invokeProperty.ValueKind == JsonValueKind.True)
                    {
                        var context = TryGetJsonString(root, "context")
                                      ?? TryGetJsonString(root, "message")
                                      ?? jsonOutput;
                        return new ScriptTriggerResult(true, Loc.Jobs_ScriptRequested,
                            BuildScriptWakeContext(context, formattedOutput, exitCode, startedAt, completedAt),
                            outputPreview, exitCode);
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        return new ScriptTriggerResult(true, string.Format(Loc.Jobs_ScriptExited, exitCode), defaultContext, outputPreview, exitCode);
    }

    private static string BuildScriptWakeContext(
        string context,
        string formattedOutput,
        int exitCode,
        DateTimeOffset startedAt,
        DateTimeOffset completedAt)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"Wake script exited with code {exitCode}.");
        builder.AppendLine($"Started: {startedAt:yyyy-MM-dd HH:mm:ss zzz}");
        builder.AppendLine($"Completed: {completedAt:yyyy-MM-dd HH:mm:ss zzz}");
        builder.AppendLine();

        if (string.IsNullOrWhiteSpace(context))
            builder.AppendLine("The script did not write output.");
        else
            builder.AppendLine(context.Trim());

        if (!string.Equals(context.Trim(), formattedOutput.Trim(), StringComparison.Ordinal))
        {
            builder.AppendLine();
            builder.AppendLine("Full script output:");
            builder.AppendLine(formattedOutput.Trim());
        }

        return builder.ToString().Trim();
    }

    private static string FormatScriptWakeOutput(
        string stdout,
        string stderr,
        int exitCode,
        string language,
        DateTimeOffset startedAt,
        DateTimeOffset completedAt)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"Runner: {language}");
        builder.AppendLine($"Exit code: {exitCode}");
        builder.AppendLine($"Started: {startedAt:yyyy-MM-dd HH:mm:ss zzz}");
        builder.AppendLine($"Completed: {completedAt:yyyy-MM-dd HH:mm:ss zzz}");

        if (!string.IsNullOrWhiteSpace(stdout))
        {
            builder.AppendLine();
            builder.AppendLine("stdout:");
            builder.AppendLine(stdout.Trim());
        }

        if (!string.IsNullOrWhiteSpace(stderr))
        {
            builder.AppendLine();
            builder.AppendLine("stderr:");
            builder.AppendLine(stderr.Trim());
        }

        if (string.IsNullOrWhiteSpace(stdout) && string.IsNullOrWhiteSpace(stderr))
        {
            builder.AppendLine();
            builder.AppendLine("(no output)");
        }

        return builder.ToString().Trim();
    }

    private async Task SaveAndNotifyAsync(CancellationToken ct)
    {
        _dataStore.MarkBackgroundJobsChanged();
        try
        {
            await _dataStore.SaveAsync(ct);
        }
        finally
        {
            Reschedule();
            JobsChanged?.Invoke();
        }
    }

    private static string? TryGetJsonString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static string FlattenException(Exception ex)
    {
        var builder = new StringBuilder(ex.Message);
        var inner = ex.InnerException;
        while (inner is not null)
        {
            builder.Append(" -> ").Append(inner.Message);
            inner = inner.InnerException;
        }
        return builder.ToString();
    }

    /// <summary>
    /// What a chat event's wake says. A job wake in the transcript reads its first line
    /// (<see cref="Lumi.UI.JobWakeWords"/>) to name the source chat and its event, so keep the two in step.
    /// </summary>
    internal static string BuildChatEventTriggerContext(ChatLifecycleEvent chatEvent)
    {
        var builder = new StringBuilder()
            .Append("Chat event '")
            .Append(chatEvent.EventType)
            .Append("' occurred in source chat \"")
            .Append(chatEvent.ChatTitle)
            .Append("\" (")
            .Append(chatEvent.ChatId)
            .Append(") at ")
            .Append(chatEvent.OccurredAt.ToString("yyyy-MM-dd HH:mm:ss zzz"))
            .Append('.');

        if (!string.IsNullOrWhiteSpace(chatEvent.Detail))
            builder.AppendLine().Append(chatEvent.Detail.Trim());

        builder.AppendLine().Append("This trigger was delivered directly from the chat event stream; no timer or polling was used.");
        return builder.ToString();
    }

    private static string Preview(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";

        var normalized = text.Trim();
        return normalized.Length <= maxLength
            ? normalized
            : normalized[..Math.Max(0, maxLength - 1)].TrimEnd() + "...";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopping, 1) == 1)
            return;

        _chatEvents.EventPublished -= OnChatEventPublished;
        _disposeCts.Cancel();
        _browserTriggerRunner.Dispose();
        try
        {
            _runnerTask?.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (IsStopping)
        {
        }

        _disposeCts.Dispose();
        lock (_rescheduleSync)
        {
            _rescheduleCts.Dispose();
        }

        _scanLock.Dispose();
        lock (_chatInvocationLocksSync)
        {
            foreach (var chatLock in _chatInvocationLocks.Values)
                chatLock.Dispose();
            _chatInvocationLocks.Clear();
        }
        List<ChatEventDelivery> pendingDeliveries;
        lock (_chatEventQueuesSync)
        {
            pendingDeliveries = _chatEventQueues.Values.SelectMany(static queue => queue).ToList();
            _chatEventQueues.Clear();
            _activeChatEventQueueTargets.Clear();
        }
        foreach (var delivery in pendingDeliveries)
            delivery.Completion.TrySetCanceled();
        if (_ownsChatSurfaceRegistry)
            _chatSurfaceRegistry.Dispose();
    }

    private bool IsStopping => Volatile.Read(ref _stopping) == 1;

    private sealed record BrowserJobRun(long ConfigurationVersion, BackgroundJob InvocationJob, BrowserScriptProbe Probe, SourceWatch? Watch)
    {
        public string StateKey => Watch?.Id.ToString() ?? Probe.Url;
    }

    private sealed record ChatEventDelivery(
        BackgroundJob Job,
        long ConfigurationVersion,
        Guid TargetChatId,
        BackgroundJob InvocationJob,
        ChatLifecycleEvent SourceEvent,
        TaskCompletionSource Completion);

    internal sealed record ScriptTriggerResult(
        bool ShouldInvoke,
        string Summary,
        string Context,
        string OutputPreview,
        int? ExitCode);
}
