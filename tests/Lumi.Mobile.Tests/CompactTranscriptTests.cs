using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

public sealed class CompactTranscriptTests
{
    [Fact]
    public void SourcesOpenAsOneAnswerOwnedDisclosureAndRebindAcrossRefresh()
    {
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(new NullSink());
        chat.Reset(chatId, "Sources");
        chat.ApplyTranscript(SourceTranscript(
            chatId,
            revision: 1,
            title: "Original source",
            url: "https://www.example.com/original"));
        var answer = Assert.IsType<AssistantItemViewModel>(
            Assert.Single(Assert.Single(chat.Turns).Items));

        Assert.True(answer.HasSources);
        Assert.Equal("1 source", answer.SourceCountText);
        Assert.Equal("example.com", answer.SourceDomains);
        answer.OpenSourcesCommand.Execute(null);

        Assert.True(chat.IsSourcesSheetOpen);
        Assert.Same(answer, chat.SelectedSourceAnswer);

        chat.ApplyTranscript(SourceTranscript(
            chatId,
            revision: 2,
            title: "Updated source",
            url: "https://docs.example.net/current"));

        Assert.True(chat.IsSourcesSheetOpen);
        Assert.NotSame(answer, chat.SelectedSourceAnswer);
        Assert.Equal("Updated source", Assert.Single(chat.SelectedSourceAnswer!.Sources).Title);
        Assert.Equal("docs.example.net", chat.SelectedSourceAnswer.SourceDomains);

        Assert.True(chat.DismissTopmostSheet());
        Assert.False(chat.IsSourcesSheetOpen);
    }

    private static RemoteTranscript SourceTranscript(
        Guid chatId,
        long revision,
        string title,
        string url) =>
        new()
        {
            ChatId = chatId,
            Revision = revision,
            Turns =
            [
                new RemoteTranscriptTurn
                {
                    Id = $"turn-{revision}",
                    Items =
                    [
                        new RemoteTranscriptItem
                        {
                            Id = "stable-assistant",
                            Kind = RemoteProtocol.ItemKinds.Assistant,
                            Text = "Answer",
                            Sources =
                            [
                                new RemoteSource
                                {
                                    Title = title,
                                    Snippet = "Supporting detail",
                                    Url = url
                                }
                            ]
                        }
                    ]
                }
            ]
        };

    private sealed class NullSink : IRemoteCommandSink
    {
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true, RequestId = command.RequestId });

        public Task<RemoteUploadResponse> UploadAsync(
            string fileName,
            ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true, Path = fileName });
    }
}
