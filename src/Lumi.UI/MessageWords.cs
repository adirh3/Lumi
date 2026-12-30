using Lumi.Remote.Protocol;

namespace Lumi.UI;

/// <summary>How what surrounds a message is put into words.</summary>
public static class MessageWords
{
    /// <summary>"From Trip planning": the chat that sent a message. Null for the user's own.</summary>
    public static string? SentFrom(string? author) => RemoteChatSender.TitleOf(author) is not { } title ? null
        : title.Length > 0 ? UIText.Format("Chat_SentFrom", title)
        : UIText.Lookup("Chat_SentFromAnotherChat");
}
