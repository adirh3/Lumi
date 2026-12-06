using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.Copilot;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;

namespace Lumi.ViewModels;

public partial class ChatViewModel
{
    private static readonly TimeSpan McpProxyLeaseReleaseGracePeriod = TimeSpan.FromSeconds(30);
    private bool _isDisposed;
    internal event Action<Guid, Task>? McpProxyReleaseStarted;
    private readonly Dictionary<Guid, HashSet<PendingMcpProxyPlanTracker>> _pendingMcpProxyPlanTrackers = [];

    internal sealed class PendingMcpProxyPlanTracker(
        McpSessionPlan plan,
        McpProxySessionLease proxyLease,
        Func<bool> mustReleaseTransferredLease,
        Action<PendingMcpProxyPlanTracker> onDisposed) : IDisposable
    {
        private enum LeaseDisposition
        {
            Pending,
            Published,
            Rejected
        }

        private readonly object _gate = new();
        private readonly TaskCompletionSource _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _cleanupRequested;
        private bool _disposed;
        private LeaseDisposition _leaseDisposition;

        internal Task Completion => _completion.Task;

        internal void RequestCleanup()
        {
            lock (_gate)
            {
                if (!_disposed)
                    _cleanupRequested = true;
            }
        }

        internal bool TryPublish(Func<bool> publish, out bool releaseRequired)
        {
            lock (_gate)
            {
                if (_disposed || _cleanupRequested)
                {
                    releaseRequired = true;
                    return false;
                }

                var published = publish();
                _leaseDisposition = published
                    ? LeaseDisposition.Published
                    : LeaseDisposition.Pending;
                releaseRequired = !published;
                return published;
            }
        }

        internal void ReleaseRejectedSession(Task sessionRelease, TimeSpan gracePeriod)
        {
            McpProxySessionLease leaseToRelease;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_leaseDisposition != LeaseDisposition.Pending)
                    throw new InvalidOperationException("The pending MCP proxy plan has already been resolved.");

                _leaseDisposition = LeaseDisposition.Rejected;
                leaseToRelease = plan.DetachProxyLease() ?? proxyLease;
            }

