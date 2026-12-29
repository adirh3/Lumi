using System.Threading.Tasks;
using Lumi.Models;
using Lumi.Services;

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
        => _dataStore.FindChat(chatId) is { } chat ? ChatQueue.Visible(chat) : [];

    internal bool CanQueueChatUpdate(Chat chat) =>
        ChatStrategies.HasBackgroundInbox(_dataStore, chat) && (chat.IsPaused || HasUnfinishedSession(chat)
            || IsExternalSendReserved(chat.Id) || WaitsForSessionIdle(chat) || ChatQueue.Next(chat) is not null || CanQueueExternalMessage(chat)
            || HasActiveSessionConfigurationConflict(chat));

    /// <summary>Queue behind an accepted send or live reply, or join activities waiting for Resume.</summary>
    internal bool CanQueueExternalMessage(Chat chat)
    {
        if (chat.IsPaused)
            return false;
        lock (_externalSendReservationLock)
            if (_externalSendReservations.GetValueOrDefault(chat.Id)?.IsSavingReceipt == true)
                return true;
        return ChatQueue.Next(chat)?.Activity is not null || HasWorkSendsWaitFor(chat.Id) && !CanStartTurnOnReadySession(chat);
    }

    /// <summary>
    /// Adds a message from a phone or another chat without consuming the desktop draft. A strategy the phone
    /// chose from the chat's draft goes with the message and leaves the draft, as a phone send does.
    /// </summary>
    internal bool QueueExternalMessage(
        Chat chat,
        string prompt,
        string author,
        string? remoteRequestId = null,
        ChatRunOptions runOptions = ChatRunOptions.None,
        List<ChatReference>? referencedChats = null,
        MessageReply? replyTo = null,
        List<MessageComment>? comments = null,
        Guid? senderChatId = null)
    {
        ArgumentNullException.ThrowIfNull(chat);
        if (BlockSendForByokOnly(chat, ResolveSelectedModelForChat(chat), prompt, consumeComposerPrompt: false)
            || BuildQueuedSend(chat, prompt, author, explicitAttachmentPaths: [], runOptions, referencedChats, replyTo, comments)
                is not { } message)
        {
            return false;
        }

        message.RemoteRequestId = remoteRequestId;
        message.SenderChatId = senderChatId;
        ApplyDelivery(chat, message);
        AddWaitingSend(chat, message);
        if (runOptions != ChatRunOptions.None && chat.DraftRunOptions == runOptions)
            SetPersistedDraftRunOptions(chat, ChatRunOptions.None);
        return true;
    }

    /// <summary>The queued message with this id, while it still waits here.</summary>
    internal ChatMessage? FindWaitingSend(Guid chatId, Guid messageId)
        => _dataStore.FindChat(chatId)?.WaitingSends.Find(message => message.Activity is null && message.Id == messageId);

    /// <summary>Drops a queued message another device chose to remove.</summary>
    internal bool RemoveWaitingSendById(Guid chatId, Guid messageId)
    {
        if (_dataStore.Data.Chats.Find(chat => chat.Id == chatId) is not { } chat
            || chat.WaitingSends.RemoveAll(message => message.Activity is null && message.Id == messageId) == 0)
            return false;

        SaveWaitingSends(chat);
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
