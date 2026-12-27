using System.Reflection;
using System.Text.Json;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.Services.Storage;
using Lumi.ViewModels;
using Xunit;

using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.Tests;

/// <summary>
/// Comments: notes on parts of Lumi's answers that gather above the composer and go with the next message. These
/// tests pin how a comment is captured, framed for the model, kept with its draft, carried by the message (through
/// storage, forks, edits and replays) and shown where the message is read.
/// </summary>
public sealed class MessageCommentTests
{
    // ── Capturing comments and what the model receives ──

    [Fact]
    public void Create_KeepsTheExcerptAsSelected_AndTheCommentTrimmed()
    {
        var messageId = Guid.NewGuid();

        var comment = MessageCommentFormatter.Create(messageId, "Use \u2005Span<T>\u2005 here\r\n", "  Why not an array? \n", " Lumi ");

        Assert.NotNull(comment);
        Assert.Equal(messageId, comment!.MessageId);
        Assert.Equal("Use Span<T> here", comment.Quote);
        Assert.Equal("Why not an array?", comment.Text);
        Assert.Equal("Lumi", comment.Author);
        Assert.Null(MessageCommentFormatter.Create(messageId, " \n ", "text", null));
        Assert.Equal("", MessageCommentFormatter.Create(messageId, "words", null, null)!.Text);
    }

    [Fact]
    public void ComposePrompt_NumbersEachExcerptWithItsComment_AboveWhatTheUserTyped()
    {
        var answer = Guid.NewGuid();
        List<MessageComment> comments =
        [
            new() { MessageId = answer, Quote = "first line\n\nsecond line", Text = "Shorter, please" },
            new() { MessageId = answer, Quote = "var total = 0;" }
        ];

        var prompt = MessageCommentFormatter.ComposePrompt("And add tests.", comments);

        Assert.Equal(
            "[Comments on parts of your earlier response]\n"
            + "\n1. On this part:\n> first line\n>\n> second line\nComment: Shorter, please\n"
            + "\n2. On this part:\n> var total = 0;\n"
            + "\nAnd add tests.",
            prompt);
        Assert.Equal("Just text", MessageCommentFormatter.ComposePrompt("Just text", null));
    }

    [Fact]
    public void ComposePrompt_SendsCommentsAlone_AndNamesSeveralAnswers()
    {
        List<MessageComment> comments =
        [
            new() { MessageId = Guid.NewGuid(), Quote = "one", Text = "Why?" },
            new() { MessageId = Guid.NewGuid(), Quote = "two", Text = "How?" }
        ];

        var prompt = MessageCommentFormatter.ComposePrompt("", comments);

        Assert.StartsWith("[Comments on parts of your earlier responses]\n", prompt);
        Assert.EndsWith("Comment: How?", prompt);
    }

    [Fact]
    public void ModelPrompt_FramesTheReply_ThenTheComments_ThenTheText()
    {
        using var host = CommentHost.Create();
        var message = new ChatMessage
        {
            Role = "user",
            Content = "Thanks",
            ReplyTo = new MessageReply { Quote = "the answer", IsSelection = true },
            Comments = [new MessageComment { Quote = "a part", Text = "Expand" }]
        };

        var prompt = (string)host.Invoke("ComposeModelPrompt", "Thanks", message)!;

        Assert.Equal(
            "[Replying to this part of your earlier response]\n> the answer\n\n"
            + "[Comments on parts of your earlier response]\n\n1. On this part:\n> a part\nComment: Expand\n\nThanks",
            prompt);
    }

    [Fact]
    public void Descriptions_ShowEachExcerptWithItsComment()
    {
        List<MessageComment> comments =
        [
            new() { Quote = "keep  it\nsmall", Text = "why?" },
            new() { Quote = "the edges" }
        ];

        Assert.Equal("(commenting on: \"keep it small\" \u2014 why?; \"the edges\") ", MessageCommentFormatter.DescribeForTranscript(comments));
        Assert.Equal("\u201Ckeep it small\u201D \u2014 why?\n\u201Cthe edges\u201D", MessageCommentFormatter.DescribeForDisplay(comments));
        Assert.Equal("", MessageCommentFormatter.DescribeForTranscript(null));
    }

