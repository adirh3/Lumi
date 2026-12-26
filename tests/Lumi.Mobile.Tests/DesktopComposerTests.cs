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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEditWaitsForThePcToTakeTheComposersSelection(bool accepted)
    {
        var pc = new Pc { Configuration = new() };
        var chat = Open(pc, "First");
        chat.Turns[0].Items.OfType<UserTurnItemViewModel>().Single().BeginEditCommand!.Execute(null);
        chat.ComposerText = "Corrected";
        chat.Quality = "High";
        var saving = chat.SaveMessageEditCommand.ExecuteAsync(null);
        Assert.Equal(RemoteProtocol.Actions.ConfigureChat, Assert.Single(pc.Commands).Action);

        pc.Configuration.SetResult(new RemoteCommandResult { Ok = accepted, Error = accepted ? null : "Unavailable" });
        await saving;
        Assert.Equal(!accepted, chat.IsComposerEditing);
        if (accepted)
            Assert.Equal(RemoteProtocol.Actions.EditMessage, pc.Commands[1].Action);
        else
        {
            Assert.Single(pc.Commands);
            Assert.Equal(("Corrected", "Unavailable"), (chat.ComposerText, chat.ErrorText));

            pc.Configuration = null;
            await chat.SaveMessageEditCommand.ExecuteAsync(null);
            Assert.Equal([RemoteProtocol.Actions.ConfigureChat, RemoteProtocol.Actions.ConfigureChat, RemoteProtocol.Actions.EditMessage],
                pc.Commands.Select(command => command.Action));
            Assert.False(chat.IsComposerEditing);
        }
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
                await chat.AttachHere().AddAsync([path]);
            }
            finally { File.Delete(path); }

            Assert.Equal((Path.GetFileName(path), "notes"), Assert.Single(pc.Uploads));
            var file = Assert.Single(chat.PendingAttachmentItems);
            Assert.Equal(Path.GetFileName(path), file.FileName);
            Assert.True(chat.CanSendWithoutWords);

            await chat.AttachHere().AddAsync([path]);
            Assert.Equal(Strings.Get("AttachFileFailed"), chat.ErrorText);
            Assert.Same(file, Assert.Single(chat.PendingAttachmentItems));
            file.RemoveCommand.Execute(null);
            Assert.Empty(chat.PendingAttachmentItems);
            Assert.False(chat.CanSendWithoutWords);
        }, CancellationToken.None);
    }

    /// <summary>
    /// Files dropped together go to the chat they were dropped on, whatever opens while they are read, and to no other
    /// computer. That chat's Send waits for the last of them.
    /// </summary>
    [Fact]
    public async Task FilesDroppedTogetherStayWithTheirChat()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            var pc = new Pc();
            var chat = Open(pc, "Hello");
            var here = chat.ChatId;
            var reading = new TaskCompletionSource<Stream>();
            var adding = chat.AttachHere().AddAsync([File("a.md", Task.FromResult<Stream>(new MemoryStream([65]))), File("b.md", reading.Task)]);
            chat.PromptText = "See these";
            Assert.Equal("a.md", Assert.Single(chat.PendingAttachmentItems).FileName);
            Assert.True(chat.IsUploading);
            Assert.False(chat.SendCommand.CanExecute(null));

            chat.Reset(Guid.NewGuid(), "Another");
            Assert.False(chat.IsUploading);
            reading.SetResult(new MemoryStream([66]));
            await adding;
            Assert.Empty(chat.PendingAttachmentItems);
            chat.Reset(here, "Work");
            Assert.Equal(["a.md", "b.md"], chat.PendingAttachmentItems.Select(static file => file.FileName));
            Assert.True(chat.SendCommand.CanExecute(null));

            // Another computer is shown before the next one is read.
            var late = new TaskCompletionSource<Stream>();
            adding = chat.AttachHere().AddAsync([File("c.md", late.Task)]);
            chat.ResetHostState();
            late.SetResult(new MemoryStream([67]));
            await adding;
            Assert.Equal(["a.md", "b.md"], pc.Uploads.Select(static file => file.Name));
        }, CancellationToken.None);

        static AttachmentSource File(string name, Task<Stream> content) => new(name, () => Task.FromResult(1L), () => content);
    }

    /// <summary>An edit keeps what its message replied to and commented on, so a reply or a comment waits until it is done.</summary>
    [Fact]
    public void AReplyOrACommentLeavesAnOpenEditAlone()
    {
        var pc = new Pc();
        var chat = Open(pc, "First");
        var (question, answer) = Answer(chat);
        var focused = 0;
        chat.ComposerFocusRequested += () => focused++;
        question.BeginEditCommand!.Execute(null);
        chat.ComposerText = "First, corrected";
        focused = 0;

        Action[] attempts =
        [
            () => chat.ReplyToAnswer(answer, null),
            () => chat.ReplyToAnswer(answer, "with words"),
            () => chat.ApplyComment(answer, "with words", "Which?", null, isRemoval: false)
        ];
        foreach (var attempt in attempts)
        {
            attempt();
            Assert.Equal((true, "First, corrected"), (chat.IsComposerEditing, chat.ComposerText));
        }
        Assert.Equal(attempts.Length, focused);
        Assert.False(chat.HasPendingReply || chat.HasPendingComments);

        chat.CancelMessageEditCommand.Execute(null);
        foreach (var attempt in attempts)
            attempt();
        Assert.True(chat.HasPendingReply && chat.HasPendingComments);
    }

    /// <summary>
    /// A suggested reply goes as it reads, and what was being written beside it waits for its own turn, with all that goes
    /// with it. With nothing written, the suggestion is the next message, which takes a reply and comments along as on the PC.
    /// </summary>
    [Theory]
    [InlineData("A longer thought on #[Trip planning]")]
    [InlineData("")]
    public async Task ASuggestionLeavesWhatIsBeingWritten(string written)
    {
        // A file's picture is drawn.
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            var pc = new Pc();
            var chat = Open(pc, "Hello");
            var (_, answer) = Answer(chat);
            chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId, Suggestions = ["Run the tests"] });
            chat.PromptText = written;
            var trip = new RemoteChatReference(Guid.NewGuid(), "#[Trip planning]");
            chat.RestoreChatReferences([trip]);
            var file = new PendingAttachment("notes.txt", "notes.txt");
            chat.Attachments.Add(file);
            chat.ReplyToAnswer(answer, "with words");
            chat.ApplyComment(answer, "with words", "Which?", null, isRemoval: false);
            chat.RunOptions.Add(RunOptionBadge.FromId(RemoteProtocol.RunOptions.Parallel)!);

            await chat.SendFollowUpCommand.ExecuteAsync("Run the tests");

            var sent = Assert.Single(pc.Commands);
            var waits = written.Length > 0;
            Assert.StartsWith("Run the tests", sent.Get("message"), StringComparison.Ordinal);
            Assert.Equal((waits, waits, waits), (sent.Get("message") == "Run the tests", sent.ReplyTo is null, sent.Comments is null));
            Assert.Null(sent.ChatReferences);
            Assert.Equal(written, chat.PromptText);
            Assert.Equal(waits ? [trip] : [], chat.CaptureChatReferences());
            Assert.Equal(waits ? [file] : [], chat.Attachments);
            Assert.Equal((waits, waits), (chat.HasPendingReply, chat.HasPendingComments));
            Assert.Equal((waits, waits), (!sent.Arguments.ContainsKey("runOptions"), chat.RunOptions.Count == 1));
        }, CancellationToken.None);
    }

    private static (UserTurnItemViewModel Question, AssistantItemViewModel Answer) Answer(MobileChatViewModel chat)
    {
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chat.ChatId, Revision = 2, IsLatestWindow = true, Status = new RemoteChatStatus { ChatId = chat.ChatId },
            Turns = [new() { Id = "turn", Items =
            [
                new() { Id = Guid.NewGuid().ToString(), Kind = RemoteProtocol.ItemKinds.User, Text = "First" },
                new() { Id = Guid.NewGuid().ToString(), Kind = RemoteProtocol.ItemKinds.Assistant, Text = "An answer with words" }
            ] }]
        });
        return ((UserTurnItemViewModel)chat.Turns[0].Items[0], (AssistantItemViewModel)chat.Turns[0].Items[1]);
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
        public TaskCompletionSource<RemoteCommandResult>? Configuration { get; set; }
        public int Searches { get; private set; }
        public IReadOnlyList<ChatListItemViewModel> KnownRecentChats { get; set; } = [];
        public bool ShowsLikePc => true;
        public bool SupportsMessageEditing => true;
        public bool SupportsRepliesAndComments => true;
        public bool SupportsChatReferences => true;

        public Task<RemoteChatPage?> GetChatPageAsync(int offset, int limit, string? query, Guid? projectId, CancellationToken cancellationToken)
        {
            Searches++;
            return Task.FromResult<RemoteChatPage?>(new RemoteChatPage());
        }

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            Commands.Add(command);
            if (command.Action == RemoteProtocol.Actions.ConfigureChat && Configuration is not null)
                return Configuration.Task;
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
