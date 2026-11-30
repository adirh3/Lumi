using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;

using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.ViewModels;

/// <summary>A message queued to be sent once Lumi's reply finishes, shown above the composer.</summary>
public sealed partial class QueuedSendItem : ObservableObject
{
    internal QueuedSendItem(ChatMessage message, ChatViewModel owner)
    {
        Message = message;
        Text = string.Join(' ', message.Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        SteerNowCommand = new AsyncRelayCommand(() => owner.SteerQueuedSendNowAsync(message));
        EditCommand = new AsyncRelayCommand(() => owner.EditQueuedSendAsync(message));
        RemoveCommand = new AsyncRelayCommand(() => owner.RemoveQueuedSendAsync(message));
    }

    internal ChatMessage Message { get; }

    /// <summary>The message on one line.</summary>
    public string Text { get; }

    /// <summary>Its place in the queue, from 1: the order the messages will be sent in.</summary>
    [ObservableProperty]
    private int _position;

    public int AttachmentCount => Message.Attachments.Count;

    public bool HasAttachments => AttachmentCount > 0;
    public bool CanSteerNow => Message.RunOptions == ChatRunOptions.None;

    public IAsyncRelayCommand SteerNowCommand { get; }

    public IAsyncRelayCommand EditCommand { get; }

    public IAsyncRelayCommand RemoveCommand { get; }
}

public partial class ChatViewModel
{
    // Messages queued to follow the running reply, per chat. They wait above the composer rather than in
    // the transcript, so the reply that is still streaming never shows beneath them; each one enters the
    // transcript when it is sent, as the next turn.
    private readonly Dictionary<Guid, List<ChatMessage>> _waitingSends = new();

    // Chats with an Edit or Remove whose save hasn't settled: the drain doesn't pass them (see TakeOutOfQueueAsync).
    private readonly Dictionary<Guid, int> _unsettledQueueEdits = new();

    // Why a chat's queue couldn't be saved, shown in the queue until a save succeeds or the queue empties.
    private readonly Dictionary<Guid, string> _queueErrors = new();

    /// <summary>The current chat's queued messages, oldest first.</summary>
    public ObservableCollection<QueuedSendItem> QueuedSends { get; } = [];

    public bool HasQueuedSends => QueuedSends.Count > 0;

    /// <summary>Why the current chat's queue couldn't be saved, shown in the queue, which stays on screen once the reply ends.</summary>
    public string? QueueError => CurrentChat is { } chat ? _queueErrors.GetValueOrDefault(chat.Id) : null;

    public bool HasQueueError => QueueError is not null;

    /// <summary>
    /// Queues the draft to be sent after the reply Lumi is writing, instead of steering it into that reply.
    /// When nothing is running it is an ordinary send.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task QueueMessage()
    {
        if (!await FinishVoiceBeforeSendAsync() || _editingUserMessage is not null)
            return;

        var prompt = PromptText?.Trim();
        if (string.IsNullOrWhiteSpace(prompt))
            return;

        // A paused chat already holds every send until it resumes.
        if (CurrentChat is not { } chat
            || chat.IsPaused
            || !IsChatRuntimeActive(chat.Id)
            || CanStartTurnOnReadySession(chat))
        {
            await SendMessageCore(prompt, consumeComposerPrompt: true);
            return;
        }

        if (BlockSendForByokOnly(chat, ResolveSelectedModelForChat(chat), prompt, consumeComposerPrompt: true))
            return;
        if (BlockComposerResearchForModel(chat, DraftRunOptions, ResolveSelectedModelForChat(chat)))
            return;

        QueueComposerDraftAfterReply(chat, prompt);
    }

    private void QueueComposerDraftAfterReply(Chat chat, string prompt)
    {
        var message = BuildQueuedSend(chat, prompt, runOptions: TakeDraftRunOptions());
        if (message is null)
            return;

        if (!_waitingSends.TryGetValue(chat.Id, out var waiting))
            _waitingSends[chat.Id] = waiting = [];
        waiting.Add(message);
        PromptText = "";
        _chatDrafts.Remove(chat.Id);
        PersistWaitingSends(chat);
        QueueSaveChat(chat, saveIndex: false);
        SyncQueuedSends();
    }

    private bool HasWaitingSends(Guid chatId)
        => _waitingSends.TryGetValue(chatId, out var waiting) && waiting.Count > 0;

    private bool HasPendingSends(Guid chatId)
        => _queuedBusySendPrompts.ContainsKey(chatId) || HasWaitingSends(chatId);