    // ── Carried by the message ──

    [Fact]
    public void Comments_RoundTripThroughBothStores_AndCloneIndependently()
    {
        var answer = Guid.NewGuid();
        var original = new ChatMessage
        {
            Role = "user",
            Content = "",
            Comments = [new MessageComment { MessageId = answer, Quote = "excerpt", Text = "note", Author = "Lumi" }]
        };

        var fromFile = Assert.Single(JsonSerializer.Deserialize(
            JsonSerializer.Serialize(new List<ChatMessage> { original }, AppDataJsonContext.Default.ListChatMessage),
            AppDataJsonContext.Default.ListChatMessage)!);
        var fromDatabase = ChatStorageJson.DeserializeMessage(ChatStorageJson.SerializeMessage(original));
        var clone = original.Clone();
        clone.Comments![0].Text = "changed";

        foreach (var restored in new[] { fromFile, fromDatabase })
        {
            var comment = Assert.Single(restored.Comments!);
            Assert.Equal(answer, comment.MessageId);
            Assert.Equal("excerpt", comment.Quote);
            Assert.Equal("note", comment.Text);
            Assert.Equal("Lumi", comment.Author);
        }
        Assert.Equal("note", original.Comments[0].Text);
        Assert.Null(ChatStorageJson.DeserializeMessage(ChatStorageJson.SerializeMessage(new ChatMessage { Role = "user" })).Comments);
    }

    [Fact]
    public void Fork_RepointsComments_AndForkAndEditHandsThemBack()
    {
        var answer = new ChatMessage { Role = "assistant", Content = "Three tips" };
        var commented = new ChatMessage
        {
            Role = "user",
            Content = "",
            Comments = [new MessageComment { MessageId = answer.Id, Quote = "tips", Text = "More" }]
        };
        var messages = new List<ChatMessage> { new() { Role = "user", Content = "tips?" }, answer, commented };

        var copy = ChatForkFactory.CreateFork(new Chat { Title = "Tips" }, messages).Chat;
        var plan = ChatForkFactory.CreateFork(new Chat { Title = "Tips" }, messages, commented.Id);

        Assert.Equal(copy.Messages[1].Id, Assert.Single(copy.Messages[2].Comments!).MessageId);
        Assert.Equal(answer.Id, commented.Comments[0].MessageId);
        Assert.Equal(plan.Chat.Messages[1].Id, Assert.Single(plan.ComposerComments!).MessageId);
        Assert.Equal("More", plan.ComposerComments![0].Text);
    }

    [Fact]
    public async Task Transcripts_ReadAsText_ShowWhatAMessageCommentedOn()
    {
        var now = DateTimeOffset.Now;
        var commented = new ChatMessage
        {
            Role = "user",
            Content = "",
            Timestamp = now,
            Comments = [new MessageComment { Quote = "Use a dictionary", Text = "Why not a list?" }]
        };
        var chat = new Chat
        {
            Title = "Comment history",
            UpdatedAt = now,
            Messages = [new ChatMessage { Role = "assistant", Content = "Use a dictionary here.", Timestamp = now }, commented]
        };
        var replay = typeof(ChatViewModel).GetMethod("BuildSessionRecoveryReplayPrompt", BindingFlags.Static | BindingFlags.NonPublic)!;

        var transcript = await new ChatHistoryService(new DataStore(new AppData { Chats = [chat] }), null, () => now)
            .ReadChatAsync(chat.Id.ToString());
        var replayed = (string)replay.Invoke(null, [chat.Messages.ToList(), "next"])!;

        Assert.Contains("User: (commenting on: \"Use a dictionary\" \u2014 Why not a list?)", transcript);
        Assert.Contains("User: (commenting on: \"Use a dictionary\" \u2014 Why not a list?)\n", replayed);
    }

