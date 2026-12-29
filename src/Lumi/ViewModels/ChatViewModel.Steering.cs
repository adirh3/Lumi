using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.Copilot;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;

using ChatMessage = Lumi.Models.ChatMessage;
using QueueWithdrawMessageResult = Microsoft.Copilot.Rpc.QueueWithdrawMessageResult;

namespace Lumi.ViewModels;

/// <summary>What to do with a message taken back before the running reply reads it.</summary>
public enum PendingSteerAction
{
    /// <summary>Back into the composer, to change it and send it again.</summary>
    Edit,

    /// <summary>Into the queue, to be sent after the reply.</summary>
    Queue,

    /// <summary>Dropped unsent.</summary>
    Cancel
}

/// <summary>What became of a message the user asked back from the running reply.</summary>
internal enum SteerWithdrawal
{
    /// <summary>Nothing changed: the reply had read it, or it wasn't waiting any more.</summary>
    NotTaken,

    /// <summary>Taken back unread, even when that meant stopping the turn it had just started.</summary>
    Taken,

    /// <summary>Asking for it stopped the turn it had started, but the reply had already read it, so it stays.</summary>
    ReplyStopped
}

public partial class ChatViewModel
{
    // UI-thread only. Entries remain pending until the agent consumes the steer, it is taken back, or the
    // turn terminates.
    private readonly Dictionary<Guid, List<PendingSteer>> _pendingSteerConfirmations = new();

    // Steers taken back to be changed while their chat wasn't in the composer, kept for when it is.
    private readonly Dictionary<Guid, List<ChatMessage>> _returnedSteers = new();

    /// <summary>A steer the session holds for its next step.</summary>
    private sealed class PendingSteer(ChatMessageViewModel message)
    {
        public ChatMessageViewModel Message { get; } = message;

        /// <summary>The id the session gave the steer, which its echo carries once read. Null until the send returns.</summary>
        public string? SessionMessageId { get; set; }

        /// <summary>Asks the session to hand the steer back unread; set once the session has accepted it.</summary>
        public Func<Task<QueueWithdrawMessageResult>>? Withdraw { get; set; }
    }

    private void RestoreQueuedExternalModelSelection(Chat chat, ChatMessage? message)
    {
        if (message is not { HasExternalModelSelection: true } || AcceptedTurnModel(chat, message) is not null
            || !chat.Messages.Contains(message))
            return;

        chat.LastModelUsed = message.Model;
        chat.LastReasoningEffortUsed = message.ReasoningEffort;
        chat.LastContextWindowTierUsed = message.ContextWindowTier;
        if (CurrentChat?.Id == chat.Id)
            ApplyModelSelection(message.Model, message.ReasoningEffort, message.ContextWindowTier);
    }

    internal enum SteerResult { Rejected, Queued, Submitted, Failed }

