using System.Threading.Tasks;
using Lumi.Models;

using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.ViewModels;

/// <summary>
/// What the phone does with the desktop's queue. Each adapter acts on the queue exactly as the
/// desktop's own queue actions do, so the queue keeps its desktop lifetime and behavior.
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
    /// Adds a phone message to the queue without consuming the desktop draft. A strategy the phone
    /// chose from the chat's draft goes with the message and leaves the draft, as a phone send does.
    /// </summary>
    internal bool QueueExternalMessage(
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
            return false;
        }

        message.RemoteRequestId = remoteRequestId;
        if (!_waitingSends.TryGetValue(chat.Id, out var waiting))
            _waitingSends[chat.Id] = waiting = [];
        waiting.Add(message);
        if (runOptions != ChatRunOptions.None && chat.DraftRunOptions == runOptions)
            SetPersistedDraftRunOptions(chat, ChatRunOptions.None);
        SyncQueuedSends();
        return true;
    }

    /// <summary>The queued message with this id, while it still waits here.</summary>
    internal ChatMessage? FindWaitingSend(Guid chatId, Guid messageId)
        => _waitingSends.TryGetValue(chatId, out var waiting)
            ? waiting.Find(message => message.Id == messageId)
            : null;

    /// <summary>Drops a queued message another device chose to remove.</summary>
    internal bool RemoveWaitingSendById(Guid chatId, Guid messageId)
    {
        if (FindWaitingSend(chatId, messageId) is not { } message || !RemoveWaitingSend(chatId, message))
            return false;

        SyncQueuedSends();
        return true;
    }

    /// <summary>
    /// Steers a queued message another device chose to send now, as Steer now does here; the chat must
    /// be open here. True once the message has left the queue.
    /// </summary>
    internal async Task<bool> SteerWaitingSendNowAsync(Chat chat, Guid messageId)
    {
        if (CurrentChat?.Id != chat.Id || FindWaitingSend(chat.Id, messageId) is not { } message)
            return false;

        await SteerQueuedSendNowAsync(message);
        return FindWaitingSend(chat.Id, messageId) is null;
    }
}