    [Fact]
    public void ACommentsOnlyMessage_IsTheUsersTurn_ForMemoriesAndSuggestions()
    {
        using var host = CommentHost.Create();
        host.Chat.Messages.Add(new ChatMessage { Role = "user", Content = "How do I keep code clean?" });
        var answer = host.AddAssistantMessage("Keep each method small and focused.");
        var commented = new ChatMessage
        {
            Role = "user",
            Content = "",
            Comments = [new MessageComment { MessageId = answer.Id, Quote = "small and focused", Text = "Why only one job?" }]
        };
        host.Chat.Messages.Add(commented);

        // Until it is answered, the earlier answer takes no new suggestions.
        Assert.Null(ChatViewModel.GetLatestSuggestionEligibleAssistantMessageId(host.Chat));

        var reply = host.AddAssistantMessage("One job keeps a method easy to name and test.");
        var checkpoint = Assert.IsType<MemoryAgentCheckpoint>(host.Invoke("CreateMemoryCheckpoint", host.Chat));

        Assert.Equal($"{commented.Id:N}:{reply.Id:N}", checkpoint.InteractionSignature);
        Assert.Equal("(commenting on: \"small and focused\" \u2014 Why only one job?)", checkpoint.UserMessage);
        Assert.Equal(reply.Id, ChatViewModel.GetLatestSuggestionEligibleAssistantMessageId(host.Chat));
    }

    [Fact]
    public void Phone_ShowsACommentsOnlyMessageAsItsComments_AndLeavesItsQueuedEditToTheDesktop()
    {
        var answer = Guid.NewGuid();
        var message = new ChatMessage
        {
            Role = "user",
            Content = "",
            Comments = [new MessageComment { MessageId = answer, Quote = "the edges", Text = "Test them" }]
        };

        var transcript = RemoteProjector.BuildTranscript(new Chat(), [message], new RemoteChatStatus(), true, true, revision: 1);

        // A phone that lists comments shows them; one from before reads the text listing them.
        var row = Assert.Single(Assert.Single(transcript.Turns).Items);
        Assert.Equal("\u201Cthe edges\u201D \u2014 Test them", row.Text);
        Assert.True(row.HasOnlyComments);
        var comment = Assert.Single(row.Comments!);
        Assert.Equal((answer, "the edges", "Test them"), (comment.MessageId, comment.Quote, comment.Text));
        // Queued behind a reply, it reads as what it carries, as on the desktop, and only the desktop edits it.
        var queued = Assert.Single(RemoteProjector.BuildQueuedMessages([message], canSteer: true)!);
        Assert.Equal("1 comment", queued.Text);
        Assert.False(queued.CanEdit);
    }

    [Fact]
    public void Phone_ShowsWhatAMessageRepliedTo_InEveryChat()
    {
        var message = new ChatMessage
        {
            Role = "user",
            Content = "Why?",
            ReplyTo = new MessageReply { MessageId = Guid.NewGuid(), Quote = "## Keep it **small**", Author = "Coding Lumi" },
            Comments = [new MessageComment { Quote = "the edges" }]
        };

        var row = Assert.Single(Assert.Single(
            RemoteProjector.BuildTranscript(new Chat(), [message], new RemoteChatStatus(), true, true, revision: 1).Turns).Items);

        Assert.Equal("Why?", row.Text);
        Assert.Equal("Coding Lumi", row.QuoteAuthor);
        // A whole answer's quote shows as its words, as the desktop shows it.
        Assert.Equal("Keep it small", row.QuoteText);
        Assert.False(row.HasOnlyComments);
        Assert.Equal("the edges", Assert.Single(row.Comments!).Quote);
    }

