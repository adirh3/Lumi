using System.Threading.Tasks;
using Lumi.Localization;
using Lumi.Models;

using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.ViewModels;

/// <summary>
/// What the phone does with the desktop's queue. Each adapter acts on the queue exactly as the
/// desktop's own queue actions do, so the queue keeps its desktop lifetime and behavior, and the
/// phone hears that an action worked only once its change to the queue is saved.
/// </summary>
public partial class ChatViewModel
{
    /// <summary>A chat's queued messages, oldest first, as the phone lists them.</summary>
    internal IReadOnlyList<ChatMessage> GetWaitingSends(Guid chatId)
        => _waitingSends.TryGetValue(chatId, out var waiting) ? waiting : [];

    /// <summary>The reply is still running, so a phone message queued now waits for it.</summary>
    internal bool CanQueueExternalMessage(Chat chat) =>
        !chat.IsPaused && IsChatRuntimeActive(chat.Id) && !CanStartTurnOnReadySession(chat);

    /// <summary>
    /// Adds a phone message to the queue without consuming the desktop draft, and saves the queue with it
    /// before it counts as queued, as Add to queue does here. A strategy the phone chose from the chat's
    /// draft goes with the message and leaves the draft, as a phone send does. Returns why it wasn't
    /// queued, or null. Nothing sends the message before its save settles (see <see cref="BeginQueueChange"/>).
    /// If the save fails it comes back out, so the phone keeps it, with its files and strategy, instead of the
    /// PC holding it where a restart would lose it; unless another save that held it landed meanwhile and can't
    /// be undone, which keeps it here instead (see <see cref="TakeBackUnsavedExternalSendAsync"/>).
    /// </summary>
    internal async Task<string?> QueueExternalMessageAsync(
        Chat chat,
        string prompt,
        string author,
        string? remoteRequestId = null,
        ChatRunOptions runOptions = ChatRunOptions.None)
    {
        ArgumentNullException.ThrowIfNull(chat);
        if (BlockSendForByokOnly(chat, ResolveSelectedModelForChat(chat), prompt, consumeComposerPrompt: false)
            || BuildQueuedSend(chat, prompt, author, explicitAttachmentPaths: [], runOptions) is not { } message)
        {
            return Loc.Remote_MessageStartFailed;
        }

        message.RemoteRequestId = remoteRequestId;
        if (!_waitingSends.TryGetValue(chat.Id, out var waiting))
            _waitingSends[chat.Id] = waiting = [];
        waiting.Add(message);
        PersistWaitingSends(chat);
        SyncQueuedSends();
        BeginQueueChange(chat.Id);
        try
        {
            if (!await SaveQueueAsync(chat, showUnsaved: false) && await TakeBackUnsavedExternalSendAsync(chat, message))
                return Loc.Get("Remote_QueuedMessageNotSaved");
        }
        finally
        {
            EndQueueChange(chat.Id);
        }

        if (runOptions != ChatRunOptions.None && chat.DraftRunOptions == runOptions)
            SetPersistedDraftRunOptions(chat, ChatRunOptions.None);
        return null;
    }