    internal async Task<SteerResult> SteerActiveTurnAsync(
        Chat activeChat,
        string prompt,
        bool consumeComposerPrompt,
        ChatMessage? queuedMessage = null,
        string? authorOverride = null,
        IReadOnlyCollection<string>? explicitAttachmentPaths = null,
        string? remoteRequestId = null,
        List<ChatReference>? referencedChats = null,
        MessageReply? replyTo = null,
        List<MessageComment>? comments = null,
        Guid? senderChatId = null)
    {
        RestoreQueuedExternalModelSelection(activeChat, queuedMessage);
        var acceptedModel = AcceptedTurnModel(activeChat, queuedMessage);
        if (BlockSendForByokOnly(
                activeChat,
                acceptedModel ?? ResolveSelectedModelForChat(activeChat),
                prompt,
                consumeComposerPrompt))
        {
            return SteerResult.Rejected;
        }

        var chatId = activeChat.Id;
        var isCurrent = CurrentChat?.Id == chatId;

        var session = CachedSession(chatId);

        _runtimeStates.TryGetValue(chatId, out var runtime);

        // Ordering guard: a new send must queue behind anything already deferred, or it would overtake
        // it. A non-null queuedMessage is the head the caller just dequeued, so nothing precedes it.
        var hasQueuedSends = queuedMessage is null
            && _queuedBusySendPrompts.TryGetValue(chatId, out var queued)
            && queued.Count > 0;

        // Configuration & provider guard: an immediate steer sends into the currently running turn.
        // If the user has changed a resume-time option (project, workspace, agent, BYOK settings,
        // UseBYOKOnly) OR switched the picker to a different provider while this turn is still
        // executing on the previous provider, queue the prompt for the next turn instead of
        // leaking it into the previous provider. This must run before any attachment/transcript
        // mutation so a deferred prompt is neither consumed nor rendered as "steering".
        bool CanSteerInto(IAgentSession candidate, ChatRuntimeState state) =>
            CanSteerImmediately(state)
            && IsCachedSessionReadyForUse(chatId, acceptedModel)
            && !HasRunningTurnProviderMismatch(activeChat, state, acceptedModel)
            && !candidate.WouldChangeAccount(acceptedModel ?? ResolveSelectedModelForChat(activeChat));

        if (hasQueuedSends || session?.Capabilities.CanSteer != true || runtime is null || !CanSteerInto(session, runtime))
        {
            // This surface can send into an off-screen runtime, but it can only drain its displayed chat's queue.
            if (!isCurrent)
                return SteerResult.Rejected;
            if (QueueSteerPrompt(chatId, prompt, queuedMessage, authorOverride, explicitAttachmentPaths, remoteRequestId, referencedChats,
                    replyTo, comments, senderChatId) is null)
                return SteerResult.Rejected;
            if (CurrentChat?.Id == chatId && CanStartTurnOnReadySession(activeChat, acceptedModel))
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
                QueueSteerPrompt(chatId, prompt, queuedMessage, authorOverride, explicitAttachmentPaths, remoteRequestId, referencedChats,
                    replyTo, comments, senderChatId);
                return SteerResult.Queued;
            }
        }

        var userMsg = queuedMessage ?? new ChatMessage
        {
            Role = "user",
            Content = prompt,
            Author = authorOverride ?? _dataStore.Data.Settings.UserName ?? Loc.Author_You,
            SenderChatId = senderChatId,
            RemoteRequestId = remoteRequestId,
            ActiveSkills = isCurrent
                ? BuildSkillReferences(ActiveSkillIds, _activeExternalSkillNames)
                : BuildSkillReferences(activeChat.ActiveSkillIds, activeChat.ActiveExternalSkillNames),
            ReplyTo = consumeComposerPrompt ? TakePendingReply(chatId) : replyTo,
            Comments = consumeComposerPrompt ? TakePendingComments(chatId) : comments is { Count: > 0 } ? comments : null,
            ReferencedChats = consumeComposerPrompt ? TakeReferencedChats(chatId, prompt) : referencedChats
        };

        if (queuedMessage is null)
            ApplyDelivery(activeChat, userMsg);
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
        // An agent that takes a steer in itself can't hand it back, so the steer isn't offered for taking back.
        messageViewModel.IsSteerKeptByAgent = !session.Capabilities.CanWithdrawSteer;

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

            var referencedContext = await BuildReferencedChatsContextAsync(userMsg, token);
            var interactionContext = await BuildInteractionContextAsync(activeChat, token);
            // What the prompt uses up once, given back if the steer is taken back unread.
            var takenSkills = CurrentChat?.Id == chatId ? _pendingSkillInjections.ToList() : [];
            var jobsWereStale = _staleBackgroundJobPromptChats.Contains(chatId);
            var sendOptions = new MessageOptions
            {
                Prompt = skillDirectives + ComposeChatPrompt(activeChat, prompt, userMsg) + referencedContext
                    + BuildSendPromptAdditions(consumePendingSkillInjections: CurrentChat?.Id == chatId, targetChat: activeChat)
                    + interactionContext,
                Mode = Microsoft.Copilot.Rpc.SendMode.Immediate.Value
            };
            ApplyMessageAttachments(sendOptions, attachments, userMsg.Comments);

            // SendAsync confirms queue acceptance; the event stream confirms actual consumption.
            await AcquireByokRateSlotAsync(activeChat, token, queuedMessage);

