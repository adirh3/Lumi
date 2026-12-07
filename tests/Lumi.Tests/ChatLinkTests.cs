using System;
using System.Threading.Tasks;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

public sealed class ChatLinkTests
{
    private static readonly Guid ChatId = Guid.Parse("0f8c2d1e-5b7a-4c3d-9e1f-2a3b4c5d6e7f");
    private static readonly Guid MessageId = Guid.Parse("a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d");

    [Fact]
    public void ChatAndMessageLinks_RoundTrip()
    {
        Assert.Equal($"lumi://chat/{ChatId}", new LumiChatLink(ChatId).ToString());
        Assert.True(LumiChatLink.TryParse($"lumi://chat/{ChatId}", out var chat));
        Assert.Equal(new LumiChatLink(ChatId), chat);

        var text = new LumiChatLink(ChatId, MessageId).ToString();
        Assert.Equal($"lumi://chat/{ChatId}/message/{MessageId}", text);
        Assert.True(LumiChatLink.TryParse(text, out var message));
        Assert.Equal(new LumiChatLink(ChatId, MessageId), message);
    }

    [Theory]
    [InlineData("LUMI://Chat/0f8c2d1e5b7a4c3d9e1f2a3b4c5d6e7f/")]
    [InlineData(" lumi://chat/{0f8c2d1e-5b7a-4c3d-9e1f-2a3b4c5d6e7f} ")]
    public void ForgivesCaseGuidFormatAndTrailingSlash(string target)
    {
        Assert.True(LumiChatLink.TryParse(target, out var link));
        Assert.Equal(ChatId, link.ChatId);
        Assert.Null(link.MessageId);
    }

    [Theory]
    [InlineData("https://example.com/chat/0f8c2d1e-5b7a-4c3d-9e1f-2a3b4c5d6e7f")]
    [InlineData("lumi://chat/not-a-chat")]
    [InlineData("lumi://chat/00000000-0000-0000-0000-000000000000")]
    [InlineData("lumi://chat/0f8c2d1e-5b7a-4c3d-9e1f-2a3b4c5d6e7f/message/oops")]
    [InlineData("lumi://project/0f8c2d1e-5b7a-4c3d-9e1f-2a3b4c5d6e7f")]
    public void RejectsWhatIsNotAChatLink(string target) => Assert.False(LumiChatLink.TryParse(target, out _));

    [Fact]
    public async Task ChatCard_ShowsTheChatItsProjectAndLatestReply()
    {
        var (store, chat, _) = CreateStore();
        var card = new ChatLinkCardViewModel(chat, messageId: null, projectName: "Travel");
        await card.LoadAsync(store);

        Assert.True(card.IsAvailable);
        Assert.Equal("Chat · Travel", card.KindLabel);
        Assert.Equal("Japan trip", card.Title);
        Assert.Equal("Latest reply", card.SectionLabel);
        Assert.Equal("Book the Ghibli museum early.", card.BodyText);
        Assert.Equal("Open chat", card.ActionLabel);
    }

    [Fact]
    public async Task MessageCard_QuotesTheLinkedMessage_OrSaysItIsGone()
    {
        var (store, chat, question) = CreateStore();
        var card = new ChatLinkCardViewModel(chat, question.Id, projectName: null);
        await card.LoadAsync(store);

        Assert.True(card.IsMessageLink);
        Assert.Equal("Message", card.KindLabel);
        Assert.Equal("You", card.SectionLabel);
        Assert.Equal("Which museums need tickets?", card.BodyText);
        Assert.False(card.BodyIsMuted);

        var gone = new ChatLinkCardViewModel(chat, Guid.NewGuid(), projectName: null);
        await gone.LoadAsync(store);
        Assert.True(gone.BodyIsMuted);
        Assert.Equal("This message is no longer in the chat.", gone.BodyText);
    }

    [Fact]
    public void MissingChatCard_SaysSoAndOffersNothingToOpen()
    {
        var card = new ChatLinkCardViewModel(chat: null, messageId: null, projectName: null);

        Assert.False(card.IsAvailable);
        Assert.Equal("Chat not found", card.Title);
        Assert.True(card.BodyIsMuted);
    }

    private static (DataStore Store, Chat Chat, ChatMessage Question) CreateStore()
    {
        var question = new ChatMessage { Role = "user", Content = "Which museums need tickets?", Timestamp = DateTimeOffset.Now.AddMinutes(-5) };
        var chat = new Chat
        {
            Id = ChatId,
            Title = "Japan trip",
            UpdatedAt = DateTimeOffset.Now,
            Messages =
            [
                question,
                new ChatMessage { Role = "assistant", Content = "Book the **Ghibli museum** early.", Timestamp = DateTimeOffset.Now },
            ],
        };
        return (new DataStore(new AppData { Chats = [chat] }), chat, question);
    }
}
