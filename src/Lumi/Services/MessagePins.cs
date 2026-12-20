using System;
using System.Collections.Generic;
using System.Linq;
using Lumi.Models;

namespace Lumi.Services;

/// <summary>
/// Pins on single messages of a chat (<see cref="Chat.PinnedMessages"/>): pinning, unpinning, the one-line preview a
/// pin keeps, and dropping pins whose message is gone. The list stays in the order the messages were pinned.
/// </summary>
public static class MessagePins
{
    /// <summary>Whether <paramref name="messageId"/> is pinned in <paramref name="chat"/>.</summary>
    public static bool IsPinned(Chat chat, Guid messageId)
        => chat.PinnedMessages.Any(pin => pin.MessageId == messageId);

    /// <summary>
    /// Pins <paramref name="message"/> in <paramref name="chat"/>, or unpins it when it already is. Only what the user
    /// and the assistant said can be pinned. Returns whether the message is pinned now.
    /// </summary>
    public static bool Toggle(Chat chat, ChatMessage message, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(message);

        if (Remove(chat, message.Id))
            return false;
        if (!CanPin(message))
            return false;

        chat.PinnedMessages =
        [
            .. chat.PinnedMessages,
            new PinnedMessage
            {
                MessageId = message.Id,
                Role = message.Role,
                Preview = BuildPreview(message),
                PinnedAt = now
            }
        ];
        return true;
    }

    /// <summary>Unpins <paramref name="messageId"/>. Returns whether it was pinned.</summary>
    public static bool Remove(Chat chat, Guid messageId)
    {
        ArgumentNullException.ThrowIfNull(chat);
        return Keep(chat, pin => pin.MessageId != messageId);
    }

    /// <summary>
    /// Unpins every message in <paramref name="messageIds"/>, such as those cut away when an earlier message is edited
    /// and sent again. Returns whether any pin was dropped.
    /// </summary>
    public static bool RemoveAll(Chat chat, IEnumerable<Guid> messageIds)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(messageIds);
        if (chat.PinnedMessages.Count == 0)
            return false;

        var gone = messageIds as ISet<Guid> ?? messageIds.ToHashSet();
        return gone.Count > 0 && Keep(chat, pin => !gone.Contains(pin.MessageId));
    }

    // The chat is saved off the UI thread, so its list is replaced rather than changed in place.
    private static bool Keep(Chat chat, Func<PinnedMessage, bool> keep)
    {
        var kept = chat.PinnedMessages.Where(keep).ToList();
        if (kept.Count == chat.PinnedMessages.Count)
            return false;
        chat.PinnedMessages = kept;
        return true;
    }

    /// <summary>Only the user's and the assistant's messages are pinned; tool calls and system notes are not.</summary>
    public static bool CanPin(ChatMessage message)
        => message.Role is "user" or "assistant";

    /// <summary>The opening of <paramref name="message"/> on one line, at most <see cref="PinnedMessage.PreviewLength"/> characters.</summary>
    public static string BuildPreview(ChatMessage message)
        => MessageReplyFormatter.BuildSelectionPreview(
            MessageCommentFormatter.TextStart(message), PinnedMessage.PreviewLength);
}
