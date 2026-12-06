using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Copilot;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;

using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.ViewModels;

public partial class ChatViewModel
{
    // UI-thread only. Entries remain pending until the agent consumes the steer or the turn terminates.
    private readonly Dictionary<Guid, List<ChatMessageViewModel>> _pendingSteerConfirmations = new();

    // UI-thread only. Steers Copilot hasn't confirmed taking, oldest first, apart from the badges above: a step's end
    // settles a badge (ResolvePendingSteersAsDelivered) so it never spins forever, but the reply can still take the steer
    // in a later step, and only its echo says Copilot has it. Kept until that echo, or until the steer is lost for good: a
    // failure (ResolvePendingSteersAsFailed), a send that throws, or the session's release.
    private readonly Dictionary<Guid, List<ChatMessage>> _unconfirmedSteers = new();

    private void RestoreQueuedExternalModelSelection(Chat chat, ChatMessage? message)
    {
        if (message is not { HasExternalModelSelection: true } || !chat.Messages.Contains(message))
            return;

        chat.LastModelUsed = message.Model;
        chat.LastReasoningEffortUsed = message.ReasoningEffort;
        chat.LastContextWindowTierUsed = message.ContextWindowTier;
        if (CurrentChat?.Id == chat.Id)
            ApplyModelSelection(message.Model, message.ReasoningEffort, message.ContextWindowTier);
    }

    internal enum SteerResult { Rejected, Queued, Submitted, Failed }