    /// <summary>
    /// Takes the oldest queued message and shows it at the end of the transcript, ready to send; the caller saves
    /// the move (<see cref="CommitQueueHandoffAsync"/>) before sending it. Not while an Edit or Remove of the queue
    /// is still being saved, since a failed save puts its message back ahead of the one taken.
    /// </summary>
    private bool TryTakeWaitingSend(Chat chat, out ChatMessage message)
    {
        message = null!;
        if (_unsettledQueueEdits.ContainsKey(chat.Id)
            || !_waitingSends.TryGetValue(chat.Id, out var waiting)
            || waiting.Count == 0)
            return false;

        message = waiting[0];
        RemoveWaitingSend(chat.Id, message);
        EnterTranscript(chat, message, save: false);
        return true;
    }

    private void EnterTranscript(Chat chat, ChatMessage message, bool save = true)
    {
        message.Timestamp = DateTimeOffset.Now;
        message.SteerDelivery = MessageSteerState.Queued;
        message.CanSendNowWhenQueued = false;
        // Written with the transcript in one save, so no save holds the message in both or in neither.
        PersistWaitingSends(chat);
        AddQueuedSendToTranscript(chat, message, save);
        SyncQueuedSends();
    }

    /// <summary>
    /// Saves a queued message's move into the transcript before anything sends it: Copilot must never have a
    /// message the saved queue still holds, or a restart would bring it back to be sent again. If the save fails,
    /// the message goes back to its place in the queue, unsent, and the queue says why.
    /// </summary>
    private async Task<bool> CommitQueueHandoffAsync(Chat chat, ChatMessage message, int position)
    {
        if (!_dataStore.Data.Settings.AutoSaveChats)
            return true;

        try
        {
            await _dataStore.SaveChatAsync(chat);
            SetQueueError(chat.Id, null);
            return true;
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning($"[Queue] Saving the queue of {chat.Id} failed: {error}");
            RemoveQueuedBusySend(chat.Id, message);
            message.IsPendingDelivery = false;
            message.IsPendingPausedSend = false;
            ReturnToQueue(chat, message, position);
            SetQueueError(chat.Id, Loc.Get("Chat_QueueSaveFailed"));
            return false;
        }
    }

    /// <summary>
    /// Puts the chat's queue on the chat as it stands, for the chat's next save to write with its transcript.
    /// Only with Auto-Save Chats on: off, the queue is never written, wherever the chat is saved from.
    /// </summary>
    private void PersistWaitingSends(Chat chat)
    {
        var hasWaiting = _waitingSends.TryGetValue(chat.Id, out var waiting) && waiting.Count > 0;
        chat.QueuedSends = hasWaiting && _dataStore.Data.Settings.AutoSaveChats ? [.. waiting!] : null;
        if (!hasWaiting)
            SetQueueError(chat.Id, null);
        _dataStore.MarkChatChanged(chat);
    }

    /// <summary>
    /// Copilot has taken a message the transcript showed before it got there, so it is saved as sent: a new
    /// turn once its send returns, a steer once the running turn takes it in. Never where a send only ends, so
    /// one cut off on its way is read back Not delivered.
    /// </summary>
    private void MarkTakenByCopilot(Chat chat, ChatMessage? message)
    {
        if (message is not { IsPendingDelivery: true })
            return;

        message.IsPendingDelivery = false;
        QueueSaveChat(chat, saveIndex: false);
    }

    /// <summary>
    /// Reads back, once a run, the messages that were waiting above the composer when Lumi last closed. They
    /// waited on a reply Lumi was writing, so the chat comes back paused with them, whichever surface loaded it
    /// (a job's, the phone's): nothing in it is sent until the person chooses. Resume carries on with the reply
    /// from its saved state and the queue follows it, as after any reply; Cancel task drops the reply and the
    /// queue goes on. Behind a message read back Not delivered they would go ahead of it, so they join it
    /// instead, as when a reply fails.
    /// </summary>
    private void RecoverQueuedSends(Chat chat)
    {
        if (chat.HasRecoveredQueuedSends)
            return;

        chat.HasRecoveredQueuedSends = true;
        if (chat.QueuedSends is not { Count: > 0 } saved)
            return;

        if (!_dataStore.Data.Settings.AutoSaveChats)
        {
            // Saved before Auto-Save Chats was turned off, so the chat has moved on unsaved since: the queue
            // isn't brought back, and the chat's next save forgets it.
            chat.QueuedSends = null;
            return;
        }

        _waitingSends[chat.Id] = [.. saved];
        if (chat.Messages.Any(static message => message is { IsPendingDelivery: true, SteerDelivery: MessageSteerState.Failed }))
            FailWaitingSends(chat.Id);
        else
            PauseForRecoveredQueue(chat);
        SyncQueuedSends();
    }