    [Fact]
    public void UserMessageItem_ShowsItsComments_AndNoEmptyText()
    {
        MessageReply? opened = null;
        var comment = new MessageComment { MessageId = Guid.NewGuid(), Quote = "the edges", Text = "Test them" };
        var item = new UserMessageItem(
            new ChatMessageViewModel(new ChatMessage { Role = "user", Content = "", Comments = [comment] }),
            showTimestamps: false,
            openReplySourceAction: source => opened = source);

        var shown = Assert.Single(item.DisplayComments!);
        shown.OpenCommand.Execute(null);

        Assert.False(item.HasContent);
        Assert.Equal("the edges", shown.QuotePreview);
        Assert.Equal("Test them", shown.Text);
        Assert.Equal(comment.MessageId, opened!.MessageId);
        Assert.Equal("the edges", opened.Quote);
        Assert.True(opened.IsSelection);
    }

    // ── The composer's comments ──

    [Fact]
    public void BrowserAndAnswerComments_ShareOneDraftAndNumbering_ButJumpToTheirOwnSources()
    {
        using var host = CommentHost.Create();
        var vm = host.ViewModel;
        var answer = host.AddAssistantMessage("The checkout button");
        var page = new BrowserCommentSource("tab-1", "https://example.org/", "Store", "#buy", 1, 2, 80, 40, null);
        vm.AddComment(answer.Id, "checkout", "Why?", null);
        vm.AddBrowserComment(page, "Buy", "First");
        vm.AddBrowserComment(page with { Selector = "#buy-again" }, "Buy", "Second");
        vm.AddBrowserComment(page with { Y = 12 }, "Buy", "  Edit  ");
        Assert.Equal("checkout", Assert.Single(host.AssistantItem(answer.Id).CommentHighlights!).Quote);

        vm.CurrentChat = new Chat();
        Assert.Empty(vm.PendingComments);
        vm.CurrentChat = host.Chat;
        Assert.Equal(["Why?", "Edit", "Second"], vm.PendingComments.Select(item => item.Text));
        Assert.Equal([1, 2, 3], vm.PendingComments.Select(item => item.Number));
        BrowserCommentSource? target = null;
        vm.BrowserCommentJumpRequested += source => target = source;
        vm.PendingComments[1].ShowSourceCommand.Execute(null);
        Assert.Equal(page, target);
        vm.PendingComments[0].RemoveCommand.Execute(null);
        Assert.Equal([1, 2], vm.PendingComments.Select(item => item.Number));
        vm.ClearCommentsCommand.Execute(null);
        Assert.False(vm.CanSendComments);
    }

    [Fact]
    public void SendingCommentsAlone_PreservesTheRegionThroughQueueAndStorage_AndAttachesOnlyItsCrop()
    {
        using var host = CommentHost.Create();
        var vm = host.ViewModel;
        var page = new BrowserCommentSource("tab-2", "https://example.org/shop", "Store", "#buy", 0, 24, 80, 40, null);
        var region = page with { Selector = null, CropBase64 = "Y3JvcA==" };
        vm.AddComment(Guid.NewGuid(), "Earlier", "Keep", null);
        vm.AddBrowserComment(page, "<button> Buy", "Move");
        vm.AddBrowserComment(region, "80 × 40 · Store", "Restyle");
        Assert.True(vm.CanSendComments);
        host.Invoke("QueueBusySendPrompt", host.Chat.Id, "", null, null, null, ChatRunOptions.None, null, null, null, null);
        Assert.Empty(vm.PendingComments);
        var sent = ChatStorageJson.DeserializeMessage(ChatStorageJson.SerializeMessage(host.Chat.Messages.Single()));
        Assert.Equal(region, sent.Clone().Comments![2].BrowserSource);
        Assert.Empty(sent.Attachments);
        var prompt = (string)host.Invoke("ComposeModelPrompt", sent.Content, sent)!;
        Assert.Contains("1. On this part:\n> Earlier", prompt);
        Assert.Contains("2. On this browser element:", prompt);
        Assert.Contains(page.Url, prompt);
        Assert.Contains(page.Selector!, prompt);
        Assert.Contains("> <button> Buy\nComment: Move", prompt);
        Assert.Contains("3. On this browser region (attached comment-3.png)", prompt);
        Assert.DoesNotContain(region.CropBase64!, prompt);

        var options = new Microsoft.Copilot.MessageOptions { Prompt = prompt };
        ChatViewModel.ApplyMessageAttachments(options, ChatViewModel.BuildUserMessageAttachments(["notes.txt"]), sent.Comments);
        Assert.Collection(options.Attachments!,
            file => Assert.IsType<Microsoft.Copilot.AttachmentFile>(file),
            image =>
            {
                var blob = Assert.IsType<Microsoft.Copilot.AttachmentBlob>(image);
                Assert.Equal("comment-3.png", blob.DisplayName);
                Assert.Equal("image/png", blob.MimeType);
                Assert.Equal(region.CropBase64, blob.Data);
            });
    }