    private async Task<SteerResult> SteerActiveTurnAsync(
        Chat activeChat,
        string prompt,
        bool consumeComposerPrompt,
        ChatMessage? queuedMessage = null,
        string? authorOverride = null,
        IReadOnlyCollection<string>? explicitAttachmentPaths = null,
        string? remoteRequestId = null)
    {
        RestoreQueuedExternalModelSelection(activeChat, queuedMessage);
        if (BlockSendForByokOnly(
                activeChat,
                ResolveSelectedModelForChat(activeChat),
                prompt,
                consumeComposerPrompt))
        {
            return SteerResult.Rejected;
        }

        var chatId = activeChat.Id;
        var isCurrent = CurrentChat?.Id == chatId;

        if (!_sessionCache.TryGetValue(chatId, out var session) && isCurrent)
            session = _activeSession;

        _runtimeStates.TryGetValue(chatId, out var runtime);

        // Ordering guard: a new send must queue behind anything already deferred, or it would overtake
        // it. A non-null queuedMessage is the head the caller just dequeued, so nothing precedes it.
        var hasQueuedSends = queuedMessage is null
            && _queuedBusySendPrompts.TryGetValue(chatId, out var queued)
            && queued.Count > 0;

        // Privacy/routing guard: an immediate steer sends through the ALREADY-CACHED session, which was
        // built for whatever provider/configuration the chat used when the turn started. If the user has
        // since changed the provider, project, workspace, agent, or another resume-time option, steering
        // would use stale configuration. Treat such a state as non-steerable and queue a fresh turn.
        // This must run before any attachment/transcript mutation so a deferred prompt is neither
        // consumed nor rendered as "steering".
        var sessionProviderMismatch =
            session is not null
            && !hasQueuedSends
            && !IsCachedSessionProviderConsistentWithSelection(chatId, session);

        if (hasQueuedSends || session is null || runtime is null || !CanSteerImmediately(runtime) || sessionProviderMismatch)
        {
            // This surface can send into an off-screen runtime, but it can only drain its displayed chat's queue.
            if (!isCurrent)
                return SteerResult.Rejected;
            if (QueueSteerPrompt(chatId, prompt, queuedMessage, authorOverride, explicitAttachmentPaths, remoteRequestId) is null)
                return SteerResult.Rejected;
            if (CurrentChat?.Id == chatId && CanStartTurnOnReadySession(activeChat))
                ScheduleQueuedBusySendDrain(chatId);
            if (consumeComposerPrompt)
            {
                PromptText = "";
                _chatDrafts.Remove(chatId);
            }

            return SteerResult.Queued;
        }

        var attachments = queuedMessage is not null
            ? BuildUserMessageAttachments(queuedMessage.Attachments)
            : explicitAttachmentPaths is null
                ? TakePendingAttachments()
                : BuildUserMessageAttachments(explicitAttachmentPaths);

        // A deferred send is already rendered — promote that bubble instead of adding a second one. No
        // view model means the chat is off screen, so it stays queued for the drain path.
        ChatMessageViewModel? queuedViewModel = null;
        if (queuedMessage is not null)
        {
            queuedViewModel = ResolveQueuedViewModel(queuedMessage);
            if (queuedViewModel is null)
            {
                QueueSteerPrompt(chatId, prompt, queuedMessage, authorOverride, explicitAttachmentPaths, remoteRequestId);
                return SteerResult.Queued;
            }
        }

        var userMsg = queuedMessage ?? new ChatMessage
        {
            Role = "user",
            Content = prompt,
            Author = authorOverride ?? _dataStore.Data.Settings.UserName ?? Loc.Author_You,
            RemoteRequestId = remoteRequestId,
            ActiveSkills = isCurrent
                ? BuildSkillReferences(ActiveSkillIds, _activeExternalSkillNames)
                : BuildSkillReferences(activeChat.ActiveSkillIds, activeChat.ActiveExternalSkillNames),
            ReplyTo = consumeComposerPrompt ? TakePendingReply(chatId) : null,
            ReferencedChats = consumeComposerPrompt ? TakeReferencedChats(chatId) : null
        };

        if (attachments is { Count: > 0 })
            userMsg.Attachments = attachments.OfType<AttachmentFile>().Select(a => a.Path).ToList();

        if (WorktreePath is { Length: > 0 } worktreePath && attachments is { Count: > 0 })
        {
            var projectDirectory = GetProjectWorkingDirectory();
            var effectiveWorktreeDirectory =
                GitService.ResolveWorktreeWorkingDirectory(worktreePath, projectDirectory);
            RebaseAttachmentPaths(
                attachments,
                userMsg,
                projectDirectory,
                effectiveWorktreeDirectory);
        }

        ChatMessageViewModel messageViewModel;
        if (queuedViewModel is not null)
        {
            messageViewModel = queuedViewModel;
            messageViewModel.SteerState = MessageSteerState.Steering;
        }
        else
        {
            activeChat.Messages.Add(userMsg);
            _dataStore.NoteUnsavedPromptChange();
            messageViewModel = new ChatMessageViewModel(userMsg)
            {
                SteerState = MessageSteerState.Steering
            };
            if (isCurrent)
                Messages.Add(messageViewModel);
        }

        QueueSaveChat(activeChat, saveIndex: true, touchIndex: true);
        ChatUpdated?.Invoke();
        if (isCurrent)
            UserMessageSent?.Invoke();

        if (consumeComposerPrompt)
        {
            PromptText = "";
            _chatDrafts.Remove(chatId);
        }
        if (isCurrent)
            ClearSuggestions();
        else
            ClearPersistedSuggestions(activeChat);

        var token = _ctsSources.TryGetValue(chatId, out var cts)
            ? cts.Token
            : CancellationToken.None;

        try
        {
            // Inside the try: `token` belongs to the turn being steered, so pressing Stop while
            // activation is in flight must be handled like a failed steer rather than escaping to
            // the dispatcher's unhandled-exception path.
            var skillDirectives = isCurrent
                ? await ActivateTurnExternalSkillsAsync(session, activeChat, sessionLostHistory: false, token)
                : string.Empty;

            var referencedChats = await BuildReferencedChatsContextAsync(userMsg, token);
            var interactionContext = await BuildInteractionContextAsync(activeChat, token);
            var sendOptions = new MessageOptions
            {
                Prompt = skillDirectives + ComposeModelPrompt(prompt, userMsg) + referencedChats
                    + BuildSendPromptAdditions(consumePendingSkillInjections: CurrentChat?.Id == chatId, targetChat: activeChat)
                    + interactionContext,
                Mode = Microsoft.Copilot.Rpc.SendMode.Immediate.Value
            };
            ApplyMessageAttachments(sendOptions, attachments);

            // SendAsync confirms queue acceptance; the event stream confirms actual consumption.
            await AcquireByokRateSlotAsync(activeChat, token);

            // Stop or session setup may have changed ownership while skills/rate limiting were awaited.
            // Revalidate the route/session consistency after the rate-limit await: the user (or a
            // configuration change) could have flipped the model/provider while we were waiting for a
            // slot. If so, do NOT inject into the now-stale session; requeue the prompt if possible.
            if (!CanSteerImmediately(runtime) || !IsCachedSessionProviderConsistentWithSelection(chatId, session!))
            {
                if (CurrentChat?.Id != chatId)
                {
                    SetPendingSteerState(messageViewModel, MessageSteerState.Failed);
                    return SteerResult.Failed;
                }
                RequeueMaterializedSteer(chatId, prompt, userMsg, messageViewModel);
                return SteerResult.Queued;
            }

            // Register only at submission: an idle/turn-end event during preparation can't confirm
            // an unsent steer, but a consumption event from SendAsync must find it.
            RegisterPendingSteer(chatId, messageViewModel);
            await session.SendAsync(sendOptions, token);
            if (isCurrent && CurrentChat?.Id == chatId)
                ClearPendingExternalSkillInjections();
            return SteerResult.Submitted;
        }
        catch (Exception ex)
        {
            UnregisterPendingSteer(chatId, messageViewModel);
            SetPendingSteerState(messageViewModel, MessageSteerState.Failed);

            Debug.WriteLine($"[Steer] Immediate send failed for chat {chatId}: {ex.Message}");
            return SteerResult.Failed;
        }
    }