    private void PauseForRecoveredQueue(Chat chat)
    {
        if (chat.IsPaused)
            return;

        // Without a session there is no reply to carry on with, and Resume just lets the queue go.
        chat.PauseNeedsContinuation = !string.IsNullOrWhiteSpace(chat.CopilotSessionId);
        chat.IsPaused = true;
        if (_runtimeStates.TryGetValue(chat.Id, out var runtime))
        {
            runtime.PauseGate.SetPaused(true);
            RefreshChatPauseState(runtime);
        }
        else if (CurrentChat?.Id == chat.Id)
        {
            NotifyChatPausePropertiesChanged();
        }

        QueueSaveChatIndex(chat);
    }

    private void SetQueueError(Guid chatId, string? error)
    {
        var changed = error is null
            ? _queueErrors.Remove(chatId)
            : _queueErrors.GetValueOrDefault(chatId) != error;
        if (!changed)
            return;

        if (error is not null)
            _queueErrors[chatId] = error;
        if (CurrentChat?.Id == chatId)
        {
            OnPropertyChanged(nameof(QueueError));
            OnPropertyChanged(nameof(HasQueueError));
        }
    }

    private bool RemoveWaitingSend(Guid chatId, ChatMessage message)
    {
        if (!_waitingSends.TryGetValue(chatId, out var waiting) || !waiting.Remove(message))
            return false;

        if (waiting.Count == 0)
            _waitingSends.Remove(chatId);
        return true;
    }

    /// <summary>
    /// Gives up on a chat's queued messages wherever its deferred sends are given up on (an error, a lost
    /// session): each enters the transcript marked "not delivered", so its text is never lost.
    /// </summary>
    private void FailWaitingSends(Guid chatId)
    {
        if (!_waitingSends.Remove(chatId, out var waiting))
            return;

        if (_dataStore.Data.Chats.Find(chat => chat.Id == chatId) is { } owner)
        {
            // All in one save with the queue emptied, so a restart finds each in the queue or in the transcript.
            foreach (var message in waiting)
            {
                EnterTranscript(owner, message, save: false);
                MarkQueuedBusySendFailed(message);
            }

            QueueSaveChat(owner, saveIndex: true, touchIndex: true);
        }

        SyncQueuedSends();
    }

    /// <summary>Drops a deleted chat's queued messages without writing them into it.</summary>
    private void DiscardWaitingSends(Guid chatId)
    {
        _queueErrors.Remove(chatId);
        if (_waitingSends.Remove(chatId))
            SyncQueuedSends();
    }

    /// <summary>
    /// A paused chat holds its sends in the transcript, where they survive a restart; queued messages join
    /// that hold after the sends already deferred, the order they would have been sent in. SetChatPaused saves
    /// them all at once, marked held, with the queue emptied.
    /// </summary>
    private void HoldWaitingSendsForPause(Chat chat)
    {
        if (!_waitingSends.Remove(chat.Id, out var waiting))
            return;

        if (!_queuedBusySendPrompts.TryGetValue(chat.Id, out var deferred))
            _queuedBusySendPrompts[chat.Id] = deferred = [];

        foreach (var message in waiting)
        {
            EnterTranscript(chat, message, save: false);
            deferred.Add(message);
        }
    }

    internal async Task RemoveQueuedSendAsync(ChatMessage message)
    {
        if (CurrentChat is { } chat)
            await TakeOutOfQueueAsync(chat, message);
    }

    /// <summary>
    /// Takes a queued message back into the composer to change it. Whatever the composer already held is
    /// kept after it, so nothing typed is lost; sending again steers or queues it as the user chooses.
    /// The queue is saved without it first, so it can't come back after a restart beside the copy.
    /// </summary>
    internal async Task EditQueuedSendAsync(ChatMessage message)
    {
        if (IsEditingMessage || CurrentChat is not { } chat)
            return;

        var position = await TakeOutOfQueueAsync(chat, message);
        if (position < 0)
            return;

        if (IsEditingMessage || CurrentChat?.Id != chat.Id)
        {
            // The composer moved on while the queue was saved, so the message stays queued rather than
            // landing in another draft.
            ReturnToQueue(chat, message, position);
            ScheduleQueuedBusySendDrain(chat.Id);
            return;
        }

        PromptText = string.IsNullOrWhiteSpace(PromptText)
            ? message.Content
            : message.Content + Environment.NewLine + Environment.NewLine + PromptText;
        foreach (var path in message.Attachments)
            AddAttachment(path);
        PendingReply ??= message.ReplyTo;
        if (message.ReferencedChats is { Count: > 0 } references)
            ReplaceReferencedChats(references.Concat(PeekReferencedChats() ?? []).DistinctBy(static reference => reference.ChatId));
        if (message.RunOptions != ChatRunOptions.None)
            SetDraftRunOptions(message.RunOptions);

        SyncQueuedSends();
        FocusComposerAtEndRequested?.Invoke();
    }

