using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Xunit;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Tests;

/// <summary>The composer of another computer's chat in a desktop's window, which does itself what a phone does in sheets.</summary>
[Collection("Headless mobile UI")]
public sealed class DesktopComposerTests
{
    [Fact]
    public async Task AnEditHappensInTheComposer_AndTheDraftWaitsUnderIt()
    {
        var pc = new Pc();
        var chat = Open(pc, "First", "Second", "Third");
        chat.PromptText = "A draft that waits";
        var messages = chat.Turns.SelectMany(static turn => turn.Items).OfType<UserTurnItemViewModel>().ToArray();

        messages[1].BeginEditCommand!.Execute(null);

        Assert.True(chat.IsComposerEditing);
        Assert.False(chat.HasOpenSheet);
        Assert.Equal("Second", chat.ComposerText);
        Assert.Equal("A draft that waits", chat.PromptText);
        Assert.Equal([false, true, false], messages.Select(static message => message.IsBeingEdited));
        // What sending the edit replaces fades: everything after the message, not the message.
        Assert.Equal([false, false, true], chat.Turns.Select(static turn => turn.IsReplacedByEdit));

        chat.ComposerText = "Second, corrected";
        Assert.Equal("A draft that waits", chat.PromptText);
        await chat.SaveMessageEditCommand.ExecuteAsync(null);

        var edit = Assert.Single(pc.Commands);
        Assert.Equal(RemoteProtocol.Actions.EditMessage, edit.Action);
        Assert.Equal((messages[1].Id, "Second, corrected"), (edit.Get("messageId"), edit.Get("message")));
        // The composer shows what the chat uses now, so that is what the edit goes with.
        Assert.Equal("chat", edit.Get("settings"));
        Assert.False(chat.IsComposerEditing);
        Assert.Equal("A draft that waits", chat.ComposerText);
        Assert.All(chat.Turns, static turn => Assert.False(turn.IsReplacedByEdit));
    }

    [Fact]
    public async Task ACancelledEditLeavesEverythingAsItWas()
    {
        var pc = new Pc();
        var chat = Open(pc, "First", "Second");
        chat.PromptText = "A draft";
        chat.Turns[0].Items.OfType<UserTurnItemViewModel>().Single().BeginEditCommand!.Execute(null);
        chat.ComposerText = "Something else";

        chat.CancelMessageEditCommand.Execute(null);

        Assert.Equal("A draft", chat.ComposerText);
        Assert.All(chat.Turns, static turn => Assert.False(turn.IsReplacedByEdit));
        Assert.Empty(pc.Commands);
        // An edit the PC refuses stays in the composer, with the reason.
        pc.Answer = new RemoteCommandResult { Error = "Busy" };
        chat.Turns[0].Items.OfType<UserTurnItemViewModel>().Single().BeginEditCommand!.Execute(null);
        chat.ComposerText = "Something else";
        await chat.SaveMessageEditCommand.ExecuteAsync(null);
        Assert.True(chat.IsComposerEditing);
        Assert.Equal(("Something else", "Busy"), (chat.ComposerText, chat.ErrorText));
    }

    [Fact]
    public async Task TheLatestChatsAreOfferedAtOnce_AndOnlyASearchAsksThePc()
    {
        var now = DateTimeOffset.Now;
        var pc = new Pc
        {
            KnownRecentChats =
            [
                new(new RemoteChat { Id = Guid.NewGuid(), Title = "Plan the release", ProjectName = "Lumi", UpdatedAt = now.AddMinutes(-9) }),
                new(new RemoteChat { Id = Guid.NewGuid(), Title = "Older", UpdatedAt = now.AddDays(-3) })
            ]
        };
        var chat = Open(pc, "Hello");

        chat.RecentChatsCommand!.Execute(null);

        Assert.Equal(["Plan the release", "Older"], chat.AvailableChatReferences.Select(static offered => offered.Name));
        Assert.Equal(UIText.Ago(now.AddMinutes(-9)), chat.AvailableChatReferences[0].SourceLabel);
        Assert.Equal("Lumi", chat.AvailableChatReferences[0].SecondaryText);
        Assert.Equal(0, pc.Searches);

        await chat.SearchChatReferencesCommand.ExecuteAsync("rel");
        Assert.Equal(1, pc.Searches);
        // Without a list to go by, only the PC can say.
        pc.KnownRecentChats = [];
        await chat.SearchChatReferencesCommand.ExecuteAsync("");
        Assert.Equal(2, pc.Searches);
    }

    [Fact]
    public async Task FilesOfThisComputerGoToThePc_AndOneThatIsGoneIsSaid()
    {
        // A file's picture is drawn.
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            var pc = new Pc();
            var chat = Open(pc, "Hello");
            var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.md");
            File.WriteAllText(path, "notes");
            try
            {
                await chat.AttachFilesAsync([path]);
            }
            finally { File.Delete(path); }

            Assert.Equal((Path.GetFileName(path), "notes"), Assert.Single(pc.Uploads));
            var file = Assert.Single(chat.PendingAttachmentItems);
            Assert.Equal(Path.GetFileName(path), file.FileName);
            Assert.True(chat.CanSendWithoutWords);

            await chat.AttachFilesAsync([path]);
            Assert.Equal(Strings.Get("AttachFileFailed"), chat.ErrorText);
            Assert.Same(file, Assert.Single(chat.PendingAttachmentItems));
            file.RemoveCommand.Execute(null);
            Assert.Empty(chat.PendingAttachmentItems);
            Assert.False(chat.CanSendWithoutWords);
        }, CancellationToken.None);
    }
    private static MobileChatViewModel Open(Pc pc, params string[] messages)
    {
        var chat = new MobileChatViewModel(pc, action => action());
        var id = Guid.NewGuid();
        chat.Reset(id, "Work");
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = id, Revision = 1, IsLatestWindow = true, TotalRawMessageCount = messages.Length,
            Status = new RemoteChatStatus { ChatId = id, Model = "gpt-6-luna" },
            Turns = [.. messages.Select((text, index) => new RemoteTranscriptTurn
            {
                Id = $"turn-{index}",
                Items = [new RemoteTranscriptItem { Id = Guid.NewGuid().ToString(), Kind = RemoteProtocol.ItemKinds.User, Text = text }]
            })]
        });
        return chat;
    }

    private sealed class Pc : IRemoteCommandSink, IRemoteActivityDetailSink, IRemoteChatPageSink
    {
        public List<RemoteCommand> Commands { get; } = [];
        public List<(string Name, string Content)> Uploads { get; } = [];
        public RemoteCommandResult Answer { get; set; } = new() { Ok = true };
        public int Searches { get; private set; }
        public IReadOnlyList<ChatListItemViewModel> KnownRecentChats { get; set; } = [];
        public bool ShowsLikePc => true;
        public bool SupportsMessageEditing => true;
        public bool SupportsChatReferences => true;

        public Task<RemoteChatPage?> GetChatPageAsync(int offset, int limit, string? query, Guid? projectId, CancellationToken cancellationToken)
        {
            Searches++;
            return Task.FromResult<RemoteChatPage?>(new RemoteChatPage());
        }

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            Commands.Add(command);
            return Task.FromResult(Answer);
        }

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content)
        {
            Uploads.Add((fileName, System.Text.Encoding.UTF8.GetString(content.Span)));
            return Task.FromResult(new RemoteUploadResponse { Ok = true, Path = $@"C:\uploads\{fileName}" });
        }

        public Task<RemoteActivityDetails?> GetActivityDetailsAsync(Guid chatId, string cardId, string? stepId) =>
            Task.FromResult<RemoteActivityDetails?>(null);
    }
}
