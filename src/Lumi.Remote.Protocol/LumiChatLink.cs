using System;

namespace Lumi.Remote.Protocol;

/// <summary>
/// A link to one of the user's Lumi chats, or to one message in it, as answers write it in markdown:
/// <c>[Trip planning](lumi://chat/{chatId})</c>, or <c>[the shortlist](lumi://chat/{chatId}/message/{messageId})</c>.
/// Lumi shows such links as chat chips on the PC and on phones.
/// </summary>
public readonly record struct LumiChatLink(Guid ChatId, Guid? MessageId = null)
{
    public const string Prefix = "lumi://chat/";
    private const string MessageSegment = "/message/";

    /// <summary>Reads a chat link; a trailing slash, any GUID format and the case of the scheme are forgiven.</summary>
    public static bool TryParse(string? target, out LumiChatLink link)
    {
        link = default;
        if (string.IsNullOrWhiteSpace(target))
            return false;

        var text = target.Trim().TrimEnd('/');
        if (!text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var rest = text[Prefix.Length..];
        string? messagePart = null;
        var split = rest.IndexOf(MessageSegment, StringComparison.OrdinalIgnoreCase);
        if (split >= 0)
        {
            messagePart = rest[(split + MessageSegment.Length)..];
            rest = rest[..split];
        }

        if (!Guid.TryParse(rest, out var chatId) || chatId == Guid.Empty)
            return false;
        Guid? messageId = null;
        if (messagePart is not null)
        {
            if (!Guid.TryParse(messagePart, out var parsed) || parsed == Guid.Empty)
                return false;
            messageId = parsed;
        }

        link = new LumiChatLink(chatId, messageId);
        return true;
    }

    public override string ToString() => MessageId is { } messageId
        ? $"{Prefix}{ChatId}{MessageSegment}{messageId}"
        : $"{Prefix}{ChatId}";
}
