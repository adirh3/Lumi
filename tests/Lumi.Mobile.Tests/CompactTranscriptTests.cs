using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

public sealed class CompactTranscriptTests
{
    [Fact]
    public void AnAnswersSourcesNameTheirSites_AndKeepTheirListUntilThePagesChange()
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

        var sources = answer.Sources!;
        Assert.Equal(("1 source", "example.com"), (sources.Label, sources.Domains));
        string? opened = null;
        chat.PageRequested += url => opened = url;
        Assert.Single(sources.Sources).OpenCommand.Execute(null);
        Assert.Equal("https://www.example.com/original", opened);

        // The PC sends the answer again with every change of its chat; the list, which may be open, stays.
        chat.ApplyTranscript(SourceTranscript(
            chatId, revision: 1, title: "Original source", url: "https://www.example.com/original"));
        Assert.Same(sources, answer.Sources);

        chat.ApplyTranscript(SourceTranscript(
            chatId, revision: 2, title: "Updated source", url: "https://docs.example.net/current"));
        var updated = Assert.IsType<AssistantItemViewModel>(Assert.Single(Assert.Single(chat.Turns).Items)).Sources!;
        Assert.Equal("Updated source", Assert.Single(updated.Sources).Title);
        Assert.Equal("docs.example.net", updated.Domains);
    }

    [Fact]
    public void OpeningSourcesRestoresLinksClippedByAnOlderPc()
    {
        const string url = "https://example.test/guide/full-page";
        string? opened = null;
        using var answer = new AssistantItemViewModel(new RemoteTranscriptItem
        {
            Id = Guid.NewGuid().ToString("N"), Kind = RemoteProtocol.ItemKinds.Assistant,
            SourceDetailsVersion = "v1",
            Sources = [new() { Title = "Guide", Url = "https://example.test/" + RemoteProtocol.MobileTruncationMarker }]
        }, new MessageSource
        {
            OpenPage = page => opened = page,
            ReadSourcesAsync = (_, _) => Task.FromResult<List<RemoteSource>?>(
                [new() { Title = "Guide", Url = url, Snippet = "The excerpt." }])
        });
        answer.Sources!.IsExpanded = true;
        Assert.True(answer.Sources.IsExpanded);
        var page = Assert.Single(answer.Sources.Sources);
        Assert.Equal("The excerpt.", page.Snippet);
        page.OpenCommand.Execute(null);
        Assert.Equal(url, opened);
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