            _ = CompleteRejectedMcpProxySessionReleaseAsync(
                sessionRelease,
                leaseToRelease,
                gracePeriod,
                _completion);
        }

        internal void TrackFailedPublication(Task releaseTask)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_leaseDisposition != LeaseDisposition.Pending)
                    throw new InvalidOperationException("The pending MCP proxy plan has already been resolved.");

                _leaseDisposition = LeaseDisposition.Rejected;
            }

            _ = CompleteTrackedMcpProxyReleaseAsync(releaseTask, _completion);
        }

        public void Dispose()
        {
            McpProxySessionLease? leaseToRelease = null;
            var completeImmediately = false;
            lock (_gate)
            {
                if (_disposed)
                    return;

                _disposed = true;
                switch (_leaseDisposition)
                {
                    case LeaseDisposition.Published:
                        completeImmediately = true;
                        break;
                    case LeaseDisposition.Rejected:
                        break;
                    default:
                        leaseToRelease = plan.DetachProxyLease();
                        if (leaseToRelease is null && (_cleanupRequested || mustReleaseTransferredLease()))
                            leaseToRelease = proxyLease;
                        completeImmediately = leaseToRelease is null;
                        break;
                }
            }

            onDisposed(this);
            if (leaseToRelease is null)
            {
                if (completeImmediately)
                    _completion.TrySetResult();
                return;
            }

            _ = CompletePendingMcpProxyPlanReleaseAsync(leaseToRelease, _completion);
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        _gitRefreshCts.Cancel();
        _gitRefreshCts.Dispose();
        _modelSwitchAppliedCts?.Cancel();
        ResetDesktopPreview();
        _uiAutomation.Dispose();
        if (_ownsCapabilityCatalog)
            _capabilityCatalog.Dispose();
        _copilotService.Reconnected -= OnCopilotReconnected;
        _copilotService.SessionDeletedRemotely -= OnSessionDeletedRemotely;
        _transcriptWindow.PropertyChanged -= OnTranscriptWindowPropertyChanged;

        // Detach the title-tracking subscription from the chat model. The chat outlives this surface
        // (it stays in DataStore.Data.Chats and MainViewModel keeps a running-state PropertyChanged
        // subscription on it), so leaving this handler attached pins the whole disposed surface — its
        // Messages, transcript turns, and realized Avalonia controls — in memory until app shutdown.
        if (_currentChatTitleSource is not null)
        {
            _currentChatTitleSource.PropertyChanged -= OnCurrentChatPropertyChanged;
            _currentChatTitleSource = null;
        }

        // The launchpad watches shared chats and the event hub while shown; release them for the same reason.
        _launchpad?.Shutdown();

        lock (_chatLoadSync)
        {
            _chatLoadRequestId++;
            try { _chatLoadCts?.Cancel(); }
            catch (ObjectDisposedException) { }
            _chatLoadCts?.Dispose();
            _chatLoadCts = null;
        }

        foreach (var chatId in _sessionCache.Keys
                     .Concat(_sessionsPendingResume.Keys)
                     .Concat(_ctsSources.Keys)
                     .Concat(_runtimeStates.Keys)
                     .Concat(_chatBrowserServices.Keys)
                     .Distinct()
                     .ToList())
        {
            ReleaseSessionResources(chatId, cancelActiveRequest: true);
            RemoveSuggestionTracking(chatId);
            DisposeBrowserService(chatId);
        }

        _runtimeStates.Clear();
        foreach (var chatId in _permissionRequests.Keys.Select(key => key.ChatId).Distinct().ToList())
            CancelPermissionRequests(chatId);
        _retiredPermissionRequests.Clear();
        ClearPendingQuestionTracking();
        _queuedBusySendPrompts.Clear();
        _waitingSends.Clear();
        _unsettledQueueChanges.Clear();
        _queueErrors.Clear();
        _unsavedQueues.Clear();
        _unconfirmedSteers.Clear();
        _inProgressMessages.Clear();
        DisposeVoice();
        _modelSelectionSaveCts?.Cancel();
        _modelSelectionSaveCts?.Dispose();
        _modelSelectionSaveCts = null;
        _modelSelectionSyncCts?.Cancel();
        _modelSelectionSyncCts?.Dispose();
        _modelSelectionSyncCts = null;
        _fileSearchCts?.Cancel();
        _fileSearchCts?.Dispose();
        _fileSearchCts = null;
        _gitRefreshThrottleCts?.Cancel();
        _gitRefreshThrottleCts?.Dispose();
        _gitRefreshThrottleCts = null;
        DisposeSubagentRunState();
        CancelContextWindowOperations();
    }

    /// <summary>
    /// Sheds this surface's realized transcript controls — the built StrataChatMessage / markdown /
    /// tool-call subtrees cached on each mounted turn — while keeping the surface's view-models and
    /// paging state intact. Called by <see cref="ChatSessionStore"/> for chats that are cached but no
    /// longer visible, so a pool of idle surfaces doesn't retain hundreds of live Avalonia controls
    /// each. The transcript re-realizes from its items through the normal frame-budgeted path the next
    /// time the surface is shown, so switching back stays smooth and never shows a blank transcript.
    /// </summary>
    internal void ReleaseRealizedTranscriptControls()
    {
        if (_isDisposed)
            return;

        // Mutating the cached hosts touches Avalonia controls, so it must run on the UI thread.
        // Surface caching happens during UI-thread navigation; guard defensively in case a caller
        // reaches here off-thread (e.g. a background streaming path releasing an idle surface).
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ReleaseRealizedTranscriptControls);
            return;
        }

        _transcriptWindow.ReleaseRealizedHosts("surface-idle");
        // Older exchanges go back to storage too; their placeholders keep the measured heights, so
        // the reader's place survives a switch back. So do the Workspace's rows of them, which are
        // read again when the surface is shown.
        if (HasTranscriptHistory)
        {
            _history.ReleaseAll();
            if (_workspaceHistory is not null)
            {
                ResetWorkspaceHistory();
                RebuildWorkspacePanel();
                RefreshSubagentRunState();
                _workspaceHistoryReleased = true;
            }
        }
    }

    private bool IsChatRuntimeActive(Guid chatId)
        => (_runtimeStates.TryGetValue(chatId, out var runtime)
            && runtime.HasActiveWork)
           || HasPendingQuestion(chatId)
           || HasPendingPermissionRequest(chatId);

    internal bool OwnsLiveChat(Guid chatId)
    {
        if (IsChatRuntimeActive(chatId)
            || _ctsSources.ContainsKey(chatId)
            || _inProgressMessages.ContainsKey(chatId)
            || (_queuedBusySendPrompts.TryGetValue(chatId, out var queued) && queued.Count > 0)
            || HasWaitingSends(chatId))
            return true;

        return HasPendingQuestion(chatId);
    }

    // A browser session outlives its chat's runtime state (it persists across chat switches), so a
    // surface can still hold one for a chat it no longer "owns". Deletion paths use this to ensure
    // the browser is torn down rather than leaking until app shutdown.
    internal bool HasBrowserService(Guid chatId) => _chatBrowserServices.ContainsKey(chatId);

    internal bool HasLiveCopilotRuntimeForCurrentChat()
    {
        if (CurrentChat is not { } chat)
            return false;

        return _sessionCache.ContainsKey(chat.Id)
               || _sessionsPendingResume.ContainsKey(chat.Id)
               || (_activeSession is not null
                   && string.Equals(_activeSession.SessionId, chat.CopilotSessionId, StringComparison.Ordinal));
    }

    internal bool OwnsAnyLiveChat()
    {
        lock (_externalSendReservationLock)
        {
            if (_externalSendReservations.Count > 0)
                return true;
        }

        foreach (var chatId in _runtimeStates.Keys
                     .Concat(_ctsSources.Keys)
                     .Concat(_inProgressMessages.Keys)
                     .Concat(_queuedBusySendPrompts.Keys)
                     .Concat(_waitingSends.Keys)
                     .Distinct())
        {
            if (OwnsLiveChat(chatId))
                return true;
        }

        return _dataStore.Data.Chats.Any(chat => HasPendingQuestion(chat.Id));
    }

    /// <summary>
    /// Resolved on demand, never cached: transcript view models are rebuilt from the model on every chat
    /// switch, so a cached one would go stale and leave the bubble stuck showing "Queued…".
    /// </summary>
    private ChatMessageViewModel? ResolveQueuedViewModel(ChatMessage message)
        => Messages.FirstOrDefault(viewModel => ReferenceEquals(viewModel.Message, message));

    private void RestorePausedSendQueue(Chat chat)
    {
        if (_queuedBusySendPrompts.ContainsKey(chat.Id))
            return;

        var pending = chat.Messages.Where(message => message.Role == "user" && message.IsPendingPausedSend).ToList();
        if (pending.Count == 0)
            return;

        foreach (var message in pending)
        {
            message.SteerDelivery = MessageSteerState.Queued;
            message.CanSendNowWhenQueued = !chat.IsPaused && IsChatRuntimeActive(chat.Id);
        }
        _queuedBusySendPrompts[chat.Id] = pending;
    }

    /// <summary>
    /// Defers a send that could not be steered into a live turn. FIFO, so a second deferred message
    /// cannot overwrite the first. Pass <paramref name="existing"/> to re-defer an already-shown
    /// message; that is always the head a delivery path just dequeued, so it goes back to the front.
    /// </summary>
    private ChatMessage? QueueBusySendPrompt(
        Guid chatId,
        string prompt,
        ChatMessage? existing = null,
        string? authorOverride = null,
        string? remoteRequestId = null,
        ChatRunOptions runOptions = ChatRunOptions.None)
    {
        if (existing is null && string.IsNullOrWhiteSpace(prompt))
            return null;

        var message = existing ?? CreateQueuedBusySend(
            chatId, prompt, authorOverride, remoteRequestId: remoteRequestId, runOptions: runOptions);
        if (message is null)
            return null;

        if (existing is not null)
        {
            var canSendNow = IsChatRuntimeActive(chatId)
                             && _dataStore.Data.Chats.Find(chat => chat.Id == chatId)?.IsPaused != true;
            message.CanSendNowWhenQueued = canSendNow;
            if (ResolveQueuedViewModel(message) is { } viewModel)
                viewModel.CanSendNowWhenQueued = canSendNow;
        }

        if (!_queuedBusySendPrompts.TryGetValue(chatId, out var pending))
        {
            pending = [];
            _queuedBusySendPrompts[chatId] = pending;
        }

        if (existing is null)
            pending.Add(message);
        else
            pending.Insert(0, message);

        return message;
    }

    /// <summary>
    /// Shows a deferred send in the transcript straight away with a "Queued…" pill, so sending while the
    /// chat is busy is never invisible even though delivery has to wait.
    /// </summary>
    private ChatMessage? CreateQueuedBusySend(
        Guid chatId,
        string prompt,
        string? authorOverride = null,
        IReadOnlyCollection<string>? explicitAttachmentPaths = null,
        string? remoteRequestId = null,
        ChatRunOptions runOptions = ChatRunOptions.None)
    {
        var chat = CurrentChat?.Id == chatId
            ? CurrentChat
            : _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId);
        if (chat is null)
            return null;

        var message = BuildQueuedSend(chat, prompt, authorOverride, explicitAttachmentPaths, runOptions);
        if (message is not null)
        {
            message.RemoteRequestId = remoteRequestId;
            AddQueuedSendToTranscript(chat, message);
        }
        return message;
    }

    /// <summary>
    /// Captures a send that has to wait — its text with the composer's attachments, skills, agent, reply and
    /// the chats it brings in — without showing it yet.
    /// </summary>
    private ChatMessage? BuildQueuedSend(
        Chat chat,
        string prompt,
        string? authorOverride = null,
        IReadOnlyCollection<string>? explicitAttachmentPaths = null,
        ChatRunOptions runOptions = ChatRunOptions.None)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return null;

        var chatId = chat.Id;
        var message = new ChatMessage
        {
            Role = "user",
            Content = prompt,
            Author = authorOverride ?? _dataStore.Data.Settings.UserName ?? Loc.Author_You,
            Model = SelectedModel,
            AgentId = ActiveAgent?.Id,
            SdkAgentName = SelectedSdkAgentName,
            HasAgentSelection = true,
            ActiveMcpServerNames = new List<string>(ActiveMcpServerNames),
            HasMcpSelection = true,
            Attachments = explicitAttachmentPaths?.ToList()
                ?? (CurrentChat?.Id == chatId ? PendingAttachments.ToList() : []),
            ActiveSkills = BuildSkillReferences(ActiveSkillIds, _activeExternalSkillNames),
            SteerDelivery = MessageSteerState.Queued,
            IsPendingPausedSend = chat.IsPaused,
            CanSendNowWhenQueued = IsChatRuntimeActive(chatId) && !chat.IsPaused,
            // Composer sends carry no author override (remote and orchestrated ones always do), so
            // only they take the composer's pending reply and the chats it brings in.
            ReplyTo = authorOverride is null ? TakePendingReply(chatId) : null,
            ReferencedChats = authorOverride is null ? TakeReferencedChats(chatId) : null,
            RunOptions = runOptions
        };

        if (explicitAttachmentPaths is null && CurrentChat?.Id == chatId)
        {
            PendingAttachments.Clear();
            PendingAttachmentItems.Clear();
        }

        return message;
    }

    /// <summary>
    /// Shows a waiting send at the end of the transcript with its "Queued…" pill. Without <paramref name="save"/>
    /// the caller saves it, with whatever else moves along with it.
    /// </summary>
    private void AddQueuedSendToTranscript(Chat chat, ChatMessage message, bool save = true)
    {
        var chatId = chat.Id;

        // An assistant message that is still streaming lives only in _inProgressMessages until the turn
        // finalizes — and finalization APPENDS it. Persist it now so this follow-up cannot land ahead of
        // the answer it is replying to. Same instance, so later deltas keep mutating it in place, and
        // FinalizeTerminalAssistantMessage's id check stops it from being added twice.
        if (_inProgressMessages.TryGetValue(chatId, out var streaming)
            && !string.IsNullOrWhiteSpace(streaming.Content)
            && !chat.Messages.Contains(streaming))
        {
            chat.Messages.Add(streaming);
        }

        // Saved with it until Copilot takes it, so a restart in between can't leave it looking sent.
        message.IsPendingDelivery = true;
        chat.Messages.Add(message);
        _dataStore.NoteUnsavedPromptChange();
        if (CurrentChat?.Id == chatId)
            Messages.Add(new ChatMessageViewModel(message));

        chat.UpdatedAt = DateTimeOffset.Now;
        if (save)
            QueueSaveChat(chat, saveIndex: true);
        ChatUpdated?.Invoke();
        UserMessageSent?.Invoke();
    }

    private bool TryDequeueBusySend(Guid chatId, out ChatMessage message)
    {
        message = null!;
        if (!_queuedBusySendPrompts.TryGetValue(chatId, out var pending) || pending.Count == 0)
            return false;

        message = pending[0];
        pending.RemoveAt(0);
        if (pending.Count == 0)
            _queuedBusySendPrompts.Remove(chatId);

        return true;
    }

    /// <summary>
    /// Delivers the oldest deferred send as a fresh turn once the chat is idle. Safe to call from any
    /// terminal/idle transition; the rest drain on the next one, in order.
    /// </summary>
    private async Task DrainQueuedBusySendAsync(Guid chatId)
    {
        if (!HasPendingSends(chatId))
            return;

        // A change to the queue still being saved (an Edit, a Remove, a Steer now's handoff) settles first, and its end
        // wakes the drain: nothing overtakes it, and nothing it moves goes out before it is saved.
        if (_unsettledQueueChanges.ContainsKey(chatId))
            return;

        if (_dataStore.Data.Chats.Find(chat => chat.Id == chatId)?.IsPaused == true
            || (CurrentChat?.Id == chatId && IsPaused))
            return;

        if (CurrentChat?.Id != chatId)
        {
            // A send can only be dispatched for the chat on screen.
            FailQueuedBusySends(chatId);
            return;
        }

        if (_pendingWorktreeCreations.Contains(chatId) || IsPreparingEditedResend)
            return;

        if (IsChatRuntimeActive(chatId) && !CanStartTurnOnReadySession(CurrentChat))
            return;

        // Dequeue only once the send is certain, so the message cannot lose its place in the queue.
        // Deferred sends go first; a message queued to follow the reply enters the transcript only now.
        if (!TryDequeueBusySend(chatId, out var message))
        {
            var chat = CurrentChat!;
            if (!TryTakeWaitingSend(chat, out var taken))
                return;

            // First in line while its move is saved, as a Steer now's handoff: a Pause meanwhile holds it ahead of the
            // rest, and it is the one sent once the save lands.
            if (!_queuedBusySendPrompts.TryGetValue(chatId, out var deferred))
                _queuedBusySendPrompts[chatId] = deferred = [];
            deferred.Insert(0, taken);
            BeginQueueChange(chatId);
            bool committed;
            try
            {
                committed = await CommitQueueHandoffAsync(chat, taken, position: 0);
            }
            finally
            {
                // The drain itself goes on from here.
                EndQueueChange(chatId, wakeDrain: false);
            }

            // Saving took a moment. If the chat can't start a turn now, the message waits first in line until it can;
            // another change still being saved (a Steer now meanwhile) wakes the drain once it settles.
            if (!committed
                || _unsettledQueueChanges.ContainsKey(chatId)
                || CurrentChat != chat
                || chat.IsPaused
                || _pendingWorktreeCreations.Contains(chatId)
                || IsPreparingEditedResend
                || IsExternalSendReserved(chatId)
                || (IsChatRuntimeActive(chatId) && !CanStartTurnOnReadySession(chat))
                || !TryDequeueBusySend(chatId, out message))
            {
                return;
            }
        }

        await SendMessageCore(message.Content, consumeComposerPrompt: false, message);
    }

    /// <summary>
    /// Always posts, never runs inline, so callers can invoke it from the middle of a session-event
    /// handler. A single Stop schedules two drains (the stop and the session.idle it causes), so drains
    /// are coalesced per chat — two overlapping sends would fight over the same cancellation token.
    /// </summary>
    private void ScheduleQueuedBusySendDrain(Guid chatId)
    {
        if (_isDisposed)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_isDisposed
                || !HasPendingSends(chatId)
                || !_drainingBusySends.Add(chatId))
            {
                return;
            }

            _ = DrainQueuedBusySendSafeAsync(chatId);
        });
    }

    private async Task DrainQueuedBusySendSafeAsync(Guid chatId)
    {
        try
        {
            await DrainQueuedBusySendAsync(chatId);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Send] Deferred send drain failed for chat {chatId}: {ex.Message}");
        }
        finally
        {
            _drainingBusySends.Remove(chatId);
        }
    }

    private void TrackMcpProxyRelease(Guid chatId, Task releaseTask)
    {
        var barrierTask = _mcpProxyReleaseTasks.TryGetValue(chatId, out var pendingTask)
            ? Task.WhenAll(pendingTask, releaseTask)
            : releaseTask;
        _mcpProxyReleaseTasks[chatId] = barrierTask;
        McpProxyReleaseStarted?.Invoke(chatId, barrierTask);
        _ = barrierTask.ContinueWith(
            completedTask => Dispatcher.UIThread.Post(() =>
            {
                if (!completedTask.IsCompletedSuccessfully)
                    return;

                if (_mcpProxyReleaseTasks.TryGetValue(chatId, out var trackedTask)
                    && ReferenceEquals(trackedTask, barrierTask))
                {
                    _mcpProxyReleaseTasks.Remove(chatId);
                }
            }),
            TaskScheduler.Default);
    }

    /// <summary>
    /// Gives up on every deferred send for a chat. The messages stay in the transcript flagged "not
    /// delivered" so they can be resent in place, rather than being silently discarded.
    /// </summary>
    private void FailQueuedBusySends(Guid chatId)
    {
        FailWaitingSends(chatId);
        if (!_queuedBusySendPrompts.Remove(chatId, out var pending))
            return;

        foreach (var message in pending)
            MarkQueuedBusySendFailed(message);
    }

    private void MarkQueuedBusySendFailed(ChatMessage message)
    {
        if (message.SteerDelivery != MessageSteerState.Queued)
            return;

        var wasPendingPausedSend = message.IsPendingPausedSend;
        // The view model mirrors its state onto the model; without one, the model is all there is.
        if (ResolveQueuedViewModel(message) is { } viewModel)
            viewModel.SteerState = MessageSteerState.Failed;
        else
            message.SteerDelivery = MessageSteerState.Failed;

        if (wasPendingPausedSend
            && _dataStore.Data.Chats.Find(chat => chat.Messages.Contains(message)) is { } chat)
            QueueSaveChat(chat, saveIndex: false);
    }

    /// <summary>
    /// Flushes deferred sends into a turn that just became steerable, so they land in the running
    /// response instead of waiting for the whole run to finish. Skipped while a stop is pending — those
    /// are deliberately held back to start a fresh turn after the abort.
    /// </summary>
    private bool CanFlushQueuedSendsAsSteer(Guid chatId)
        => !_isDisposed
            && _queuedBusySendPrompts.ContainsKey(chatId)
            && _runtimeStates.TryGetValue(chatId, out var runtime)
            && !runtime.ManualStopRequested
            && !runtime.SendQueuedNowWhenTurnStarts
            && !WasCancelledByUser(chatId)
            && CanSteerImmediately(runtime);

    private async Task FlushQueuedBusySendsAsSteerAsync(Guid chatId)
    {
        // Called straight from the turn-start handler on the UI thread, so the gate sees the runtime
        // state that handler just applied.
        if (CurrentChat?.Id != chatId || !CanFlushQueuedSendsAsSteer(chatId))
            return;

        // One at a time rather than emptying the list up front, so a send arriving mid-flush lines up
        // behind these instead of overtaking them. As for the drain, a change to the queue still being saved
        // (a handoff, an Edit, a Remove, a message from the phone) settles first, checked before each one: nothing
        // it moves is sent before its save, and what is left waits for the next step or the reply's end.
        while (!_unsettledQueueChanges.ContainsKey(chatId) && TryDequeueBusySend(chatId, out var message))
        {
            if (CurrentChat is not { } chat || chat.Id != chatId || message.RunOptions != ChatRunOptions.None)
            {
                QueueBusySendPrompt(chatId, message.Content, message);
                return;
            }

            try
            {
                await SteerActiveTurnAsync(chat, message.Content, consumeComposerPrompt: false, message);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Send] Deferred steer flush failed for chat {chatId}: {ex.Message}");
                QueueBusySendPrompt(chatId, message.Content, message);
                return;
            }

            // It re-deferred itself, so the turn is no longer steerable. Continuing would send later
            // messages ahead of it.
            if (IsQueuedBusySend(chatId, message))
                return;
        }
    }

    private bool IsQueuedBusySend(Guid chatId, ChatMessage message)
        => _queuedBusySendPrompts.TryGetValue(chatId, out var pending) && pending.Contains(message);

    private bool MoveQueuedBusySendToFront(Guid chatId, ChatMessage message)
    {
        if (!_queuedBusySendPrompts.TryGetValue(chatId, out var pending))
            return false;

        var index = pending.IndexOf(message);
        if (index < 0)
            return false;

        if (index > 0)
        {
            pending.RemoveAt(index);
            pending.Insert(0, message);
        }

        return true;
    }

    private void RemoveQueuedBusySend(Guid chatId, ChatMessage message)
    {
        if (_queuedBusySendPrompts.TryGetValue(chatId, out var pending))
        {
            pending.Remove(message);
            if (pending.Count == 0)
                _queuedBusySendPrompts.Remove(chatId);
        }

        var chat = CurrentChat?.Id == chatId
            ? CurrentChat
            : _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId);
        chat?.Messages.Remove(message);

        var viewModel = ResolveQueuedViewModel(message);
        if (viewModel is not null)
            Messages.Remove(viewModel);
    }

    private void ReleaseChatCancellation(Guid chatId, bool cancel)
    {
        if (!_ctsSources.Remove(chatId, out var cts))
            return;

        try
        {
            if (cancel)
                cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private bool ReleasePreviousTurnCancellation(Guid chatId)
    {
        if (!_ctsSources.ContainsKey(chatId))
            return false;

        if (IsAssistantBusy(chatId)
            || (_runtimeStates.TryGetValue(chatId, out var runtime) && runtime.IsStopping))
        {
            ReleaseChatCancellation(chatId, cancel: true);
            return true;
        }

        // The Copilot SDK may still hold the token after an idle turn. Drop our
        // reference, but don't cancel/dispose it while the session is being reused.
        _ctsSources.Remove(chatId);
        return false;
    }

    private void DropCompletedTurnState(Guid chatId, bool dropCancellation)
    {
        _inProgressMessages.Remove(chatId);

        if (!dropCancellation)
            return;

        // SessionIdle is emitted after background work is drained. Drop our
        // reference without cancelling/disposal, matching ReleasePreviousTurnCancellation.
        _ctsSources.Remove(chatId);
    }

    private void DisposeSessionSubscription(Guid chatId)
    {
        if (_sessionSubs.TryGetValue(chatId, out var sub))
        {
            sub.Dispose();
            _sessionSubs.Remove(chatId);
        }
        _activeMcpConfigs.TryRemove(chatId, out _);
        _activeMcpDefinitions.TryRemove(chatId, out _);
        _activeMcpTransports.TryRemove(chatId, out _);
        _activeMcpStatuses.TryRemove(chatId, out _);
        _activeMcpDisplayNames.TryRemove(chatId, out _);
        ForgetMcpOAuthState(chatId);
    }

    private void RemoveSuggestionTracking(Guid chatId)
    {
        _suggestionGenerationInFlightChats.Remove(chatId);
        _lastSuggestedAssistantMessageByChat.Remove(chatId);
    }

    private void DisposeBrowserService(Guid chatId)
    {
        if (_chatBrowserServices.TryRemove(chatId, out var browserSvc))
        {
            _ = browserSvc.DisposeAsync();
        }
    }

    /// <summary>
    /// Cancels a chat's tracked question tasks and marks any unanswered <c>ask_question</c> tool
    /// messages as expired. Returns <c>true</c> when it mutated a persisted message field, so the
    /// caller knows the chat's on-disk snapshot is now stale and must not be unloaded.
    /// </summary>
    private bool CancelPendingQuestions(Chat chat)
    {
        List<TaskCompletionSource<PendingQuestionAnswer>> pendingQuestions;
        List<(Guid ChatId, string QuestionId)> settled;
        lock (_pendingQuestionsSync)
        {
            var pendingQuestionIds = chat.Messages
                .Where(static message => !string.IsNullOrWhiteSpace(message.QuestionId))
                .Select(static message => message.QuestionId!)
                .Concat(_pendingQuestionChatIds
                    .Where(pair => pair.Value == chat.Id)
                    .Select(static pair => pair.Key))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            pendingQuestions = [];
            settled = [];
            foreach (var questionId in pendingQuestionIds)
            {
                if (_pendingQuestions.TryGetValue(questionId, out var completion))
                    pendingQuestions.Add(completion);

                _pendingQuestions.Remove(questionId);
                if (_pendingQuestionChatIds.Remove(questionId, out var chatId))
                    settled.Add((chatId, questionId));
            }
        }

        foreach (var pendingQuestion in pendingQuestions)
            pendingQuestion.TrySetCanceled();

        RefreshInputWaitingState(chat);
        // The question tool's own cleanup finds nothing left to settle, so phones hear it here.
        foreach (var (chatId, questionId) in settled)
            _chatEvents.ResolveAttention(chatId, questionId);
        return ExpireUnansweredQuestions(chat);
    }

    /// <summary>Expires unanswered questions in persistence and the live transcript.</summary>
    private bool ExpireUnansweredQuestions(Chat chat, string? questionId = null)
    {
        // Mark unanswered ask_question tool messages as Failed so rebuild renders them as expired
        var markedExpired = false;
        var expiredAt = DateTimeOffset.UtcNow;
        foreach (var msg in chat.Messages)
        {
            if (msg.ToolName is "ask_question" or "ask_input"
                && (questionId is null || msg.QuestionId == questionId)
                && msg.ToolStatus == "InProgress"
                && string.IsNullOrEmpty(msg.ToolOutput))
            {
                msg.MarkToolFinished(expiredAt);
                msg.ToolStatus = "Failed";
                markedExpired = true;
            }
        }

        if (CurrentChat?.Id == chat.Id)
        {
            foreach (var turn in TranscriptTurns)
            {
                foreach (var item in turn.Items)
                {
                    if (item is QuestionItem q
                        && (questionId is null || q.QuestionId == questionId)
                        && !q.IsAnswered
                        && !q.IsExpired)
                    {
                        q.IsExpired = true;
                    }
                    if (item is InputRequestItem input
                        && (questionId is null || input.Message.QuestionId == questionId))
                        input.Refresh();
                }
            }
        }

        return markedExpired;
    }

    private bool MarkInProgressToolsStopped(Chat chat)
        => MarkToolsStopped(chat, _runtimeStates.TryGetValue(chat.Id, out var runtime)
            ? runtime.RunningBackgroundShells
            : EmptyRunningBackgroundShells);

    /// <summary>
    /// Settles calls that will never report back: those a sub-agent left when it ended
    /// (<paramref name="parentToolCallId"/>), or any still open once the session is idle. Otherwise they show,
    /// and are saved, as running forever. An unanswered question or form is left to expire through its tool.
    /// </summary>
    private void StopAbandonedToolCalls(Chat chat, string? parentToolCallId = null)
    {
        // A question or form the user already resolved has returned its result; only its completion was lost.
        var finishedAt = DateTimeOffset.UtcNow;
        foreach (var message in chat.Messages)
        {
            if (message.ToolName is not ("ask_question" or "ask_input")
                || message.ToolStatus != "InProgress"
                || string.IsNullOrEmpty(message.ToolOutput)
                || (parentToolCallId is not null && message.ParentToolCallId != parentToolCallId))
                continue;

            message.MarkToolFinished(finishedAt);
            message.ToolStatus = "Completed";
            if (CurrentChat?.Id == chat.Id)
                Messages.LastOrDefault(vm => ReferenceEquals(vm.Message, message))?.NotifyToolStatusChanged();
        }

        MarkToolsStopped(chat, EmptyRunningBackgroundShells, parentToolCallId, includeInputRequests: false);
    }

    private bool MarkToolsStopped(Chat chat, IReadOnlyDictionary<string, DateTimeOffset> runningBackgroundShells,
        string? parentToolCallId = null, bool includeInputRequests = true)
    {
        List<Guid>? stoppedMessageIds = null;
        var stoppedAt = DateTimeOffset.UtcNow;

        foreach (var message in chat.Messages)
        {
            if ((parentToolCallId is not null && message.ParentToolCallId != parentToolCallId)
                || (!includeInputRequests && message.ToolName is "ask_question" or "ask_input"))
                continue;
            DateTimeOffset shellStartedAt = default;
            var isRunningShell = message.ToolCallId is { } toolCallId
                                 && runningBackgroundShells.TryGetValue(toolCallId, out shellStartedAt);
            if ((message.ToolStatus != "InProgress" && !isRunningShell) || string.IsNullOrWhiteSpace(message.ToolName))
                continue;

            if (isRunningShell)
            {
                message.ToolStartedAt = shellStartedAt;
                message.ToolDurationMs = Math.Max(0, (stoppedAt - shellStartedAt).TotalMilliseconds);
            }
            else
                message.MarkToolFinished(stoppedAt);
            message.ToolStatus = "Stopped";
            if (CurrentChat?.Id == chat.Id && message.ToolCallId is { } stoppedToolCallId)
                _transcriptBuilder.SetTerminalRunningInBackground(
                    stoppedToolCallId, false, message.ToolDurationMs, finalStatus: message.ToolStatus);
            (stoppedMessageIds ??= []).Add(message.Id);
        }

        if (stoppedMessageIds is null)
            return false;

        if (CurrentChat?.Id == chat.Id)
        {
            var stoppedIds = stoppedMessageIds.ToHashSet();
            foreach (var vm in Messages.Where(vm => stoppedIds.Contains(vm.Message.Id)))
                vm.NotifyToolStatusChanged();
        }

        return true;
    }

    private void ReleaseSessionResources(Guid chatId, bool cancelActiveRequest)
    {
        CancelPermissionRequests(chatId);
        _retiredPermissionRequests.RemoveWhere(key => key.ChatId == chatId);
        if (_runtimeStates.TryGetValue(chatId, out var runtime))
            runtime.PauseGate.CancelWaiters();
        // Drop any still-pending steer confirmations for this chat. Without this a chat deleted / released
        // while a steer is in flight leaks its entry (and the referenced ChatMessageViewModel), and — because
        // a remote-shutdown keeps CopilotSessionId for resume — a later Retry's turn-start echo could pop the
        // stale steer and flip it to a false "Steered into response".
        _pendingSteerConfirmations.Remove(chatId);
        _unconfirmedSteers.Remove(chatId);
        ReleaseChatCancellation(chatId, cancelActiveRequest);
        ClearPendingTurnTracking(chatId);
        DisposeSessionSubscription(chatId);

        if (_sessionCache.Remove(chatId, out var session))
        {
            if (ReferenceEquals(_activeSession, session)
                || string.Equals(_activeSession?.SessionId, session.SessionId, StringComparison.Ordinal))
            {
                _activeSession = null;
            }
            TrackSessionRelease(chatId, session);
        }

        if (_sessionsPendingResume.Remove(chatId, out var pendingSession)
            && (session is null
                || (!ReferenceEquals(pendingSession, session)
                    && !string.Equals(
                        pendingSession.SessionId,
                        session.SessionId,
                        StringComparison.Ordinal))))
        {
            if (ReferenceEquals(_activeSession, pendingSession)
                || string.Equals(_activeSession?.SessionId, pendingSession.SessionId, StringComparison.Ordinal))
            {
                _activeSession = null;
            }
            TrackSessionRelease(chatId, pendingSession);
        }

        _inProgressMessages.Remove(chatId);
    }

    /// <summary>
    /// Starts an asynchronous release of a dropped Copilot session and tracks the in-flight task
    /// per chat. This is the single choke point for handing a session to disposal: releasing sends
    /// <c>session.destroy</c>, which reaps the session's host process and its MCP subprocesses.
    /// Simply dropping a session reference instead orphans those MCP subprocesses forever, because
    /// <c>CopilotSession</c>'s finalizer only removes it from the client dictionary and never sends
    /// destroy. Recording the task in <see cref="_sessionReleaseTasks"/> lets a subsequent
    /// create/resume for the same chat on THIS surface await it via
    /// <see cref="AwaitPendingSessionReleaseAsync"/>. Cross-surface sequencing — a *different*
    /// ChatViewModel resuming the same server session id — is handled by CopilotService, which
    /// registers the release by session id (<see cref="Services.CopilotService.ReleaseSessionAsync"/>)
    /// and awaits it inside <see cref="Services.CopilotService.ResumeSessionAsync"/>.
    /// </summary>
    private Task TrackSessionRelease(Guid chatId, CopilotSession session)
    {
        var proxyLease = DetachMcpProxyLease(session);
        var releaseTask = DisposeReleasedSessionAsync(session, proxyLease);
        if (proxyLease is not null)
            TrackMcpProxyRelease(chatId, releaseTask);
        TrackPendingSessionRelease(chatId, releaseTask);
        return releaseTask;
    }

    /// <summary>
    /// Records a release of <paramref name="chatId"/>'s session still in flight, which a create or
    /// resume for that chat on this surface waits for (<see cref="AwaitPendingSessionReleaseAsync"/>).
    /// </summary>
    private void TrackPendingSessionRelease(Guid chatId, Task releaseTask)
    {
        _sessionReleaseTasks[chatId] = releaseTask;
        _ = releaseTask.ContinueWith(
            _ => Dispatcher.UIThread.Post(() =>
            {
                if (_sessionReleaseTasks.TryGetValue(chatId, out var trackedTask)
                    && ReferenceEquals(trackedTask, releaseTask))
                {
                    _sessionReleaseTasks.Remove(chatId);
                }
            }),
            TaskScheduler.Default);
    }

    // Routes every dropped session through CopilotService so the release is registered by server
    // session id — this is what lets a concurrent resume of the same id on ANOTHER surface wait for
    // the destroy to finish. The service owns fault-swallowing, so this best-effort call never
    // faults its caller.
    private async Task DisposeReleasedSessionAsync(
        CopilotSession session,
        McpProxySessionLease? proxyLease)
    {
        var releaseTask = _copilotService.ReleaseSessionAsync(session);
        if (proxyLease is null)
        {
            await releaseTask.ConfigureAwait(false);
            return;
        }

        await CompleteMcpProxyLeaseReleaseAsync(
            releaseTask,
            proxyLease,
            McpProxyLeaseReleaseGracePeriod).ConfigureAwait(false);
    }

    internal static async Task CompleteMcpProxyLeaseReleaseAsync(
        Task sessionRelease,
        McpProxySessionLease proxyLease,
        TimeSpan gracePeriod)
    {
        try
        {
            await sessionRelease.WaitAsync(gracePeriod).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Debug.WriteLine("[Lumi] Copilot session release exceeded the MCP proxy lease grace period.");
        }
        finally
        {
            await proxyLease.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task CompleteRejectedMcpProxySessionReleaseAsync(
        Task sessionRelease,
        McpProxySessionLease proxyLease,
        TimeSpan gracePeriod,
        TaskCompletionSource completion)
    {
        try
        {
            await CompleteMcpProxyLeaseReleaseAsync(
                sessionRelease,
                proxyLease,
                gracePeriod).ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (OperationCanceledException ex)
        {
            completion.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private static async Task CompleteTrackedMcpProxyReleaseAsync(
        Task releaseTask,
        TaskCompletionSource completion)
    {
        try
        {
            await releaseTask.ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (OperationCanceledException ex)
        {
            completion.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private void AttachMcpProxyLease(CopilotSession session, McpSessionPlan plan)
    {
        var proxyLease = plan.DetachProxyLease();
        if (proxyLease is null)
            return;

        if (_mcpProxyLeasesBySession.Remove(session, out var previousLease))
            previousLease.Dispose();
        _mcpProxyLeasesBySession[session] = proxyLease;
    }

    internal PendingMcpProxyPlanTracker? TrackPendingMcpProxyPlan(Guid chatId, McpSessionPlan plan)
    {
        if (plan.ProxyLease is not { } proxyLease)
            return null;

        if (!_pendingMcpProxyPlanTrackers.TryGetValue(chatId, out var trackers))
        {
            trackers = [];
            _pendingMcpProxyPlanTrackers[chatId] = trackers;
        }

        var tracker = new PendingMcpProxyPlanTracker(
            plan,
            proxyLease,
            () => _isDisposed,
            completedTracker =>
            {
                trackers.Remove(completedTracker);
                if (trackers.Count == 0
                    && _pendingMcpProxyPlanTrackers.TryGetValue(chatId, out var current)
                    && ReferenceEquals(current, trackers))
                {
                    _pendingMcpProxyPlanTrackers.Remove(chatId);
                }
            });
        trackers.Add(tracker);
        TrackMcpProxyRelease(chatId, tracker.Completion);
        return tracker;
    }

    internal bool TryPublishSession(
        CopilotSession session,
        Chat chat,
        string workDir,
        McpSessionPlan plan,
        PendingMcpProxyPlanTracker? pendingPlan,
        Action? beforeAttach = null,
        Action? afterSubscribe = null)
    {
        Task? failedPublicationRelease = null;

        bool Publish()
        {
            beforeAttach?.Invoke();
            AttachMcpProxyLease(session, plan);
            if (!SubscribeToSession(
                    session,
                    chat,
                    workDir,
                    releaseTask => failedPublicationRelease = releaseTask))
            {
                _activeSession = null;
                return false;
            }

            _activeSession = session;
            afterSubscribe?.Invoke();
            return true;
        }
        if (pendingPlan is null)
        if (pendingPlan is null)
            return Publish();

        if (pendingPlan.TryPublish(Publish, out var releaseRequired))
            return true;
        if (failedPublicationRelease is not null)
        {
            pendingPlan.TrackFailedPublication(failedPublicationRelease);
            return false;
        }
        if (!releaseRequired)
            return false;

        DetachMcpProxyLease(session);
        pendingPlan.ReleaseRejectedSession(
            _copilotService.ReleaseSessionAsync(session),
            McpProxyLeaseReleaseGracePeriod);
        return false;
    }

    private static async Task CompletePendingMcpProxyPlanReleaseAsync(
        McpProxySessionLease proxyLease,
        TaskCompletionSource completion)
    {
        try
        {
            await proxyLease.ReleaseAsync().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (OperationCanceledException ex)
        {
            completion.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private McpProxySessionLease? DetachMcpProxyLease(CopilotSession session)
        => _mcpProxyLeasesBySession.Remove(session, out var proxyLease)
            ? proxyLease
            : null;

    private void ReleaseMcpProxyLease(Guid chatId, CopilotSession session)
    {
        var proxyLease = DetachMcpProxyLease(session);
        if (proxyLease is null)
            return;

        TrackMcpProxyRelease(chatId, proxyLease.ReleaseAsync());
    }

    private void AdoptMcpProxyLease(Guid chatId, CopilotSession previousSession, CopilotSession session)
    {
        var previousLease = DetachMcpProxyLease(previousSession);
        if (previousLease is null)
            return;

        if (_mcpProxyLeasesBySession.ContainsKey(session))
            TrackMcpProxyRelease(chatId, previousLease.ReleaseAsync());
        else
            _mcpProxyLeasesBySession[session] = previousLease;
    }

    internal bool TryBeginMcpProxyCleanup(Guid chatId, out Task releaseCompletion)
    {
        if (_pendingMcpProxyPlanTrackers.TryGetValue(chatId, out var pendingPlans))
        {
            foreach (var pendingPlan in pendingPlans.ToArray())
                pendingPlan.RequestCleanup();
        }

        var hasPendingRelease = _mcpProxyReleaseTasks.TryGetValue(chatId, out var pendingRelease);
        var hasProxyLease =
            (_sessionCache.TryGetValue(chatId, out var cachedSession)
             && _mcpProxyLeasesBySession.ContainsKey(cachedSession))
            || (_sessionsPendingResume.TryGetValue(chatId, out var pendingSession)
                && _mcpProxyLeasesBySession.ContainsKey(pendingSession))
            || (CurrentChat?.Id == chatId
                && _activeSession is not null
                && _mcpProxyLeasesBySession.ContainsKey(_activeSession));
        if (!hasProxyLease)
        {
            releaseCompletion = pendingRelease ?? Task.CompletedTask;
            return hasPendingRelease;
        }

        CleanupSession(chatId);
        releaseCompletion = AwaitPendingMcpProxyReleaseAsync(chatId);
        return true;
    }

    internal Task AwaitPendingMcpProxyReleaseAsync(Guid chatId)
        => _mcpProxyReleaseTasks.TryGetValue(chatId, out var releaseTask)
            ? releaseTask
            : Task.CompletedTask;

    private async Task AwaitPendingSessionReleaseAsync(Guid chatId, CancellationToken ct)
    {
        if (!_sessionReleaseTasks.TryGetValue(chatId, out var releaseTask))
            return;

        try
        {
            await releaseTask.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Lumi] Failed while waiting for released session for chat {chatId}: {ex.Message}");
        }

        // Do NOT remove from _sessionReleaseTasks here: after ConfigureAwait(false) this runs on a
        // thread-pool thread, and _sessionReleaseTasks is a plain Dictionary mutated everywhere else
        // on the UI thread — touching it here would be a cross-thread mutation that can corrupt it.
        // Removal is already owned by TrackSessionRelease's completion continuation, which marshals
        // back to the UI thread and drops the entry (guarded by the same ReferenceEquals check).
    }

    internal void ReleaseIdleCachedChatRuntime()
    {
        if (CurrentChat is not { } chat || IsChatRuntimeActive(chat.Id))
            return;

        _activeSession = null;
        ReleaseChatRuntimeState(chat, unloadMessages: false, expectedMessageCount: -1);
    }

    internal void ReleaseIdleSessionRuntimes(DateTimeOffset utcNow, TimeSpan idleTimeout)
    {
        if (_isDisposed || IsLoadingChat || IsContextPanelBusy
            || Volatile.Read(ref _modelSelectionSyncOperations) > 0
            || (IsWorkspacePanelOpen && SelectedApp?.IsShowing == true))
            return;

        foreach (var (chatId, _) in _sessionCache.ToArray())
        {
            if (OwnsLiveChat(chatId) || IsExternalSendReserved(chatId))
                continue;

            var runtime = GetOrCreateRuntimeState(chatId);
            if (utcNow - runtime.LastSessionActivityUtc < idleTimeout)
                continue;

            // Only the native runtime goes cold: keep the displayed transcript, draft and saved ID.
            ReleaseSessionResources(chatId, cancelActiveRequest: false);
            _sessionProviderSignatures.Remove(chatId);
            _sessionMcpPlans.Remove(chatId);
            if (_activeSession is null)
                ClearActiveSessionState();
        }
    }

    private void ReleaseInactiveChatState(Chat chat, bool unloadMessages = false, int expectedMessageCount = -1)
    {
        if (CurrentChat?.Id == chat.Id || IsChatRuntimeActive(chat.Id))
            return;

        ReleaseChatRuntimeState(chat, unloadMessages, expectedMessageCount);
    }

    private void ReleaseChatRuntimeState(Chat chat, bool unloadMessages, int expectedMessageCount)
    {
        // CancelPendingQuestions can flip an unanswered ask_question tool message to "Failed" in
        // memory. That mutation happens AFTER the caller persisted this chat, so the on-disk
        // snapshot no longer matches memory. Unloading would then discard the Failed state and
        // reload the question as a stuck "live" card on next open, so skip the message unload when
        // it mutated — the chat becomes unloadable again once a later save persists the new state.
        var mutatedPersistedMessages = CancelPendingQuestions(chat);
        // The chat is neither displayed nor running, so nothing is left to deliver a deferred send.
        FailQueuedBusySends(chat.Id);
        ReleaseSessionResources(chat.Id, cancelActiveRequest: false);
        RemoveSuggestionTracking(chat.Id);
        // Intentionally keep the chat's BrowserService alive. A browser session belongs to the
        // chat, not its transient runtime state, so switching away and back restores the page
        // instead of losing the browser (and its toggle button). The service is disposed when the
        // chat is deleted (CleanupSession) or the app shuts down (Dispose).
        _runtimeStates.Remove(chat.Id);
        OnPropertyChanged(nameof(IsSessionActive));

        if (unloadMessages && !mutatedPersistedMessages)
            TryUnloadInactiveChatMessages(chat, expectedMessageCount);
    }

    /// <summary>
    /// Releases the in-memory tail (<see cref="Chat.Messages"/>) of an inactive chat to reclaim RAM.
    /// The chat database holds the whole transcript, so the tail is read back on next open.
    ///
    /// The store only releases a tail whose every message is already saved, so a message added or
    /// changed after the caller's save is never dropped. Skipped when auto-save is off (nothing to
    /// read back from).
    /// </summary>
    private void TryUnloadInactiveChatMessages(Chat chat, int expectedMessageCount)
    {
        if (chat.Messages.Count == 0)
            return;

        // Never unload the visible chat or one with live work — belt-and-suspenders on top of the
        // ReleaseInactiveChatState guard, since this can run after an await hop.
        if (CurrentChat?.Id == chat.Id || IsChatRuntimeActive(chat.Id))
            return;

        if (!_dataStore.Data.Settings.AutoSaveChats)
            return;
        if (expectedMessageCount >= 0 && chat.Messages.Count != expectedMessageCount)
            return;

        _dataStore.TryReleaseChatMessages(chat);
    }

    /// <summary>
    /// Sweeps all tracked runtime states and releases any that belong to chats
    /// that are no longer active (not busy, not streaming, not the current chat).
    /// Call this on chat switch to catch states that event-driven cleanup missed
    /// (e.g. chats whose background work completed but cleanup was skipped).
    /// </summary>
    private void SweepInactiveChatStates()
    {
        var currentChatId = CurrentChat?.Id;
        var staleIds = _runtimeStates
            .Where(kvp => kvp.Key != currentChatId
                          && !kvp.Value.HasActiveWork)
            .Select(static kvp => kvp.Key)
            .ToList();

        foreach (var chatId in staleIds)
        {
            var chat = _dataStore.Data.Chats.FirstOrDefault(c => c.Id == chatId);
            if (chat is not null)
                ReleaseInactiveChatState(chat);
            else
            {
                // Chat was deleted but runtime state lingered — clean up directly
                ReleaseSessionResources(chatId, cancelActiveRequest: false);
                RemoveSuggestionTracking(chatId);
                DisposeBrowserService(chatId);
                _runtimeStates.Remove(chatId);
            }
        }
    }

}