    private ChatMessage? QueueSteerPrompt(
        Guid chatId,
        string prompt,
        ChatMessage? queuedMessage,
        string? authorOverride,
        IReadOnlyCollection<string>? explicitAttachmentPaths,
        string? remoteRequestId)
    {
        if (queuedMessage is not null || explicitAttachmentPaths is null)
        {
            return QueueBusySendPrompt(chatId, prompt, queuedMessage, authorOverride, remoteRequestId);
        }

        // QueueBusySendPrompt intentionally snapshots the desktop composer. Present only the
        // explicitly supplied steering attachments while it materializes the queued message, then
        // restore the desktop draft synchronously. An explicit empty collection is how remote
        // steering says "no attachments"; it must never consume files staged in the local composer.
        var pendingAttachmentPaths = PendingAttachments.ToList();
        try
        {
            ReplacePendingAttachments(explicitAttachmentPaths);
            return QueueBusySendPrompt(chatId, prompt, queuedMessage, authorOverride, remoteRequestId);
        }
        finally
        {
            ReplacePendingAttachments(pendingAttachmentPaths);
        }
    }

    /// <summary>
    /// Injects a remotely-authored prompt into the currently running turn using the same immediate
    /// steering path as the desktop composer.
    ///
    /// <para>The remote server previously implemented steering as Stop -> wait -> fresh send. Besides
    /// being semantically wrong, that path could leave the original tool running to completion and
    /// process the user's steering text only afterward. This method keeps all of the desktop path's
    /// routing, provider-consistency, queue-ordering, attachment, and confirmation safeguards.</para>
    /// </summary>
    internal async Task<bool> SteerExternalMessageAsync(Chat targetChat, string prompt, string author, string? requestId = null)
    {
        ArgumentNullException.ThrowIfNull(targetChat);
        if (CurrentChat?.Id != targetChat.Id)
            throw new InvalidOperationException("The target chat must be active before it can be steered.");

        // A failed attempt is already in the transcript. Don't restore it to the phone's composer.
        return await SteerManagedMessageAsync(targetChat, prompt, author, requestId) != SteerResult.Rejected;
    }