            // Stop or session setup may have changed ownership while skills/rate limiting were awaited.
            // Revalidate session readiness and running-turn provider after the rate-limit await: a
            // configuration change, UseBYOKOnly toggle, GitHub account switch, or cross-provider
            // model switch could have occurred while we waited. If so, do NOT inject into the old
            // provider or account; requeue instead.
            bool CanSubmitToSession() => session.IsConnected && CanSteerInto(session, runtime);

            // If the reply ended during preparation, this send can start a new turn while background
            // work continues. Apply the latest tool setting only in that case, not to an active steer.
            if (!IsAssistantBusy(chatId) && CanSubmitToSession())
                await session.ApplyTurnOptionsAsync(token);

            if (!CanSubmitToSession())
            {
                if (CurrentChat?.Id != chatId)
                {
                    SetPendingSteerState(chatId, messageViewModel, MessageSteerState.Failed);
                    return SteerResult.Failed;
                }
                RequeueMaterializedSteer(chatId, prompt, userMsg, messageViewModel);
                return SteerResult.Queued;
            }

            // Register only at submission: an idle/turn-end event during preparation can't confirm
            // an unsent steer, but a consumption event from SendAsync must find it.
            var pending = RegisterPendingSteer(chatId, messageViewModel);
            var sessionMessageId = await session.SendAsync(sendOptions, token);
            pending.SessionMessageId = sessionMessageId;
            List<string> takenExternalSkills = isCurrent && CurrentChat?.Id == chatId
                ? [.. _pendingExternalSkillInjections]
                : [];
            if (session.Capabilities.CanWithdrawSteer)
            {
                pending.Withdraw = async () =>
                {
                    var withdrawal = await WithdrawFromSessionAsync(activeChat,
                        () => session.WithdrawSteerAsync(sessionMessageId, sendOptions.Prompt));
                    if (withdrawal.Removed)
                        RestorePromptAdditions(chatId, takenSkills, takenExternalSkills, jobsWereStale);
                    return withdrawal;
                };
            }
            if (takenExternalSkills.Count > 0)
                ClearPendingExternalSkillInjections();
            return SteerResult.Submitted;
        }
        catch (Exception ex)
        {
            UnregisterPendingSteer(chatId, messageViewModel);
            SetPendingSteerState(chatId, messageViewModel, MessageSteerState.Failed);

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
        string? remoteRequestId,
        List<ChatReference>? referencedChats,
        MessageReply? replyTo = null,
        List<MessageComment>? comments = null,
        Guid? senderChatId = null)
    {
        if (queuedMessage is not null || explicitAttachmentPaths is null)
        {
            return QueueBusySendPrompt(chatId, prompt, queuedMessage, authorOverride, remoteRequestId,
                referencedChats: referencedChats, replyTo: replyTo, comments: comments, senderChatId: senderChatId);
        }

        // QueueBusySendPrompt intentionally snapshots the desktop composer. Present only the
        // explicitly supplied steering attachments while it materializes the queued message, then
        // restore the desktop draft synchronously. An explicit empty collection is how remote
        // steering says "no attachments"; it must never consume files staged in the local composer.
        var pendingAttachmentPaths = PendingAttachments.ToList();
        try
        {
            ReplacePendingAttachments(explicitAttachmentPaths);
            return QueueBusySendPrompt(chatId, prompt, queuedMessage, authorOverride, remoteRequestId,
                referencedChats: referencedChats, replyTo: replyTo, comments: comments, senderChatId: senderChatId);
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
    internal async Task<bool> SteerExternalMessageAsync(
        Chat targetChat, string prompt, string author, string? requestId = null, List<ChatReference>? referencedChats = null,
        MessageReply? replyTo = null, List<MessageComment>? comments = null)
    {
        ArgumentNullException.ThrowIfNull(targetChat);
        if (CurrentChat?.Id != targetChat.Id)
            throw new InvalidOperationException("The target chat must be active before it can be steered.");

        // A failed attempt is already in the transcript. Don't restore it to the phone's composer.
        return await SteerManagedMessageAsync(targetChat, prompt, author, requestId, referencedChats, replyTo, comments)
               != SteerResult.Rejected;
    }

    internal Task<SteerResult> SteerManagedMessageAsync(
        Chat targetChat, string prompt, string author, string? requestId = null, List<ChatReference>? referencedChats = null,
        MessageReply? replyTo = null, List<MessageComment>? comments = null, Guid? senderChatId = null) =>
        SteerActiveTurnAsync(
            targetChat,
            prompt,
            consumeComposerPrompt: false,
            queuedMessage: null,
            authorOverride: author,
            explicitAttachmentPaths: [],
            remoteRequestId: requestId,
            referencedChats: referencedChats,
            replyTo: replyTo,
            comments: comments,
            senderChatId: senderChatId);

    internal enum StopAndSendResult { Failed, Queued, Stopped }

    internal async Task<StopAndSendResult> StopAndSendExternalMessageAsync(
        Chat targetChat,
        string prompt,
        string author,
        string? remoteDeviceId = null,
        string? remoteRequestId = null,
        CancellationToken cancellationToken = default,
        ChatRunOptions runOptions = ChatRunOptions.None,
        List<ChatReference>? referencedChats = null,
        MessageReply? replyTo = null,
        List<MessageComment>? comments = null,
        string? onlyForQuestionId = null)
    {
        ArgumentNullException.ThrowIfNull(targetChat);
        if (CurrentChat?.Id != targetChat.Id)
            throw new InvalidOperationException("The target chat must be active before it can be stopped.");
        if (BlockComposerSend(targetChat, prompt, runOptions, consumeComposerPrompt: false))
            return StopAndSendResult.Failed;

        var saveReceipt = !string.IsNullOrWhiteSpace(remoteDeviceId) && !string.IsNullOrWhiteSpace(remoteRequestId);
        var previousDeviceId = targetChat.LastRemoteDeviceId;
        var previousRequestId = targetChat.LastRemoteRequestId;
        var previousDraftRunOptions = targetChat.DraftRunOptions;
        var clearedDraftRunOptions = remoteDeviceId is not null
            && runOptions != ChatRunOptions.None && previousDraftRunOptions == runOptions;
        if (saveReceipt)
        {
            targetChat.LastRemoteDeviceId = remoteDeviceId;
            targetChat.LastRemoteRequestId = remoteRequestId;
        }
        if (clearedDraftRunOptions)
            targetChat.DraftRunOptions = ChatRunOptions.None;

        var queuedMessage = CreateQueuedBusySend(
            targetChat.Id, prompt, author, explicitAttachmentPaths: [], remoteRequestId: remoteRequestId,
            runOptions: runOptions, referencedChats: referencedChats, replyTo: replyTo, comments: comments);
        void UndoSend()
        {
            if (saveReceipt && targetChat.LastRemoteDeviceId == remoteDeviceId && targetChat.LastRemoteRequestId == remoteRequestId)
            {
                targetChat.LastRemoteDeviceId = previousDeviceId;
                targetChat.LastRemoteRequestId = previousRequestId;
            }
            if (clearedDraftRunOptions && targetChat.DraftRunOptions == ChatRunOptions.None)
                targetChat.DraftRunOptions = previousDraftRunOptions;
            if (queuedMessage is not null)
                RemoveQueuedBusySend(targetChat.Id, queuedMessage);
        }

        if (queuedMessage is null)
        {
            UndoSend();
            return StopAndSendResult.Failed;
        }

        if (saveReceipt)
        {
            try
            {
                _dataStore.MarkChatChanged(targetChat);
                await _dataStore.SaveChatAsync(targetChat, cancellationToken).ConfigureAwait(true);
                await _dataStore.SaveAsync(cancellationToken).ConfigureAwait(true);
            }
            catch
            {
                UndoSend();
                throw;
            }

            // The account or model can change during the save. The phone keeps a rejected draft;
            // remove the saved receipt too so a retry isn't mistaken for an accepted message.
            if (BlockComposerSend(targetChat, prompt, runOptions, consumeComposerPrompt: false))
            {
                UndoSend();
                await _dataStore.SaveChatAsync(targetChat).ConfigureAwait(true);
                return StopAndSendResult.Failed;
            }
        }
        if (clearedDraftRunOptions && !IsEditingMessage)
            OnPropertyChanged(nameof(ComposerRunOptions));

        // Only make the message eligible for an idle drain after its receipt is durable.
        if (!_queuedBusySendPrompts.TryGetValue(targetChat.Id, out var pending))
            _queuedBusySendPrompts[targetChat.Id] = pending = [];
        pending.Add(queuedMessage);

        // The save can outlast the question or even the turn. Only an explicit Stop & send can
        // interrupt other work. Recheck delivery here in case the idle drain already ran.
        var canStop = onlyForQuestionId is null
            ? IsChatRuntimeActive(targetChat.Id)
            : GetInterruptibleQuestionId(targetChat) == onlyForQuestionId;
        if (!canStop)
        {
            queuedMessage.RequiresFreshTurn = true;
            ScheduleQueuedBusySendDrain(targetChat.Id);
            return StopAndSendResult.Queued;
        }

        if (HasPendingQuestion(targetChat.Id))
            MoveQueuedBusySendToFront(targetChat.Id, queuedMessage);
        else if (!CanInterruptQueuedSendNowImmediately(targetChat.Id))
        {
            GetOrCreateRuntimeState(targetChat.Id).SendQueuedNowWhenTurnStarts = true;
            return StopAndSendResult.Queued;
        }

        var error = await StopGenerationInternal(targetChat, resolvePendingSteersAsFailed: true);
        return error is null ? StopAndSendResult.Stopped : StopAndSendResult.Failed;
    }

    private void RequeueMaterializedSteer(
        Guid chatId,
        string prompt,
        ChatMessage userMessage,
        ChatMessageViewModel messageViewModel)
    {
        UnregisterPendingSteer(chatId, messageViewModel);
        SetPendingSteerState(chatId, messageViewModel, MessageSteerState.Queued);
        messageViewModel.CanSendNowWhenQueued = true;

        // The message has already been inserted into the transcript and owns the consumed attachment
        // payload. Passing it as `existing` preserves that instance and restores it to the queue front.
        QueueBusySendPrompt(chatId, prompt, userMessage);
        if (CurrentChat is { } chat && chat.Id == chatId && CanStartTurnOnReadySession(chat, AcceptedTurnModel(chat, userMessage)))
            ScheduleQueuedBusySendDrain(chatId);
    }

    /// <summary>
    /// Verifies that the chat's cached session has no pending invalidation/reconfiguration blocking
    /// reuse and that the chat's selected model is allowed under the current <c>UseBYOKOnly</c> policy.
    /// </summary>
    internal bool IsCachedSessionReadyForUse(Guid chatId, string? requestedModel = null)
    {
        // A ready background session can apply a same-ID refresh before the next send, unless its work would end with it.
        // Busy turns and pending invalidations must wait.
        if (HasPendingSessionRefresh(chatId)
            && (_pendingSessionInvalidations.Contains(chatId)
                || IsAssistantBusy(chatId)
                || !IsChatRuntimeActive(chatId)
                || CachedSession(chatId) is { Capabilities.KeepsWorkOnReopen: false }))
            return false;

        var chat = CurrentChat;
        if (chat is null || chat.Id != chatId)
            chat = _dataStore.Data.Chats.FirstOrDefault(c => c.Id == chatId);
        if (chat is null || AgentRuntimeRegistry.Moves(chat, requestedModel))
            return false;

        var selectedModel = requestedModel ?? ResolveSelectedModelForChat(chat);
        if (_runtimeStates.TryGetValue(chatId, out var runtime))
        {
            if (runtime.ProviderSettingsVersion is { } version && (version != _providerSettingsVersion
                || runtime.SessionDisableGitHubCapi != _dataStore.Data.Settings.UseBYOKOnly))
                return false;

            if (runtime.RegisteredByokModelIds is { } registered
                && ByokConfigHelper.IsByokModel(selectedModel))
            {
                var route = ResolveModelRouteForChat(selectedModel);
                if (route.IsByok && !registered.Contains(route.ByokModel!.Id))
                    return false;
            }
        }

        return !IsModelBlockedByByokOnlyFlag(selectedModel);
    }

    /// <summary>
    /// True when the currently executing turn is running on a different provider than the chat's
    /// selected model (for example, a Copilot turn is still in progress after the user picked a
    /// BYOK model mid-reply, whose switch is deferred until the turn ends). Steering in that state
    /// would send the new message to the old provider, so callers must queue it for the next turn.
    /// </summary>
    private bool HasRunningTurnProviderMismatch(Chat chat, ChatRuntimeState runtime, string? requestedModel = null)
    {
        var selectedRoute = ResolveModelRouteForChat(requestedModel ?? ResolveSelectedModelForChat(chat));

        if (!string.IsNullOrWhiteSpace(runtime.ActiveModelId))
        {
            var activeRoute = ResolveModelRouteForChat(runtime.ActiveModelId);
            return !activeRoute.HasSameProviderAs(selectedRoute);
        }

        // A model switch is deferred behind the running turn and we don't know the running
        // turn's provider — fail closed and queue instead of steering into an unknown provider.
        return runtime.PendingModelSwitch is not null;
    }

    private PendingSteer RegisterPendingSteer(Guid chatId, ChatMessageViewModel message)
    {
        if (!_pendingSteerConfirmations.TryGetValue(chatId, out var pendingMessages))
        {
            pendingMessages = [];
            _pendingSteerConfirmations[chatId] = pendingMessages;
        }

        var pending = new PendingSteer(message);
        pendingMessages.Add(pending);
        return pending;
    }

    private void UnregisterPendingSteer(Guid chatId, ChatMessageViewModel message)
    {
        if (!_pendingSteerConfirmations.TryGetValue(chatId, out var pendingMessages))
            return;

        // By message: taking another steer back rebuilds the transcript's view models.
        pendingMessages.RemoveAll(pending => ReferenceEquals(pending.Message.Message, message.Message));
        if (pendingMessages.Count == 0)
            _pendingSteerConfirmations.Remove(chatId);
    }

    /// <summary>
    /// Marks the steer the session just read as steered: the one its echo names, or, while a steer's send hasn't
    /// returned its id, the oldest such steer. An echo naming none of them confirms nothing.
    /// </summary>
    private void ConfirmPendingSteer(Guid chatId, string? sessionMessageId)
    {
        if (!_pendingSteerConfirmations.TryGetValue(chatId, out var pendingMessages)
            || pendingMessages.Count == 0)
        {
            return;
        }

        // A runtime that doesn't name the message reads its steers in the order they were sent.
        var index = sessionMessageId is null
            ? 0
            : pendingMessages.FindIndex(pending => pending.SessionMessageId == sessionMessageId);
        if (index < 0)
            index = pendingMessages.FindIndex(pending => pending.SessionMessageId is null);
        if (index < 0)
            return;

        var message = pendingMessages[index].Message;
        pendingMessages.RemoveAt(index);
        if (pendingMessages.Count == 0)
            _pendingSteerConfirmations.Remove(chatId);

        SetPendingSteerState(chatId, message, MessageSteerState.Steered);
    }

    private void ResolvePendingSteersAsDelivered(Guid chatId)
        => ResolvePendingSteers(chatId, MessageSteerState.Steered);

    private void ResolvePendingSteersAsFailed(Guid chatId)
        => ResolvePendingSteers(chatId, MessageSteerState.Failed);

    private void ResolvePendingSteers(Guid chatId, MessageSteerState resolvedState)
    {
        if (!_pendingSteerConfirmations.Remove(chatId, out var pendingMessages))
            return;

        foreach (var pending in pendingMessages)
            SetPendingSteerState(chatId, pending.Message, resolvedState);
    }

    private void SetPendingSteerState(Guid chatId, ChatMessageViewModel pending, MessageSteerState state)
    {
        var message = ResolveQueuedViewModel(pending.Message) ?? pending;
        if (message.SteerState != MessageSteerState.Steering)
            return;
        message.SteerState = state;
        if (state != MessageSteerState.Steered || !_runtimeStates.TryGetValue(chatId, out var runtime))
            return;
        runtime.IncludeSteer(message.Message);
        // Read, it joins the job run or update it went into, as a message sent into one that can't be taken back does
        // at once: the run is decided and the chat moves up the list.
        if (runtime.BackgroundTurn is not null && runtime.Chat is { } chat)
            QueueSaveChat(chat, saveIndex: true, touchIndex: true);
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

    internal string? GetInterruptibleQuestionId(Chat chat)
        => !chat.IsPaused && !HasPendingPermissionRequest(chat.Id)
           && (!_runtimeStates.TryGetValue(chat.Id, out var runtime) || !runtime.IsStopping)
            ? GetPendingQuestions(chat.Id).OnlyId
            : null;

    private bool CanInterruptQueuedSendNowImmediately(Guid chatId)
        => HasPendingQuestion(chatId)
           || _runtimeStates.TryGetValue(chatId, out var runtime)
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

    /// <summary>
    /// Takes back a message still on its way into the running reply, before the agent reads it, without
    /// interrupting the reply. Cancel drops it, Queue sends it after the reply, and Edit puts it back in its chat's
    /// composer, never in the queue. The session hands a steer back only until its next step reads it; one that
    /// already started a turn comes back only by stopping that turn, which the session then removes.
    /// </summary>
    internal async Task<SteerWithdrawal> WithdrawPendingSteerAsync(ChatMessage message, PendingSteerAction action)
    {
        // Edit needs the composer, which an edit of an earlier message holds, as for the queue's own Edit.
        if (CurrentChat is not { } chat
            || (action is PendingSteerAction.Edit && IsEditingMessage)
            || !chat.Messages.Contains(message)
            || !(message.SteerDelivery is MessageSteerState.Steering
                 || (message.SteerDelivery is MessageSteerState.Queued
                     && message.CanSendNowWhenQueued
                     && IsQueuedBusySend(chat.Id, message))))
            return SteerWithdrawal.NotTaken;

        if (message.SteerDelivery is MessageSteerState.Steering)
        {
            var pending = _pendingSteerConfirmations.GetValueOrDefault(chat.Id)
                ?.Find(steer => ReferenceEquals(steer.Message.Message, message));
            QueueWithdrawMessageResult withdrawal;
            try
            {
                if (pending?.Withdraw is not { } withdraw)
                    return SteerWithdrawal.NotTaken;
                withdrawal = await withdraw();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Steer] Withdraw failed for chat {chat.Id}: {ex.Message}");
                return SteerWithdrawal.NotTaken;
            }

            if (!withdrawal.Removed)
            {
                // Read before the session got the request: its echo confirms it as ever.
                if (!withdrawal.Interrupted)
                    return SteerWithdrawal.NotTaken;

                // The turn it started stopped, but the reply had read it first, so it stays in that turn.
                UnregisterPendingSteer(chat.Id, pending.Message);
                SetPendingSteerState(chat.Id, pending.Message, MessageSteerState.Steered);
                return SteerWithdrawal.ReplyStopped;
            }

            UnregisterPendingSteer(chat.Id, pending.Message);
        }

        RemoveQueuedBusySend(chat.Id, message);
        QueueSaveChat(chat, saveIndex: true);
        ChatUpdated?.Invoke();
        if (action is PendingSteerAction.Edit)
        {
            ReturnToComposer(chat, message);
        }
        else if (action is PendingSteerAction.Queue)
        {
            AddWaitingSend(chat, message);
            if (CanStartTurnOnReadySession(chat))
                ScheduleQueuedBusySendDrain(chat.Id);
        }

        return SteerWithdrawal.Taken;
    }

    /// <summary>
    /// Puts a steer taken back to be changed in its chat's composer, as the queue's Edit does. One whose chat the
    /// user left, or is leaving, while it was being taken back waits for that chat to show again; it is never queued
    /// or sent.
    /// </summary>
    private void ReturnToComposer(Chat chat, ChatMessage message)
    {
        if (!_returnedSteers.TryGetValue(chat.Id, out var waiting))
            _returnedSteers[chat.Id] = waiting = [];
        waiting.Add(message);
        if (RestoreReturnedSteers(chat))
            FocusComposerAtEndRequested?.Invoke();
    }

    /// <summary>Gives a chat whose composer shows the steers taken back for it while it didn't.</summary>
    private bool RestoreReturnedSteers(Chat chat)
    {
        // A chat being left stays current until the next one shows, but its draft has already been put aside.
        if (CurrentChat?.Id != chat.Id || _suggestionDisplayChatId != chat.Id || IsEditingMessage
            || !_returnedSteers.Remove(chat.Id, out var waiting))
            return false;

        // Each goes in front of what the composer holds, so the oldest goes last to end up first.
        for (var index = waiting.Count - 1; index >= 0; index--)
            PutBackInComposer(waiting[index]);
        return true;
    }

    /// <summary>
    /// Asks the session for a steer back. One that already started a turn comes back only by interrupting that
    /// turn, and its abort can arrive before the answer, so an abort while the answer is out waits for it
    /// (<see cref="AfterSteerWithdrawalAnswers"/>): it is the user's stop only when the answer says taking the steer
    /// back interrupted that same turn, and otherwise takes the path any abort does. Removing that turn as well
    /// leaves nothing to continue, so the queue goes on after it.
    /// </summary>
    private async Task<QueueWithdrawMessageResult> WithdrawFromSessionAsync(
        Chat chat, Func<Task<QueueWithdrawMessageResult>> withdraw)
    {
        var runtime = GetOrCreateRuntimeState(chat.Id);
        long turn;
        lock (runtime)
        {
            runtime.SteerWithdrawalsInFlight++;
            turn = runtime.LifecycleTurnSequence;
        }

        QueueWithdrawMessageResult? withdrawal = null;
        try
        {
            return withdrawal = await withdraw();
        }
        finally
        {
            List<Action>? held = null;
            bool interruptedThisTurn;
            lock (runtime)
            {
                runtime.SteerWithdrawalsInFlight--;
                interruptedThisTurn = withdrawal?.Interrupted == true && runtime.LifecycleTurnSequence == turn;
                if (interruptedThisTurn)
                    runtime.ManualStopRequested = true;
                if (runtime.SteerWithdrawalsInFlight == 0)
                    (held, runtime.HeldAbortHandling) = (runtime.HeldAbortHandling, null);
            }

            if (interruptedThisTurn && withdrawal!.Removed)
                SetUnfinishedTurn(chat, UnfinishedChatTurn.None);

            // The turn's end, in the order it arrived, after what happens to the steer.
            foreach (var handle in held ?? [])
                Dispatcher.UIThread.Post(handle);
        }
    }

    private static bool IsTakingBackSteer(ChatRuntimeState runtime)
    {
        lock (runtime)
            return runtime.SteerWithdrawalsInFlight > 0;
    }

    /// <summary>
    /// Runs the handling of an aborted turn, or, while a steer is being taken back, holds it until the answer comes:
    /// only that answer tells an abort that taking the steer back caused from one the runtime had for its own reasons.
    /// </summary>
    private static void AfterSteerWithdrawalAnswers(ChatRuntimeState runtime, bool aborted, Action handle)
    {
        if (aborted)
        {
            lock (runtime)
            {
                if (runtime.SteerWithdrawalsInFlight > 0)
                {
                    (runtime.HeldAbortHandling ??= []).Add(handle);
                    return;
                }
            }
        }

        handle();
    }

    /// <summary>
    /// Gives a steer taken back unread what its prompt used up once (skills added since the last message,
    /// the background jobs note), so the next message carries them, minus skills deselected since.
    /// </summary>
    private void RestorePromptAdditions(
        Guid chatId, List<Guid> skills, List<string> externalSkills, bool jobsWereStale)
    {
        if (CurrentChat?.Id == chatId)
        {
            _pendingSkillInjections.AddRange(skills.Except(_pendingSkillInjections));
            _pendingExternalSkillInjections.AddRange(
                externalSkills.Except(_pendingExternalSkillInjections, StringComparer.OrdinalIgnoreCase));
            PrunePendingSkillInjections();
        }

        if (jobsWereStale)
            _staleBackgroundJobPromptChats.Add(chatId);
    }
}