    [Fact]
    public void AddComment_GathersInTheComposer_AndMarksItsAnswer_ChangingTheSameWordsRatherThanRepeatingThem()
    {
        using var host = CommentHost.Create();
        var answer = host.AddAssistantMessage("Keep methods small and focused.");

        host.ViewModel.AddComment(answer.Id, "small", "Why?", "Lumi");
        host.ViewModel.AddComment(answer.Id, "focused", "", "Lumi");
        host.ViewModel.AddComment(answer.Id, "small", "Why small?", "Lumi");

        Assert.Equal(["small", "focused"], host.ViewModel.PendingComments.Select(static item => item.Comment.Quote));
        Assert.Equal("Why small?", host.ViewModel.PendingComments[0].Text);
        Assert.Equal([1, 2], host.ViewModel.PendingComments.Select(static item => item.Number));
        Assert.Equal("2 comments", host.ViewModel.PendingCommentsTitle);
        Assert.True(host.ViewModel.CanSendComments);
        Assert.Equal(["small", "focused"], host.AssistantItem(answer.Id).CommentHighlights!.Select(static mark => mark.Quote));

        host.ViewModel.ClearCommentsCommand.Execute(null);

        Assert.False(host.ViewModel.HasPendingComments);
        Assert.Null(host.AssistantItem(answer.Id).CommentHighlights);
    }

    [Fact]
    public void ACommentAtItsWords_ChangesOrRemovesTheComposersComment()
    {
        using var host = CommentHost.Create();
        var answer = host.AddAssistantMessage("Keep methods small.");
        host.ViewModel.AddComment(answer.Id, "small", "Why?", "Lumi");
        var highlight = Assert.Single(host.AssistantItem(answer.Id).CommentHighlights!);

        host.ViewModel.ApplyCommentRequest(answer.Id, "Lumi", "small", "Why so small?", highlight, isRemoval: false);
        Assert.Equal("Why so small?", Assert.Single(host.ViewModel.PendingComments).Text);
        Assert.Equal("Why so small?", Assert.Single(host.AssistantItem(answer.Id).CommentHighlights!).Comment);

        host.ViewModel.ApplyCommentRequest(answer.Id, "Lumi", "small", "",
            Assert.Single(host.AssistantItem(answer.Id).CommentHighlights!), isRemoval: true);
        Assert.Empty(host.ViewModel.PendingComments);
    }

    [Fact]
    public void PendingComments_StayWithTheirChat()
    {
        using var host = CommentHost.Create();
        var other = new Chat { Title = "other" };
        host.DataStore.Data.Chats.Add(other);
        host.ViewModel.AddComment(Guid.NewGuid(), "quoted", "note", null);

        host.ViewModel.CurrentChat = other;
        Assert.Empty(host.ViewModel.PendingComments);

        host.ViewModel.CurrentChat = host.Chat;
        Assert.Equal("note", Assert.Single(host.ViewModel.PendingComments).Text);
    }