    internal Task<SteerResult> SteerManagedMessageAsync(Chat targetChat, string prompt, string author, string? requestId = null) =>
        SteerActiveTurnAsync(
            targetChat,
            prompt,
            consumeComposerPrompt: false,
            queuedMessage: null,
            authorOverride: author,
            explicitAttachmentPaths: [],
            remoteRequestId: requestId);
    internal async Task<bool> StopAndSendExternalMessageAsync(
        Chat targetChat,
        string prompt,
        string author,
        string? remoteDeviceId = null,
        string? remoteRequestId = null,
        CancellationToken cancellationToken = default,
        ChatRunOptions runOptions = ChatRunOptions.None)
    {
        ArgumentNullException.ThrowIfNull(targetChat);
        if (CurrentChat?.Id != targetChat.Id)
            throw new InvalidOperationException("The target chat must be active before it can be stopped.");
        if ((runOptions & ChatRunOptions.Research) != 0
            && ResearchUnavailableReason(ResolveSelectedModelForChat(targetChat)) is not null)
            return false;

        var previousDeviceId = targetChat.LastRemoteDeviceId;
        var previousRequestId = targetChat.LastRemoteRequestId;
        var previousDraftRunOptions = targetChat.DraftRunOptions;
        var clearedDraftRunOptions = remoteDeviceId is not null
            && runOptions != ChatRunOptions.None && previousDraftRunOptions == runOptions;
        if (!string.IsNullOrWhiteSpace(remoteDeviceId)
            && !string.IsNullOrWhiteSpace(remoteRequestId))
        {
            targetChat.LastRemoteDeviceId = remoteDeviceId;
            targetChat.LastRemoteRequestId = remoteRequestId;
        }
        if (clearedDraftRunOptions)
            targetChat.DraftRunOptions = ChatRunOptions.None;

        var queuedMessage = CreateQueuedBusySend(
            targetChat.Id, prompt, author, explicitAttachmentPaths: [], remoteRequestId: remoteRequestId, runOptions: runOptions);
        if (queuedMessage is null)
        {
            targetChat.LastRemoteDeviceId = previousDeviceId;
            targetChat.LastRemoteRequestId = previousRequestId;
            if (clearedDraftRunOptions && targetChat.DraftRunOptions == ChatRunOptions.None)
                targetChat.DraftRunOptions = previousDraftRunOptions;
            return false;
        }

        if (!string.IsNullOrWhiteSpace(remoteDeviceId)
            && !string.IsNullOrWhiteSpace(remoteRequestId))
        {
            try
            {
                _dataStore.MarkChatChanged(targetChat);
                await _dataStore.SaveChatAsync(targetChat, cancellationToken).ConfigureAwait(true);
                await _dataStore.SaveAsync(cancellationToken).ConfigureAwait(true);
            }
            catch
            {
                targetChat.LastRemoteDeviceId = previousDeviceId;
                targetChat.LastRemoteRequestId = previousRequestId;
                if (clearedDraftRunOptions)
                    targetChat.DraftRunOptions = previousDraftRunOptions;
                RemoveQueuedBusySend(targetChat.Id, queuedMessage);
                throw;
            }
        }
        if (clearedDraftRunOptions && !IsEditingMessage)
            OnPropertyChanged(nameof(ComposerRunOptions));

        // Only make the message eligible for an idle drain after its receipt is durable.
        if (!_queuedBusySendPrompts.TryGetValue(targetChat.Id, out var pending))
            _queuedBusySendPrompts[targetChat.Id] = pending = [];
        pending.Add(queuedMessage);

        if (!CanInterruptQueuedSendNowImmediately(targetChat.Id))
        {
            GetOrCreateRuntimeState(targetChat.Id).SendQueuedNowWhenTurnStarts = true;
            return true;
        }

        var error = await StopGenerationInternal(targetChat, resolvePendingSteersAsFailed: true);
        return error is null;
    }

    private void RequeueMaterializedSteer(
        Guid chatId,
        string prompt,
        ChatMessage userMessage,
        ChatMessageViewModel messageViewModel)
    {
        UnregisterPendingSteer(chatId, messageViewModel);
        SetPendingSteerState(messageViewModel, MessageSteerState.Queued);
        messageViewModel.CanSendNowWhenQueued = true;

        // The message has already been inserted into the transcript and owns the consumed attachment
        // payload. Passing it as `existing` preserves that instance and restores it to the queue front.
        QueueBusySendPrompt(chatId, prompt, userMessage);
        if (CurrentChat is { } chat && chat.Id == chatId && CanStartTurnOnReadySession(chat))
            ScheduleQueuedBusySendDrain(chatId);
    }

    /// <summary>
    /// Returns true when the provider of the session that WOULD carry an immediate steer matches the
    /// provider of the currently selected model route. Used by <see cref="SteerActiveTurnAsync"/> to
    /// ensure a prompt is never steered through a session built for a different backend (the
    /// UseBYOKOnly privacy hole: selecting a BYOK model does not rebuild the active GitHub session, so
    /// an immediate steer would otherwise deliver the prompt to GitHub). Any pending hard replacement
    /// or same-ID reconfiguration counts as inconsistent because the cached handle is known-stale.
    /// </summary>
    private bool IsCachedSessionProviderConsistentWithSelection(Guid chatId, CopilotSession session)
    {
        // A ready background session can apply a same-ID refresh before the next send.
        // Busy turns and provider/hard replacements must still wait.
        if (HasPendingSessionRefresh(chatId)
            && (_pendingSessionInvalidations.Contains(chatId)
                || IsAssistantBusy(chatId)
                || !IsChatRuntimeActive(chatId)))
            return false;

        // Resolve the chat for this session, preferring the current chat for the active session.
        var chat = CurrentChat;
        if (chat is null || chat.Id != chatId)
        {
            chat = _dataStore.Data.Chats.FirstOrDefault(c => c.Id == chatId);
        }
        // No resolvable chat means we cannot prove consistency — treat as non-steerable (safe default).
        if (chat is null)
            return false;

        var selectedRoute = ResolveModelRouteForChat(ResolveSelectedModelForChat(chat), chat);
        var selectedSignature = ByokConfigHelper.BuildProviderSignature(selectedRoute.Provider, selectedRoute.ByokModel);

        // The signature of the session that will actually carry the steer.
        var activeSignature = session == _activeSession
            ? _activeSessionProviderSignature
            : _sessionProviderSignatures.GetValueOrDefault(chatId);

        return string.Equals(selectedSignature, activeSignature, StringComparison.Ordinal);
    }

