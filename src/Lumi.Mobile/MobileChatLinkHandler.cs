using Avalonia.Media;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using StrataTheme.Controls;

namespace Lumi.Mobile;

/// <summary>
/// Links to the user's chats in answers, on the phone: the PC's chat chips, which open the chat when
/// tapped. Touch has no hover, so they have no card.
/// </summary>
internal sealed class MobileChatLinkHandler(MobileShellViewModel shell) : StrataAppLinkHandler
{
    public override bool Handles(string target) => LumiChatLink.TryParse(target, out _);

    public override Geometry? GetIcon(string target) =>
        LumiChatLink.TryParse(target, out var link) && link.MessageId is not null ? StrataIcons.ChatMessage : StrataIcons.Chat;

    public override void Open(string target, StrataMarkdown source)
    {
        if (LumiChatLink.TryParse(target, out var link))
            shell.OpenLinkedChat(link.ChatId);
    }
}