    [Fact]
    public void QueuedComposerSend_TakesTheComments_EvenWithNothingTyped_ButARemoteSendDoesNot()
    {
        using var host = CommentHost.Create();
        host.ViewModel.AddComment(Guid.NewGuid(), "quoted", "note", "Lumi");

        Assert.Null(host.Invoke("QueueBusySendPrompt", host.Chat.Id, "", null, "Lumi Mobile", null, ChatRunOptions.None, null, null, null, null));
        host.Invoke("QueueBusySendPrompt", host.Chat.Id, "from the phone", null, "Lumi Mobile", null, ChatRunOptions.None, null, null, null, null);
        Assert.Null(host.Chat.Messages.Single().Comments);
        Assert.Single(host.ViewModel.PendingComments);

        host.Invoke("QueueBusySendPrompt", host.Chat.Id, "", null, null, null, ChatRunOptions.None, null, null, null, null);
        var sent = host.Chat.Messages.Last();
        Assert.Equal("", sent.Content);
        Assert.Equal("note", Assert.Single(sent.Comments!).Text);
        Assert.Empty(host.ViewModel.PendingComments);
    }

    [Fact]
    public void EditingAMessageWithComments_BringsThemBack_AndCancelRestoresTheDraftsOwn()
    {
        using var host = CommentHost.Create();
        var earlier = host.AddAssistantMessage("Earlier answer");
        var edited = new ChatMessage
        {
            Role = "user",
            Content = "",
            Comments = [new MessageComment { MessageId = earlier.Id, Quote = "Earlier", Text = "sent note" }]
        };
        host.Chat.Messages.Add(edited);
        var later = host.AddAssistantMessage("Later answer");
        host.ViewModel.AddComment(later.Id, "Later", "draft note", "Lumi");

        host.Invoke("BeginComposerEdit", edited);

        Assert.Equal("sent note", Assert.Single(host.ViewModel.PendingComments).Text);
        // Resending drops everything after the edited message, so only an earlier answer can be commented on.
        host.ViewModel.AddComment(later.Id, "Later", "refused", "Lumi");
        Assert.Single(host.ViewModel.PendingComments);

        host.Invoke("CancelComposerEditInternal", true, false);

        Assert.Equal("draft note", Assert.Single(host.ViewModel.PendingComments).Text);
        Assert.Equal("sent note", edited.Comments[0].Text);
    }

    private sealed class CommentHost : IDisposable
    {
        private CommentHost(ChatViewModel viewModel, DataStore dataStore, Chat chat)
        {
            ViewModel = viewModel;
            DataStore = dataStore;
            Chat = chat;
        }

        public ChatViewModel ViewModel { get; }
        public DataStore DataStore { get; }
        public Chat Chat { get; }

        public static CommentHost Create()
        {
            var dataStore = new DataStore(new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false,
                    NotificationsEnabled = false
                }
            });
            var chat = new Chat { Title = "comments" };
            dataStore.Data.Chats.Add(chat);
            return new CommentHost(new ChatViewModel(dataStore, TestCopilot.Shared) { CurrentChat = chat }, dataStore, chat);
        }

        public ChatMessage AddAssistantMessage(string content)
        {
            var message = new ChatMessage { Role = "assistant", Content = content, Author = "Lumi" };
            Chat.Messages.Add(message);
            ViewModel.Messages.Add(new ChatMessageViewModel(message));
            return message;
        }

        public AssistantMessageItem AssistantItem(Guid messageId)
            => ViewModel.TranscriptTurns
                .SelectMany(static turn => turn.Items)
                .OfType<AssistantMessageItem>()
                .Single(item => item.MessageId == messageId);

        public object? Invoke(string name, params object?[] args)
        {
            var method = typeof(ChatViewModel).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"Method {name} was not found.");
            return method.Invoke(ViewModel, args);
        }

        public void Dispose() => ViewModel.Dispose();
    }
}