    private void RegisterPendingSteer(Guid chatId, ChatMessageViewModel message)
    {
        if (!_pendingSteerConfirmations.TryGetValue(chatId, out var pendingMessages))
        {
            pendingMessages = [];
            _pendingSteerConfirmations[chatId] = pendingMessages;
        }

        pendingMessages.Add(message);
        if (!_unconfirmedSteers.TryGetValue(chatId, out var unconfirmed))
            _unconfirmedSteers[chatId] = unconfirmed = [];
        unconfirmed.Add(message.Message);
    }

    private void UnregisterPendingSteer(Guid chatId, ChatMessageViewModel message)
    {
        if (_unconfirmedSteers.TryGetValue(chatId, out var unconfirmed)
            && unconfirmed.Remove(message.Message)
            && unconfirmed.Count == 0)
        {
            _unconfirmedSteers.Remove(chatId);
        }

        if (!_pendingSteerConfirmations.TryGetValue(chatId, out var pendingMessages))
            return;

        pendingMessages.Remove(message);
        if (pendingMessages.Count == 0)
            _pendingSteerConfirmations.Remove(chatId);
    }

    /// <summary>
    /// The running reply took in the oldest steer Copilot held (its echo): the only sign that Copilot has it, so a queued
    /// message is saved as sent here, even when a step's end settled its badge first (and never there, which can come
    /// before its send was even made). Its badge, if still steering, shows it steered.
    /// </summary>
    private void ConfirmOldestPendingSteer(Guid chatId)
    {
        if (!_unconfirmedSteers.TryGetValue(chatId, out var unconfirmed) || unconfirmed.Count == 0)
            return;

        var taken = unconfirmed[0];
        unconfirmed.RemoveAt(0);
        if (unconfirmed.Count == 0)
            _unconfirmedSteers.Remove(chatId);
        if (_dataStore.Data.Chats.Find(chat => chat.Id == chatId) is { } chat)
            MarkTakenByCopilot(chat, taken);

        if (!_pendingSteerConfirmations.TryGetValue(chatId, out var pendingMessages))
            return;

        var index = pendingMessages.FindIndex(pending => ReferenceEquals(pending.Message, taken));
        if (index < 0)
            return;

        var message = pendingMessages[index];
        pendingMessages.RemoveAt(index);
        if (pendingMessages.Count == 0)
            _pendingSteerConfirmations.Remove(chatId);
        SetPendingSteerState(message, MessageSteerState.Steered);
    }

    private void ResolvePendingSteersAsDelivered(Guid chatId)
        => ResolvePendingSteers(chatId, MessageSteerState.Steered);

    /// <summary>The steers still pending are lost: their badges say Not delivered, and no later echo is taken for them.</summary>
    private void ResolvePendingSteersAsFailed(Guid chatId)
    {
        _unconfirmedSteers.Remove(chatId);
        ResolvePendingSteers(chatId, MessageSteerState.Failed);
    }

    /// <summary>Settles the pending steers' badges only; whether Copilot has them is the echo's to say.</summary>
    private void ResolvePendingSteers(Guid chatId, MessageSteerState resolvedState)
    {
        if (!_pendingSteerConfirmations.Remove(chatId, out var pendingMessages))
            return;

        foreach (var message in pendingMessages)
            SetPendingSteerState(message, resolvedState);
    }

    private void SetPendingSteerState(ChatMessageViewModel pending, MessageSteerState state)
    {
        var message = ResolveQueuedViewModel(pending.Message) ?? pending;
        if (message.SteerState == MessageSteerState.Steering)
            message.SteerState = state;
    }

    private static bool CanSteerImmediately(ChatRuntimeState runtime)
        => !runtime.IsStopping
           && runtime.Chat?.IsPaused != true
           && !runtime.SendQueuedNowWhenTurnStarts
           && HasSubmittedCopilotTurn(runtime);

