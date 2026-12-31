using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

/// <summary>A message one chat sent another: who the transcript says sent it, and where that leads.</summary>
[Collection("Headless UI")]
public sealed class MessageSenderTests
{
    private readonly Project _reviews = new() { Name = "Reviews" };
    private readonly LumiAgent _agent = new() { Name = "Coding Lumi" };
    private readonly Chat _manager;
    private readonly AppData _data;

    public MessageSenderTests()
    {
        Loc.Load("en");
        _manager = new Chat { Title = "PR manager", ProjectId = _reviews.Id, AgentId = _agent.Id };
        _data = new AppData { Projects = [_reviews], Agents = [_agent], Chats = [_manager] };
    }

    [Fact]
    public void ASender_IsNamedAsItIsNow_WithWhereItLives_AndOpens()
    {
        var message = Sent("Keep an eye on my…", _manager.Id);
        Guid? opened = null;

        var sender = MessageSenderItem.Of(message, _data, id => opened = id)!;
        sender.OpenCommand.Execute(null);

        // Lumi had not titled the chat yet when it sent this.
        Assert.Equal("PR manager", sender.Title);
        Assert.Equal("From another chat · Coding Lumi · Reviews", sender.Caption);
        Assert.True(sender.CanOpen);
        Assert.Equal(_manager.Id, opened);
        Assert.Null(MessageSenderItem.Of(new ChatMessage { Role = "user", Author = "Adir" }, _data, _ => { }));
    }

    [Fact]
    public void AQuestionFromAnotherComputerNeverOpensALocalChatWithTheSameName()
    {
        _manager.Title = "Lumi · Office";
        var message = new ChatMessage { Role = "user", Author = RemoteChatSender.AuthorForComputer("Office") };
        var sender = MessageSenderItem.Of(message, _data, _ => { })!;
        Assert.Equal("Lumi · Office", sender.Title);
        Assert.False(sender.CanOpen);
        Assert.Equal("From another chat", sender.Caption);
    }

    [Fact]
    public void ADeletedSender_KeepsItsName_AndOpensNothing()
    {
        var sender = MessageSenderItem.Of(Sent("Release checklist", Guid.NewGuid()), _data, _ => { })!;

        Assert.Equal("Release checklist", sender.Title);
        Assert.Equal("From a deleted chat", sender.Caption);
        Assert.False(sender.CanOpen);
    }

    [Fact]
    public void AMessageFromBeforeSendersWereKept_FindsItsChatOnlyByAnUnambiguousTitle()
    {
        var older = Sent("PR manager", senderId: null);
        Assert.Equal(_manager.Id, MessageSenderItem.Of(older, _data, _ => { })!.ChatId);

        _data.Chats.Add(new Chat { Title = "PR manager" });
        var ambiguous = MessageSenderItem.Of(older, _data, _ => { })!;
        Assert.False(ambiguous.CanOpen);
        Assert.Equal("From another chat", ambiguous.Caption);

        // A chat without a title is still said to be another chat, once.
        var untitled = MessageSenderItem.Of(Sent(null, senderId: null), _data, _ => { })!;
        Assert.Equal("From another chat", untitled.Title);
        Assert.Empty(untitled.Caption);
    }

    [Fact]
    public void TheSenderIsNotListedAgainAmongTheChatsTheMessageBrings()
    {
        // A sub-chat's first message brings its parent, which here is also the chat that sent it.
        var budget = Guid.NewGuid();
        var message = Sent("PR manager", _manager.Id);
        message.ReferencedChats = [new() { ChatId = _manager.Id, Title = "PR manager" }, new() { ChatId = budget, Title = "Budget" }];

        var item = new UserMessageItem(new(message), showTimestamps: false,
            sender: MessageSenderItem.Of(message, _data, _ => { }));

        Assert.Equal(budget, Assert.Single(item.ReferencedChats).ChatId);
    }

    [Fact]
    public async Task ASentMessage_KeepsItsSender_AndThePhoneIsToldWhichChatItWas()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var target = new Chat { Title = "Worker" };
            _data.Chats.Add(target);
            _data.Settings.AutoSaveChats = false;
            using var viewModel = new ChatViewModel(new DataStore(_data), TestCopilot.Shared) { CurrentChat = target };
            using var cancellation = new CancellationTokenSource();
            ChatMessage? sent = null;
            try
            {
                await viewModel.SendExternalMessageAsync(target, "Check the notes", RemoteChatSender.AuthorFor(_manager.Title),
                    cancellation.Token,
                    onAccepted: () =>
                    {
                        sent = target.Messages.Last(message => message.Role == "user");
                        cancellation.Cancel();
                    },
                    senderChatId: _manager.Id);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }

            Assert.Equal(_manager.Id, sent!.SenderChatId);
            var shown = Assert.Single(viewModel.TranscriptTurns.SelectMany(static turn => turn.Items).OfType<UserMessageItem>());
            Assert.Equal("PR manager", shown.Sender!.Title);

            // The phone reads a copy of the live message.
            var row = RemoteProjector.BuildTranscript(target, [LumiRemoteServer.CloneMessageForRemote(sent)],
                    new RemoteChatStatus { ChatId = target.Id }, showReasoning: true, showToolCalls: true, revision: 1)
                .Turns.SelectMany(static turn => turn.Items).Single();
            Assert.Equal(_manager.Id, row.LinkedChatId);
        }, CancellationToken.None);
    }

    [Fact]
    public void ALongMessage_ReservesTheHeightItFoldsTo_UntilItIsOpened()
    {
        var message = Sent("PR manager", _manager.Id);
        message.Content = string.Join("\n", Enumerable.Repeat("Check that the release notes list every change once.", 60));
        var item = new UserMessageItem(new(message), showTimestamps: false, sender: MessageSenderItem.Of(message, _data, null));
        var turn = new TranscriptTurn("sent") { Items = { item } };

        Assert.InRange(TranscriptEstimates.Turn(turn).Height.AtReferenceWidth, 230, 320);
        item.IsExpanded = true;
        Assert.True(TranscriptEstimates.Turn(turn).Height.AtReferenceWidth > 1200);
    }

    private static ChatMessage Sent(string? title, Guid? senderId) => new()
    {
        Role = "user", Content = "Check the notes", Author = RemoteChatSender.AuthorFor(title), SenderChatId = senderId
    };
}