    /// <summary>
    /// Takes a queued message out and saves the queue without it before the caller does anything with it,
    /// so an edited or removed message never comes back after a restart. Returns the place it held, or -1
    /// when it is no longer queued or the save failed, which puts it back where it was and says so in the queue.
    /// </summary>
    private async Task<int> TakeOutOfQueueAsync(Chat chat, ChatMessage message)
    {
        var position = _waitingSends.TryGetValue(chat.Id, out var waiting) ? waiting.IndexOf(message) : -1;
        if (position < 0)
            return -1;

        RemoveWaitingSend(chat.Id, message);
        PersistWaitingSends(chat);
        SyncQueuedSends();
        if (!_dataStore.Data.Settings.AutoSaveChats)
            return position;

        // Until the save settles the drain doesn't pass this queue: a reply ending meanwhile would send the next
        // message, and a failed save would then put this one back behind it.
        _unsettledQueueEdits[chat.Id] = _unsettledQueueEdits.GetValueOrDefault(chat.Id) + 1;
        try
        {
            await _dataStore.SaveChatAsync(chat);
            SetQueueError(chat.Id, null);
            return position;
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning($"[Queue] Saving the queue of {chat.Id} failed: {error}");
            ReturnToQueue(chat, message, position);
            SetQueueError(chat.Id, Loc.Get("Chat_QueueSaveFailed"));
            return -1;
        }
        finally
        {
            var unsettled = _unsettledQueueEdits.GetValueOrDefault(chat.Id) - 1;
            if (unsettled > 0)
                _unsettledQueueEdits[chat.Id] = unsettled;
            else
                _unsettledQueueEdits.Remove(chat.Id);
            // Whatever the reply did meanwhile, the queue carries on from here.
            ScheduleQueuedBusySendDrain(chat.Id);
        }
    }

    private void ReturnToQueue(Chat chat, ChatMessage message, int position)
    {
        if (!_waitingSends.TryGetValue(chat.Id, out var waiting))
            _waitingSends[chat.Id] = waiting = [];
        waiting.Insert(Math.Min(position, waiting.Count), message);
        PersistWaitingSends(chat);
        QueueSaveChat(chat, saveIndex: false);
        SyncQueuedSends();
    }

    /// <summary>Steers a queued message into the running reply now, instead of waiting for it to finish.</summary>
    internal async Task SteerQueuedSendNowAsync(ChatMessage message)
    {
        if (CurrentChat is not { } chat)
            return;

        if (message.RunOptions != ChatRunOptions.None && IsChatRuntimeActive(chat.Id) && !CanStartTurnOnReadySession(chat))
        {
            StatusText = Loc.Get("Composer_RunWaitsForReply");
            return;
        }
        var position = _waitingSends.TryGetValue(chat.Id, out var waiting) ? waiting.IndexOf(message) : -1;
        if (position < 0)
            return;

        RemoveWaitingSend(chat.Id, message);
        // In a paused chat it goes first once the chat resumes, held as Pause holds sends.
        message.IsPendingPausedSend = chat.IsPaused;
        EnterTranscript(chat, message, save: false);
        if (!await CommitQueueHandoffAsync(chat, message, position))
            return;

        if (chat.IsPaused || !IsChatRuntimeActive(chat.Id) || CanStartTurnOnReadySession(chat))
        {
            // The reply already finished: send it next, as it was about to be.
            QueueBusySendPrompt(chat.Id, message.Content, message);
            ScheduleQueuedBusySendDrain(chat.Id);
            return;
        }

        await SteerActiveTurnAsync(chat, message.Content, consumeComposerPrompt: false, message);
    }

    /// <summary>Shows the current chat's queued messages, updating the list in place.</summary>
    private void SyncQueuedSends()
    {
        IReadOnlyList<ChatMessage> waiting = CurrentChat is { } chat && _waitingSends.TryGetValue(chat.Id, out var list)
            ? list
            : [];

        for (var i = QueuedSends.Count - 1; i >= 0; i--)
        {
            if (!waiting.Contains(QueuedSends[i].Message))
                QueuedSends.RemoveAt(i);
        }

        for (var i = 0; i < waiting.Count; i++)
        {
            if (i < QueuedSends.Count && ReferenceEquals(QueuedSends[i].Message, waiting[i]))
                continue;

            QueuedSends.Insert(i, new QueuedSendItem(waiting[i], this));
        }

        for (var i = 0; i < QueuedSends.Count; i++)
            QueuedSends[i].Position = i + 1;

        OnPropertyChanged(nameof(HasQueuedSends));
        OnPropertyChanged(nameof(QueueError));
        OnPropertyChanged(nameof(HasQueueError));
    }
}