    private static bool HasSubmittedCopilotTurn(ChatRuntimeState runtime)
        => !runtime.IsPreparingModelForTurn
           && (runtime.IsContinuationTurn
               || Volatile.Read(ref runtime.AssistantTurnStarted)
               || runtime.PendingSessionUserMessageCount > 0
               || runtime.ActiveToolCount > 0
               || Volatile.Read(ref runtime.ActiveSubagentExecutionDepth) > 0
               || runtime.HasPendingBackgroundWork);

    private bool CanInterruptQueuedSendNowImmediately(Guid chatId)
        => _runtimeStates.TryGetValue(chatId, out var runtime)
           && (runtime.IsStopping
               || (runtime.IsSessionActive && !runtime.IsBusy)
               || Volatile.Read(ref runtime.AssistantTurnStarted)
               || runtime.ActiveToolCount > 0
               || Volatile.Read(ref runtime.ActiveSubagentExecutionDepth) > 0
               || runtime.HasPendingBackgroundWork);

    private async Task SendQueuedNowAfterTurnStartAsync(Guid chatId)
    {
        if (!_runtimeStates.TryGetValue(chatId, out var runtime)
            || !runtime.SendQueuedNowWhenTurnStarts)
        {
            return;
        }

        runtime.SendQueuedNowWhenTurnStarts = false;
        if (CurrentChat is not { } chat
            || chat.Id != chatId
            || !_queuedBusySendPrompts.ContainsKey(chatId))
        {
            return;
        }

        var error = await StopGenerationInternal(chat, resolvePendingSteersAsFailed: true);
        ApplyStopError(chatId, error);
    }

    /// <summary>
    /// Delivers a still-pending message now instead of letting it wait for the running work to finish.
    /// An immediate-mode steer is injected by the SDK at the running turn's NEXT STEP BOUNDARY, so while
    /// a long tool call is in flight there is no boundary to inject at and the message waits for the
    /// whole tool. Answering "now" therefore means interrupting the turn and letting the message open a
    /// fresh one — which is what this does.
    /// </summary>
    /// <remarks>
    /// The message must be reclaimed into Lumi's queue BEFORE the abort. Aborting discards whatever the
    /// SDK was still holding, so stopping without reclaiming destroyed the very message the user asked
    /// to deliver, leaving it badged "Steering…" forever.
    /// </remarks>
    internal Task<string?> TrySendExternalSteerNowAsync(Chat chat, Guid messageId) =>
        CurrentChat?.Id == chat.Id
        && Messages.FirstOrDefault(message => message.Message.Id == messageId && message.CanSendNow) is { } target
            ? SendSteeredNowAsync(target)
            : Task.FromResult<string?>(Loc.Remote_MessageStartFailed);

    private async Task<string?> SendSteeredNowAsync(ChatMessageViewModel message)
    {
        if (message.SteerState is not (MessageSteerState.Steering or MessageSteerState.Queued))
            return Loc.Remote_MessageStartFailed;

        if (CurrentChat is not { } chat
            || chat.IsPaused
            || !chat.Messages.Contains(message.Message)
            || !IsChatRuntimeActive(chat.Id))
        {
            return Loc.Remote_MessageStartFailed;
        }

        if (message.SteerState is MessageSteerState.Queued)
        {
            if (!MoveQueuedBusySendToFront(chat.Id, message.Message))
                return Loc.Remote_MessageStartFailed;

            // Session/MCP setup cannot be skipped, but it also must not be cancelled: that destroys the
            // half-ready session and starts the same setup again. Latch the request instead. The first
            // AssistantTurnStart interrupts the original prompt immediately and drains this selected
            // message through the already-ready session.
            if (!CanInterruptQueuedSendNowImmediately(chat.Id))
            {
                GetOrCreateRuntimeState(chat.Id).SendQueuedNowWhenTurnStarts = true;
                message.CanSendNowWhenQueued = false;
                return null;
            }
        }

        // A queued message is already safe in the local queue; only a materialized steer is held by the
        // SDK and has to be taken back.
        if (message.SteerState is MessageSteerState.Steering)
            RequeueMaterializedSteer(chat.Id, message.Message.Content, message.Message, message);

        // Any OTHER steer the SDK was still holding dies with this abort, so mark those "Not delivered"
        // rather than leaving them pending against a turn that no longer exists. The reclaimed message
        // is already out of that set, and the drain scheduled by the stop starts its fresh turn.
        var error = await StopGenerationInternal(chat, resolvePendingSteersAsFailed: true);
        ApplyStopError(chat.Id, error);
        return error;
    }
}
