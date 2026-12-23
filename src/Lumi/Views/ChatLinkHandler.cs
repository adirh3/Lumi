using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Localization;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.ViewModels;
using StrataTheme.Controls;

namespace Lumi.Views;

/// <summary>
/// Links to the user's chats in answers (<see cref="LumiChatLink"/>): chips with a chat icon, a card
/// that previews the chat or the linked message, and a click that opens the chat, landing on the message.
/// </summary>
internal sealed class ChatLinkHandler(DataStore dataStore, Func<Guid, MainViewModel?> primaryWindow) : StrataAppLinkHandler
{
    public override bool Handles(string target) => LumiChatLink.TryParse(target, out _);

    public override Geometry? GetIcon(string target) =>
        LumiChatLink.TryParse(target, out var link) && link.MessageId is not null ? StrataIcons.ChatMessage : StrataIcons.Chat;

    public override Control? CreateCard(string target, StrataMarkdown source)
    {
        if (source.FindAncestorOfType<MobileShellView>() is not null)
            return null;
        if (!LumiChatLink.TryParse(target, out var link))
            return null;

        var chat = dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == link.ChatId);
        var project = chat?.ProjectId is { } projectId
            ? dataStore.Data.Projects.FirstOrDefault(candidate => candidate.Id == projectId)?.Name
            : null;
        var card = new ChatLinkCardViewModel(chat, link.MessageId, project);
        _ = card.LoadAsync(dataStore);
        return new ChatLinkCard { DataContext = card };
    }

    public override async void Open(string target, StrataMarkdown source)
    {
        if (!LumiChatLink.TryParse(target, out var link))
            return;

        if (source.FindAncestorOfType<MobileShellView>()?.DataContext is MobileShellViewModel remote)
        {
            remote.OpenLinkedChat(link.ChatId);
            return;
        }

        var clickedIn = TopLevel.GetTopLevel(source)?.DataContext;
        if (dataStore.Data.Chats.All(chat => chat.Id != link.ChatId))
        {
            var surface = clickedIn switch
            {
                MainViewModel main => main.ChatVM,
                ChatWindowViewModel window => window.ChatVM,
                _ => null,
            };
            if (surface is not null)
                surface.StatusText = Loc.Get("ChatLink_Missing");
            return;
        }

        // A link opens in the window it was clicked in; a chat window holds one chat, so its links
        // open in that chat's own window, else the main window, which is brought forward.
        if ((clickedIn as MainViewModel ?? primaryWindow(link.ChatId)) is not { } owner)
            return;
        try
        {
            await owner.OpenChatLinkAsync(link.ChatId, link.MessageId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("[Chat link] Could not open {0}: {1}", target, ex.Message);
        }
    }
}