    /// <summary>
    /// Takes back a phone message whose save failed, from wherever it is by now: the queue, or the transcript, where
    /// a Pause during the save held it, with a save of its own. True once no saved copy of it is left either, as the
    /// chat is saved without it behind every save that could hold it; only then may the phone keep it. If that save
    /// fails too while one that held it landed (Pause's, say), a restart would bring it back, so it goes back where it
    /// was and stays queued here: false, as when the PC moved it on itself meanwhile (Edit or Remove here), which
    /// saves before it counts.
    /// </summary>
    private async Task<bool> TakeBackUnsavedExternalSendAsync(Chat chat, ChatMessage message)
    {
        var queuedAt = _waitingSends.TryGetValue(chat.Id, out var waiting) ? waiting.IndexOf(message) : -1;
        var heldAt = queuedAt < 0 && _queuedBusySendPrompts.TryGetValue(chat.Id, out var held) ? held.IndexOf(message) : -1;
        List<ChatMessage> followers = [];
        ChatMessageViewModel? shown = null;
        if (queuedAt >= 0)
        {
            RemoveWaitingSend(chat.Id, message);
            PersistWaitingSends(chat);
        }
        else if (heldAt >= 0)
        {
            // What it goes back in front of, should it have to: what followed it in the transcript, the messages held
            // after it among them.
            followers = [.. chat.Messages.SkipWhile(candidate => !ReferenceEquals(candidate, message)).Skip(1)];
            shown = ResolveQueuedViewModel(message);
            RemoveQueuedBusySend(chat.Id, message);
        }
        else
        {
            return false;
        }

        SyncQueuedSends();
        if (await SaveQueueAsync(chat, showUnsaved: false))
            return true;

        bool saved;
        try
        {
            saved = await _dataStore.IsMessageSavedAsync(chat, message.Id);
        }
        catch (Exception error)
        {
            // Unknown, so it stays here rather than the phone keeping a message a restart might bring back.
            System.Diagnostics.Trace.TraceWarning($"[Queue] Reading whether {message.Id} is saved failed: {error}");
            saved = true;
        }

        if (!saved)
            return true;

        if (queuedAt >= 0)
        {
            ReturnToQueue(chat, message, queuedAt);
            return false;
        }

        // Held as before, in its place, and written again by the next save, whatever saves ran meanwhile.
        if (!_queuedBusySendPrompts.TryGetValue(chat.Id, out var deferred))
            _queuedBusySendPrompts[chat.Id] = deferred = [];
        deferred.Insert(Math.Min(heldAt, deferred.Count), message);
        ReturnHeldSendToTranscript(chat, message, followers, shown);
        SyncQueuedSends();
        return false;
    }

    /// <summary>
    /// Puts a held message back in the transcript where it was: in front of the first message that followed it and is
    /// still there, so the transcript keeps its held messages in the order they will be sent. A save keeps it where it
    /// was stored, ahead of them, and a restart holds them in that order; appended, it would be stored, and held after a
    /// restart, behind them. On screen it gets back the bubble the transcript still shows for it.
    /// </summary>
    private void ReturnHeldSendToTranscript(
        Chat chat, ChatMessage message, List<ChatMessage> followers, ChatMessageViewModel? shown)
    {
        var at = chat.Messages.FindIndex(followers.Contains);
        chat.Messages.Insert(at < 0 ? chat.Messages.Count : at, message);
        if (CurrentChat?.Id == chat.Id)
        {
            var shownAt = 0;
            while (shownAt < Messages.Count && !followers.Contains(Messages[shownAt].Message))
                shownAt++;
            Messages.Insert(shownAt, shown ?? new ChatMessageViewModel(message));
        }

        message.MarkChanged();
        QueueSaveChat(chat, saveIndex: false);
        ChatUpdated?.Invoke();
    }

    /// <summary>The queued message with this id, while it still waits here.</summary>
    internal ChatMessage? FindWaitingSend(Guid chatId, Guid messageId)
        => _waitingSends.TryGetValue(chatId, out var waiting)
            ? waiting.Find(message => message.Id == messageId)
            : null;

    /// <summary>
    /// Takes out a queued message another device chose to remove, or to edit there, saving the queue
    /// without it first, as Remove and Edit do here. False when it isn't queued here, or when the save
    /// failed, which leaves it in its place and says so in the queue.
    /// </summary>
    internal async Task<bool> RemoveWaitingSendByIdAsync(Chat chat, Guid messageId)
        => FindWaitingSend(chat.Id, messageId) is { } message && await TakeOutOfQueueAsync(chat, message) >= 0;

    /// <summary>
    /// Steers a queued message another device chose to send now, as Steer now does here, which saves its
    /// move out of the queue first; the chat must be open here. True once the message has left the queue.
    /// </summary>
    internal async Task<bool> SteerWaitingSendNowAsync(Chat chat, Guid messageId)
    {
        if (CurrentChat?.Id != chat.Id || FindWaitingSend(chat.Id, messageId) is not { } message)
            return false;

        await SteerQueuedSendNowAsync(message);
        return FindWaitingSend(chat.Id, messageId) is null;
    }
}
