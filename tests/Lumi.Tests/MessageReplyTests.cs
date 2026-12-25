using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views;
using Lumi.Views.Controls;
using StrataTheme.Controls;
using Xunit;

using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.Tests;

/// <summary>
/// "Reply to": a user message can quote an earlier assistant message, or just the part of it the user
/// selected. These tests pin how the quote is captured, previewed, persisted, carried through forks and
/// transcript replays, framed for the model, and handed from the composer to exactly one outgoing message.
/// </summary>
public sealed class MessageReplyTests
{
    // ── Capturing and previewing the quote ──

    [Fact]
    public void Create_ReturnsNull_WhenThereIsNothingToQuote()
    {
        Assert.Null(MessageReplyFormatter.Create(Guid.NewGuid(), " \n\t ", isSelection: true, author: "Lumi"));
        Assert.Null(MessageReplyFormatter.Create(Guid.NewGuid(), null, isSelection: false, author: "Lumi"));
    }

    [Fact]
    public void Create_CleansRenderingArtifactsFromSelectedText_AndKeepsTheRestVerbatim()
    {
        var messageId = Guid.NewGuid();

        var reply = MessageReplyFormatter.Create(
            messageId,
            "Use \u2005Span<T>\u2005 here\r\n\r\n\r\nthen\uFFFC stop  ",
            isSelection: true,
            author: " Coding Lumi ");

        Assert.NotNull(reply);
        Assert.Equal(messageId, reply!.MessageId);
        // Blank lines survive (only artifacts go), so the quote can be found again in the rendered text.
        Assert.Equal("Use Span<T> here\n\n\nthen stop", reply.Quote);
        Assert.True(reply.IsSelection);
        Assert.Equal("Coding Lumi", reply.Author);
    }

    [Fact]
    public void Create_KeepsOnlyTheOpeningOfAWholeMessage_ButAWholeSelection()
    {
        var longText = string.Join(' ', Enumerable.Repeat("word", 700));

        var wholeMessage = MessageReplyFormatter.Create(Guid.NewGuid(), longText, isSelection: false, author: null)!;
        var selection = MessageReplyFormatter.Create(Guid.NewGuid(), longText, isSelection: true, author: null)!;

        Assert.True(wholeMessage.Quote.Length <= MessageReplyFormatter.MaxMessageQuoteLength);
        Assert.EndsWith("…", wholeMessage.Quote);
        Assert.DoesNotContain("wor…", wholeMessage.Quote);
        Assert.Equal(longText, selection.Quote);
        Assert.Null(wholeMessage.Author);
    }

    [Fact]
    public void BuildPreview_StripsMarkdownFromWholeMessageQuotes()
    {
        var reply = new MessageReply
        {
            Quote = "## Title\n\n1. **Bold** item with `code`\n- [link](https://example.com) and ![img](y.png)\n```csharp\nvar x = 1;\n```",
            IsSelection = false
        };

        Assert.Equal("Title Bold item with code link and img var x = 1;", MessageReplyFormatter.BuildPreview(reply));
    }

    [Fact]
    public void BuildPreview_KeepsSelectedTextVerbatimOnOneLine()
    {
        var reply = new MessageReply { Quote = "2 * 3 = **six**\n  maybe", IsSelection = true };

        Assert.Equal("2 * 3 = **six** maybe", MessageReplyFormatter.BuildPreview(reply));
        Assert.Equal("", MessageReplyFormatter.BuildPreview(null));
    }

    // ── What the model receives ──

    [Fact]
    public void ComposePrompt_FramesASelectionAsABlockQuoteAboveTheQuestion()
    {
        var reply = new MessageReply { Quote = "first line\n\nsecond line", IsSelection = true };

        var prompt = MessageReplyFormatter.ComposePrompt("What does this mean?", reply);

        Assert.Equal(
            "[Replying to this part of your earlier response]\n"
            + "> first line\n"
            + ">\n"
            + "> second line\n"
            + "\n"
            + "What does this mean?",
            prompt);
    }

    [Fact]
    public void ComposePrompt_NamesAWholeMessageReply_AndLeavesPlainMessagesUntouched()
    {
        var reply = new MessageReply { Quote = "Earlier answer", IsSelection = false };

        Assert.StartsWith("[Replying to your earlier response]\n> Earlier answer\n\n", MessageReplyFormatter.ComposePrompt("Thanks", reply));
        Assert.Equal("Just a message", MessageReplyFormatter.ComposePrompt("Just a message", null));
        Assert.Equal("Blank quote", MessageReplyFormatter.ComposePrompt("Blank quote", new MessageReply { Quote = " " }));
    }

    [Fact]
    public void DescribeForTranscript_ProducesAnInlineMarker()
    {
        var reply = new MessageReply { Quote = "the  second\nstep", IsSelection = true };

        Assert.Equal("(replying to: \"the second step\") ", MessageReplyFormatter.DescribeForTranscript(reply));
        Assert.Equal("", MessageReplyFormatter.DescribeForTranscript(null));
    }

    [Fact]
    public void SessionRecoveryReplay_KeepsTheReplyContextOfEarlierMessages()
    {
        var retained = new List<ChatMessage>
        {
            new() { Role = "assistant", Content = "Step one, then step two." },
            new()
            {
                Role = "user",
                Content = "Why step two?",
                ReplyTo = new MessageReply { Quote = "step two", IsSelection = true }
            }
        };
        var method = typeof(ChatViewModel).GetMethod(
            "BuildSessionRecoveryReplayPrompt",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        var replay = (string)method.Invoke(null, [retained, "next"])!;

        Assert.Contains("User: (replying to: \"step two\") Why step two?", replay);
    }

    // ── Persistence, copies and history ──

    [Fact]
    public void ReplyTo_RoundTripsThroughPersistence_AndClonesIndependently()
    {
        var sourceId = Guid.NewGuid();
        var original = new ChatMessage
        {
            Role = "user",
            Content = "Tell me more",
            ReplyTo = new MessageReply { MessageId = sourceId, Quote = "the quote", IsSelection = true, Author = "Lumi" }
        };

        var json = JsonSerializer.Serialize(new List<ChatMessage> { original }, AppDataJsonContext.Default.ListChatMessage);
        var restored = Assert.Single(JsonSerializer.Deserialize(json, AppDataJsonContext.Default.ListChatMessage)!);
        var clone = restored.Clone();
        clone.ReplyTo!.Quote = "changed";

        Assert.Equal(sourceId, restored.ReplyTo!.MessageId);
        Assert.Equal("the quote", restored.ReplyTo.Quote);
        Assert.True(restored.ReplyTo.IsSelection);
        Assert.Equal("Lumi", restored.ReplyTo.Author);
        Assert.NotSame(restored.ReplyTo, clone.ReplyTo);
        Assert.Equal("the quote", restored.ReplyTo.Quote);
    }

    [Fact]
    public void Fork_RepointsRepliesAtTheForkedCopyOfTheirSource()
    {
        var answer = new ChatMessage { Role = "assistant", Content = "Three tips" };
        var reply = new ChatMessage
        {
            Role = "user",
            Content = "Expand the second tip",
            ReplyTo = new MessageReply { MessageId = answer.Id, Quote = "second tip", IsSelection = true }
        };
        var messages = new List<ChatMessage> { new() { Role = "user", Content = "tips?" }, answer, reply };

        var fork = ChatForkFactory.CreateFork(new Chat { Title = "Tips" }, messages).Chat;

        var forkedAnswer = fork.Messages[1];
        var forkedReply = fork.Messages[2];
        Assert.NotEqual(answer.Id, forkedAnswer.Id);
        Assert.Equal(forkedAnswer.Id, forkedReply.ReplyTo!.MessageId);
        Assert.Equal(answer.Id, reply.ReplyTo!.MessageId);
    }

    [Fact]
    public void ForkAndEdit_OnAReply_HandsBackItsQuote_PointingAtTheCopiedAnswer()
    {
        var answer = new ChatMessage { Role = "assistant", Content = "Three tips" };
        var reply = new ChatMessage
        {
            Role = "user",
            Content = "Expand the second tip",
            ReplyTo = new MessageReply { MessageId = answer.Id, Quote = "second tip", IsSelection = true }
        };
        var messages = new List<ChatMessage> { new() { Role = "user", Content = "tips?" }, answer, reply };

        var plan = ChatForkFactory.CreateFork(new Chat { Title = "Tips" }, messages, reply.Id);

        Assert.Equal("Expand the second tip", plan.ComposerPrefill);
        Assert.Equal("second tip", plan.ComposerReply!.Quote);
        Assert.Equal(plan.Chat.Messages[1].Id, plan.ComposerReply.MessageId);
        Assert.Null(ChatForkFactory.CreateFork(new Chat { Title = "Tips" }, messages, messages[0].Id).ComposerReply);
    }

    [Fact]
    public void AssistantMessageItem_OffersReplyOnlyWhenItHasText()
    {
        var withText = new AssistantMessageItem(
            new ChatMessageViewModel(new ChatMessage { Role = "assistant", Content = "An answer" }),
            showTimestamps: false);
        var filesOnly = new AssistantMessageItem(
            new ChatMessageViewModel(new ChatMessage { Role = "assistant", Content = "" }),
            showTimestamps: false);

        Assert.True(withText.CanReply);
        Assert.False(filesOnly.CanReply);
    }

    [Fact]
    public async Task ReadChat_ShowsWhatAUserMessageRepliedTo()
    {
        var now = DateTimeOffset.Now;
        var chat = new Chat
        {
            Title = "Reply history",
            UpdatedAt = now,
            Messages =
            [
                new ChatMessage { Role = "assistant", Content = "Use a dictionary here.", Timestamp = now },
                new ChatMessage
                {
                    Role = "user",
                    Content = "Why not a list?",
                    Timestamp = now,
                    ReplyTo = new MessageReply { Quote = "Use a dictionary", IsSelection = true }
                }
            ]
        };
        var store = new DataStore(new AppData { Chats = [chat] });
        var service = new ChatHistoryService(store, null, () => now);

        var transcript = await service.ReadChatAsync(chat.Id.ToString());

        Assert.Contains("User: (replying to: \"Use a dictionary\") Why not a list?", transcript);
    }

    [Fact]
    public void UserMessageItem_ExposesTheQuoteAndJumpsBackToItsSource()
    {
        var reply = new MessageReply { MessageId = Guid.NewGuid(), Quote = "Keep methods small", IsSelection = true };
        MessageReply? opened = null;
        var item = new UserMessageItem(
            new ChatMessageViewModel(new ChatMessage { Role = "user", Content = "Why?", ReplyTo = reply }),
            showTimestamps: false,
            openReplySourceAction: source => opened = source);
        var plain = new UserMessageItem(
            new ChatMessageViewModel(new ChatMessage { Role = "user", Content = "Hi" }),
            showTimestamps: false);

        item.OpenReplySourceCommand.Execute(null);

        Assert.True(item.HasReply);
        Assert.Same(item, item.DisplayReply);
        Assert.Equal("Keep methods small", item.ReplyPreview);
        Assert.Equal("Lumi", item.ReplyAuthor);
        Assert.Same(reply, opened);
        Assert.False(plain.HasReply);
        Assert.Null(plain.DisplayReply);
    }

    // ── The composer's pending reply ──

    [Fact]
    public void BeginReply_ShowsAPendingQuote_MarksItsSource_AndCancelClearsIt()
    {
        using var host = ReplyHost.Create();
        var answer = host.AddAssistantMessage("Keep methods small and focused.");

        host.ViewModel.BeginReply(answer.Id, "small and focused", isSelection: true, author: "Lumi");

        Assert.True(host.ViewModel.HasPendingReply);
        Assert.Equal("small and focused", host.ViewModel.PendingReplyPreview);
        Assert.Equal("Replying to Lumi", host.ViewModel.PendingReplyTitle);
        Assert.Equal("Ask about this…", host.ViewModel.ComposerPlaceholder);
        Assert.True(host.AssistantItem(answer.Id).IsReplySource);

        host.ViewModel.CancelReplyCommand.Execute(null);

        Assert.False(host.ViewModel.HasPendingReply);
        Assert.False(host.AssistantItem(answer.Id).IsReplySource);
        Assert.NotEqual("Ask about this…", host.ViewModel.ComposerPlaceholder);
    }

    [Fact]
    public void PendingReply_StaysWithItsChat_WhenSwitchingChats()
    {
        using var host = ReplyHost.Create();
        var other = new Chat { Title = "other" };
        host.DataStore.Data.Chats.Add(other);

        host.ViewModel.BeginReply(Guid.NewGuid(), "quoted", isSelection: true, author: null);
        var reply = host.ViewModel.PendingReply;

        host.ViewModel.CurrentChat = other;
        Assert.Null(host.ViewModel.PendingReply);

        host.ViewModel.CurrentChat = host.Chat;
        Assert.Same(reply, host.ViewModel.PendingReply);
    }

    [Fact]
    public void QueuedComposerSend_TakesThePendingReply_ButARemoteSendDoesNot()
    {
        using var host = ReplyHost.Create();
        host.ViewModel.BeginReply(Guid.NewGuid(), "quoted", isSelection: true, author: "Lumi");
        var reply = host.ViewModel.PendingReply;

        host.Invoke("QueueBusySendPrompt", host.Chat.Id, "from the phone", null, "Lumi Mobile", null, ChatRunOptions.None, null, null, null);
        Assert.Null(host.Chat.Messages.Single().ReplyTo);
        Assert.Same(reply, host.ViewModel.PendingReply);

        host.Invoke("QueueBusySendPrompt", host.Chat.Id, "from the composer", null, null, null, ChatRunOptions.None, null, null, null);
        Assert.Same(reply, host.Chat.Messages.Last().ReplyTo);
        Assert.Null(host.ViewModel.PendingReply);
    }

    [Fact]
    public void EditingAReply_ShowsItsQuote_AndCancelRestoresTheDraftReply()
    {
        using var host = ReplyHost.Create();
        var edited = new ChatMessage
        {
            Role = "user",
            Content = "Why?",
            ReplyTo = new MessageReply { MessageId = Guid.NewGuid(), Quote = "edited quote", IsSelection = true }
        };
        host.Chat.Messages.Add(edited);
        host.ViewModel.BeginReply(Guid.NewGuid(), "draft quote", isSelection: true, author: null);
        var draftReply = host.ViewModel.PendingReply;

        host.Invoke("BeginComposerEdit", edited);

        Assert.True(host.ViewModel.IsEditingMessage);
        Assert.Equal("edited quote", host.ViewModel.PendingReply!.Quote);
        Assert.NotSame(edited.ReplyTo, host.ViewModel.PendingReply);

        host.Invoke("CancelComposerEditInternal", true, false);

        Assert.False(host.ViewModel.IsEditingMessage);
        Assert.Same(draftReply, host.ViewModel.PendingReply);
    }

    [Fact]
    public void WhileEditing_OnlyAnAnswerBeforeTheEditedMessageCanBeQuoted()
    {
        using var host = ReplyHost.Create();
        var earlierAnswer = host.AddAssistantMessage("Earlier answer");
        var edited = new ChatMessage { Role = "user", Content = "Edit me" };
        host.Chat.Messages.Add(edited);
        var laterAnswer = host.AddAssistantMessage("Later answer");
        host.Invoke("BeginComposerEdit", edited);

        // The later answer is dropped when the edit is resent, so quoting it is refused.
        host.ViewModel.BeginReply(laterAnswer.Id, "Later", isSelection: true, author: "Lumi");
        Assert.Null(host.ViewModel.PendingReply);

        host.ViewModel.BeginReply(earlierAnswer.Id, "Earlier", isSelection: true, author: "Lumi");
        Assert.Equal(earlierAnswer.Id, host.ViewModel.PendingReply!.MessageId);
    }

    private sealed class ReplyHost : IDisposable
    {
        private ReplyHost(ChatViewModel viewModel, DataStore dataStore, Chat chat)
        {
            ViewModel = viewModel;
            DataStore = dataStore;
            Chat = chat;
        }

        public ChatViewModel ViewModel { get; }
        public DataStore DataStore { get; }
        public Chat Chat { get; }

        public static ReplyHost Create()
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
            var chat = new Chat { Title = "reply" };
            dataStore.Data.Chats.Add(chat);

            var viewModel = new ChatViewModel(dataStore, TestCopilot.Shared)
            {
                CurrentChat = chat
            };
            return new ReplyHost(viewModel, dataStore, chat);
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

/// <summary>
/// The select-to-reply flow end to end through the real view: selecting words in an answer floats
/// Strata's Reply pill, and the pill hands exactly those words to the composer as a reply that the
/// composer shows, the answer stays marked as the reply source, and Escape dismisses.
/// </summary>
[Collection("Headless UI")]
public sealed class ChatViewReplyWiringTests
{
    [Fact]
    public async Task SelectingAnswerText_ThenPill_QuotesThatSelectionInTheComposer()
    {
        using var session = HeadlessTestSession.Start();

        const string excerpt = "small and focused";
        var chat = new Chat { Title = "Replies" };
        var answer = new ChatMessage
        {
            Role = "assistant",
            Author = "Lumi",
            Content = "Keep each method small and focused on one job."
        };
        chat.Messages.AddRange([new ChatMessage { Role = "user", Content = "How do I keep code clean?" }, answer]);
        var data = new AppData
        {
            Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false }
        };
        data.Chats.Add(chat);

        var pillShown = false;
        MessageReply? pending = null;
        var cardVisible = false;
        var markedAsSource = false;
        var clearedByEscape = false;

        await session.Dispatch(async () =>
        {
            Lumi.Localization.Loc.Load("en");
            var vm = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = vm };
            var window = new Window { Width = 1000, Height = 800, Content = view };
            window.Show();
            try
            {
                await PumpAsync();
                await vm.LoadChatAsync(chat);

                StrataChatMessage? message = null;
                for (var i = 0; i < 40 && (message = FindAnswer(view)) is null; i++)
                    await PumpAsync();
                Assert.NotNull(message);

                var text = message!.GetVisualDescendants()
                    .OfType<SelectableTextBlock>()
                    .First(block => block.Text?.Contains(excerpt, StringComparison.Ordinal) == true);
                // Realization can attach the answer while the opening overlay still owns
                // input and the composer hasn't received its initial focus yet.
                await WaitForScrollToSettleAsync(text.GetVisualAncestors().OfType<ScrollViewer>().Last());
                Assert.False(view.IsChatSurfaceLoading);
                Assert.True(text.IsEffectivelyVisible && text.Bounds.Height > 0);
                var start = text.Text!.IndexOf(excerpt, StringComparison.Ordinal);
                DragSelect(window, text, start, start + excerpt.Length);
                await PumpAsync();

                Assert.Equal(excerpt, text.SelectedText);
                var popup = Assert.IsType<Popup>(SelectionReplyPopup(message));
                pillShown = popup.IsOpen;
                Press(SelectionAction(popup, "PART_SelectionReplyButton"));
                await PumpAsync();

                pending = vm.PendingReply;
                cardVisible = view.FindControl<Border>("ComposerReplyCard")!.IsVisible;
                markedAsSource = message.IsReplySource;

                var input = view.FindControl<StrataChatComposer>("Composer")!
                    .GetVisualDescendants()
                    .OfType<TextBox>()
                    .Single(box => box.Name == "PART_Input");
                input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                clearedByEscape = vm.PendingReply is null;
            }
            finally
            {
                window.Close();
                vm.Dispose();
            }
        }, CancellationToken.None);

        Assert.True(pillShown, "Selecting text in an answer should float the Reply pill.");
        Assert.NotNull(pending);
        Assert.Equal(excerpt, pending!.Quote);
        Assert.True(pending.IsSelection);
        Assert.Equal(answer.Id, pending.MessageId);
        Assert.Equal("Lumi", pending.Author);
        Assert.True(cardVisible, "The composer should show the pending reply.");
        Assert.True(markedAsSource, "The replied-to answer should stay marked while the reply is composed.");
        Assert.True(clearedByEscape, "Escape in the composer should dismiss the pending reply.");
    }

    private static StrataChatMessage? FindAnswer(Visual root)
        => root.GetVisualDescendants()
            .OfType<StrataChatMessage>()
            .FirstOrDefault(message => message.CanReply && message.DataContext is AssistantMessageItem);

    [Theory]
    [InlineData("en", false, "Reply", "Comment", "Ask")]
    [InlineData("he", true, "השב", "שאל")]
    public async Task AskLumi_SelectionPillTakesTheExcerptWithoutChangingTheMainReply(
        string language, bool streaming, params string[] expectedActions)
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);
        data.Settings.Language = language;
        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, window) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var item = Assert.IsType<AssistantMessageItem>(message.DataContext);
                item.IsStreaming = streaming;
                vm.IsBusy = streaming;
                vm.PromptText = "An unsent draft";
                vm.BeginReply(answer.Id, "My original quote", true, "Lumi");
                vm.AddComment(answer.Id, "Name things clearly", "Keep this note", "Lumi");
                await WaitForScrollToSettleAsync(message.GetVisualAncestors().OfType<ScrollViewer>().Last());

                const string excerpt = "small and focused";
                var text = AnswerText(message, excerpt);
                var start = StrataTextSelection.GetSelectableText(text).IndexOf(excerpt, StringComparison.Ordinal);
                DragSelect(window, text, start, start + excerpt.Length);
                await PumpAsync();

                var popup = Assert.IsType<Popup>(SelectionReplyPopup(message));
                Assert.True(popup.IsOpen);
                var ask = SelectionAction(popup, "PART_SelectionAskButton");
                Assert.True(ask.IsEffectivelyVisible);
                var elements = Assert.IsAssignableFrom<Control>(popup.Child).GetLogicalDescendants().ToArray();
                var actions = elements.OfType<Button>().Where(button => button.IsVisible);
                Assert.Equal(expectedActions, actions.Select(Avalonia.Automation.AutomationProperties.GetName));
                var dividers = elements.OfType<Border>()
                    .Count(border => border.Classes.Contains("strata-selection-divider") && border.IsVisible);
                Assert.Equal(expectedActions.Length - 1, dividers);

                Press(ask);
                await PumpAsync();

                Assert.False(popup.IsOpen);
                var host = view.FindControl<ContentControl>("SideChatHost")!;
                var side = Assert.IsType<SideChatViewModel>(host.Content);
                Assert.Equal(excerpt, side.Selection);
                Assert.Empty(side.Turns);
                Assert.True(host.FindDescendantOfType<StrataChatComposer>()!.IsKeyboardFocusWithin);
                Assert.Equal("An unsent draft", vm.PromptText);
                Assert.Equal("My original quote", vm.PendingReply?.Quote);
                Assert.Equal("Keep this note", Assert.Single(vm.PendingComments).Text);
                Assert.Equal(streaming, vm.IsBusy);
            });
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("selection")]
    [InlineData("message")]
    [InlineData("background")]
    public async Task AskLumi_RightClickOpensAnIndependentComposerEvenWhileBusy(string target)
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);
        data.Settings.ShowAnimations = false;
        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, window) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                var host = view.FindControl<ContentControl>("SideChatHost")!;
                Assert.Null(host.Content);
                vm.PromptText = "Keep this draft";
                vm.BeginReply(answer.Id, "A different quote", true, "Lumi");
                vm.IsBusy = true;
                await WaitForScrollToSettleAsync(shell.TranscriptScrollViewer!);
                var offset = shell.TranscriptScrollViewer!.Offset;
                const string words = "small and focused";
                var block = AnswerText(message, words);
                var start = StrataTextSelection.GetSelectableText(block).IndexOf(words, StringComparison.Ordinal);
                if (target == "selection")
                    DragSelect(window, block, start, start + words.Length);
                var point = target == "background" ? shell.TranslatePoint(new Point(12, 160), window)!.Value
                    : block.TranslatePoint(block.TextLayout.HitTestTextPosition(start + 1).Center, window)!.Value;
                window.MouseDown(point, MouseButton.Right);
                window.MouseUp(point, MouseButton.Right);
                await PumpAsync();

                var menu = Assert.IsType<ContextMenu>(target == "background" ? shell.ContextMenu : message.ContextMenu);
                Assert.True(menu.IsOpen);
                var items = menu.ItemsSource!.OfType<MenuItem>().ToList();
                var ask = Assert.Single(items, item => item.Name == "AskLumiMenuItem");
                if (target != "background")
                    Assert.Contains(items, item => item.Name == "CopyAsMenuItem");
                if (target == "selection")
                    Assert.Contains(items, item => item.Name == "CommentMenuItem");
                ask.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.Close();
                await PumpAsync();

                var side = Assert.IsType<SideChatViewModel>(host.Content);
                Assert.Equal(target == "selection" ? words : null, side.Selection);
                var composer = Assert.Single(host.GetVisualDescendants().OfType<StrataChatComposer>());
                Assert.True(composer.IsEffectivelyVisible && composer.Bounds.Height > 0);
                Assert.False(composer.IsBusy);
                var input = composer.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "PART_Input");
                Assert.True(input.IsFocused);
                input.Text = "Only a side question";
                await PumpAsync();
                Assert.Equal("Only a side question", side.Draft);
                Assert.False(host.IsVisualAncestorOf((Visual)window.InputHitTest(new Point(20, 520))!));
                var minimize = host.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SideChatMinimize");
                minimize.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(composer.IsEffectivelyVisible);
                var restore = host.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SideChatRestore");
                restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await PumpAsync();
                Assert.True(input.IsFocused);
                Assert.Equal("Only a side question", input.Text);
                Assert.Equal(target == "selection" ? words : null, side.Selection);
                input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                await PumpAsync();
                Assert.Null(host.Content);
                Assert.True(view.FindControl<StrataChatComposer>("Composer")!.IsKeyboardFocusWithin);
                Assert.Equal("Keep this draft", vm.PromptText);
                Assert.Equal("A different quote", vm.PendingReply?.Quote);
                Assert.True(vm.IsBusy);
                Assert.Equal(offset, shell.TranscriptScrollViewer.Offset);
                Assert.Equal(2, chat.Messages.Count);
            });
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AskLumi_TableMenuKeepsTheTableCopyFormatsAlongsideAsk()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);
        answer.Content = "| Train | Time |\n|---|---|\n| Blue line | 17:20 |";
        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (_, view, window) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var cell = AnswerText(message, "Blue line");
                var table = cell.GetVisualAncestors().OfType<Border>().Single(b => b.Name == "MarkdownTable");
                await WaitForScrollToSettleAsync(message.GetVisualAncestors().OfType<ScrollViewer>().Last());
                var point = cell.TranslatePoint(cell.TextLayout.HitTestTextPosition(2).Center, window)!.Value;
                window.MouseDown(point, MouseButton.Right);
                window.MouseUp(point, MouseButton.Right);
                await PumpAsync();

                var menu = Assert.IsType<ContextMenu>(table.ContextMenu);
                Assert.True(menu.IsOpen);
                var ask = Assert.Single(menu.Items.OfType<MenuItem>(), item => item.Name == "AskLumiMenuItem");
                var copy = table.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "PART_CopyTableButton");
                var formats = copy.ContextMenu!.Items.OfType<MenuItem>().Select(item => item.Header).ToArray();
                Assert.Equal(3, formats.Length);
                Assert.Equal(formats, menu.Items.OfType<MenuItem>().Except([ask]).Select(item => item.Header));
                ask.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.Close();
                await PumpAsync();
                var host = view.FindControl<ContentControl>("SideChatHost")!;
                Assert.Null(Assert.IsType<SideChatViewModel>(host.Content).Selection);
            });
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AskLumi_QueuedFollowUpEnteringTheTranscriptLeavesTypingInTheSideComposer()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);
        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, _) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var queued = new ChatMessage { Role = "user", Content = "Next task" };
                chat.WaitingSends.Add(queued);
                message.RaiseEvent(new StrataAskRequestedEventArgs(StrataChatMessage.AskRequestedEvent, "one job"));
                await PumpAsync();
                var host = view.FindControl<ContentControl>("SideChatHost")!;
                var input = host.FindDescendantOfType<StrataChatComposer>()!;
                Assert.True(input.IsKeyboardFocusWithin);

                // Run the actual dequeue, stopping before the send would contact a model.
                typeof(ChatViewModel).GetMethod("TryTakeWaitingSend", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(vm, [chat, false, null]);
                await PumpAsync();
                Assert.Same(queued, chat.Messages.Last());
                Assert.True(input.IsKeyboardFocusWithin);
            });
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AskLumi_LongSideConversationLeavesSearchUsableInAShortWindow()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);
        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, window) =>
            {
                await WaitForAnswerAsync(view, answer.Id);
                window.Height = 510;
                var side = vm.CreateSideChat(chat);
                side.Turns.Add(new SideChatTurn("How?", null)
                {
                    Answer = string.Join('\n', Enumerable.Repeat("Here is another step.", 30)), IsStreaming = false
                });
                var host = view.FindControl<ContentControl>("SideChatHost")!;
                host.Content = side;
                await PumpAsync();
                view.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent, Key = Key.F,
                    KeyModifiers = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control
                });
                var history = host.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Name == "SideChatHistory");
                await WaitForScrollToSettleAsync(history);
                Assert.True(history.Extent.Height > history.Viewport.Height);
                var search = view.FindControl<TextBox>("SearchInput")!;
                Assert.True(search.IsFocused);
                using var frame = window.CaptureRenderedFrame();
                var center = search.TranslatePoint(new Point(search.Bounds.Width / 2, search.Bounds.Height / 2), window)!.Value;
                Assert.Same(search, ((Visual)window.InputHitTest(center)!).FindAncestorOfType<TextBox>(includeSelf: true));
                Assert.True(host.FindDescendantOfType<StrataChatComposer>()!.IsEffectivelyVisible);
            });
        }, CancellationToken.None);
    }

    [SkippableFact]
    public async Task AskLumi_RestoringAfterACompleteFoldActuallyRendersTheCardAgain()
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("LUMI_COMPOSER_MOTION_RENDER") == "1",
            "Run this method alone with LUMI_COMPOSER_MOTION_RENDER=1 for real-pixel verification.");
        using var session = HeadlessTestSession.Start(typeof(SkiaHeadlessTestApp));
        var (chat, answer, data) = CreateMarkdownChat(0);
        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, window) =>
            {
                await WaitForAnswerAsync(view, answer.Id);
                var host = view.FindControl<ContentControl>("SideChatHost")!;
                host.Content = vm.CreateSideChat(chat);
                window.Background = Brushes.Black;
                await PumpAsync();
                // IsVisible can be true while the renderer still holds the last frame's zero opacity.
                var marker = host.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SideChatActions");
                marker.Background = Brushes.Lime;
                var point = marker.TranslatePoint(new Point(6, marker.Bounds.Height / 2), window)!.Value;
                int Pixel()
                {
                    window.UpdateLayout();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    using var image = window.CaptureRenderedFrame();
                    using var frame = image!.Lock();
                    return System.Runtime.InteropServices.Marshal.ReadInt32(frame.Address + (int)point.Y * frame.RowBytes + (int)point.X * 4);
                }
                void Click(string name) => host.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name)
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                var before = Pixel();
                Click("SideChatMinimize");
                _ = Pixel();
                await Task.Delay(350);
                Assert.NotEqual(before, Pixel());
                Click("SideChatRestore");
                await PumpAsync();
                _ = Pixel();
                await Task.Delay(350);
                Assert.Equal(before, Pixel());
            });
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AskLumi_MinimizeCanReverseAndCloseNeverRemovesANewCard()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);
        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, window) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var host = view.FindControl<ContentControl>("SideChatHost")!;
                var side = vm.CreateSideChat(chat);
                side.Draft = "Still writing";
                host.Content = side;
                await PumpAsync();

                var card = host.FindDescendantOfType<FlyoutPresenter>()!;
                void PressButton(string name) => host.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                PressButton("SideChatMinimize");
                Assert.True(side.IsMinimized);
                Assert.True(card.IsEffectivelyVisible);
                Assert.False(card.IsHitTestVisible);
                var pill = host.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SideChatRestore");
                Assert.True(StrataTheme.Animation.SlideFadeEntrance.IsCompositedRunning(pill));
                PressButton("SideChatRestore");
                await PumpAsync();
                Assert.True(card.IsHitTestVisible);
                Assert.False(side.IsMinimized);
                Assert.Equal("Still writing", side.Draft);

                PressButton("SideChatClose");
                Assert.False(card.IsHitTestVisible);
                message.RaiseEvent(new ContextRequestedEventArgs());
                await PumpAsync();
                var menu = message.ContextMenu!;
                menu.ItemsSource!.OfType<MenuItem>().Single(item => item.Name == "AskLumiMenuItem")
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.Close();
                var next = Assert.IsType<SideChatViewModel>(host.Content);
                Assert.NotSame(side, next);
                Assert.Empty(next.Draft);
                await Task.Delay(300);
                Assert.Same(next, host.Content);
                Assert.True(host.FindDescendantOfType<FlyoutPresenter>()!.IsHitTestVisible);

                PressButton("SideChatClose");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                while (host.Content is not null)
                    await Task.Delay(10, timeout.Token);
                Assert.True(view.FindControl<StrataChatComposer>("Composer")!.IsKeyboardFocusWithin);
            });
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AskLumi_StreamsAndCancelsOnlyTheSideQuestionAndDiscardsItOnChatSwitch()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);
        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, window) =>
            {
                await WaitForAnswerAsync(view, answer.Id);
                vm.PromptText = "Unsent main draft";
                var host = view.FindControl<ContentControl>("SideChatHost")!;
                var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                CancellationToken received = default;
                var side = new SideChatViewModel(chat, new DataStore(data), vm.GetStreamingAssistantMessage, (_, stream, ct) =>
                {
                    received = ct;
                    stream("Partial");
                    return response.Task;
                });
                host.Content = side;
                side.Quote("selected words");
                side.Draft = "Explain that";
                await PumpAsync();
                var composer = Assert.Single(host.GetVisualDescendants().OfType<StrataChatComposer>());
                var input = composer.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "PART_Input");
                input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                await PumpAsync();
                Assert.True(composer.IsBusy);
                Assert.True(input.IsReadOnly);
                Assert.Equal("Partial", Assert.Single(side.Turns).Answer);
                Assert.False(vm.IsBusy);
                await window.Clipboard!.SetTextAsync("Do not replace the stop button with Steer");
                input.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent, Key = Key.V,
                    KeyModifiers = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control
                });
                await PumpAsync();
                Assert.Empty(side.Draft);
                composer.StopCommand!.Execute(null);
                await side.SendCommand.ExecutionTask!;
                Assert.True(received.IsCancellationRequested);
                Assert.Empty(side.Turns);
                Assert.Equal("Explain that", side.Draft);
                Assert.Equal("selected words", side.Selection);
                Assert.Null(side.Error);
                Assert.Equal("Unsent main draft", vm.PromptText);

                var resend = side.SendCommand.ExecuteAsync(null);
                Assert.False(received.IsCancellationRequested);
                vm.CurrentChat = new Chat { Title = "Another chat" };
                await resend.WaitAsync(TimeSpan.FromSeconds(5));
                response.SetResult("Late answer");
                await PumpAsync();
                Assert.True(received.IsCancellationRequested);
                Assert.Null(host.Content);
                Assert.Empty(side.Turns);
                Assert.Equal(2, chat.Messages.Count);
            });
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AskLumi_FailedQuestionIsRestoredAndOnlySuccessfulExchangesReachFollowUps()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var (chat, _, data) = CreateMarkdownChat(fillerTurns: 0);
            var requests = new List<string>();
            var side = new SideChatViewModel(chat, new DataStore(data), _ => null, (prompt, _, _) =>
            {
                requests.Add(prompt);
                return Task.FromResult(requests.Count == 1 ? "" : "The corrected answer");
            });
            side.Quote("the excerpt");
            side.Draft = "The failed question";
            await side.SendCommand.ExecuteAsync(null);
            Assert.NotEmpty(side.Error!);
            Assert.Empty(side.Turns);
            Assert.Equal("The failed question", side.Draft);
            Assert.Equal("the excerpt", side.Selection);

            side.ClearSelectionCommand.Execute(null);
            side.Draft = "Replacement";
            await side.SendCommand.ExecuteAsync(null);
            Assert.Null(side.Error);
            Assert.Equal("The corrected answer", Assert.Single(side.Turns).Answer);
            Assert.DoesNotContain("the excerpt", requests[1]);
            Assert.DoesNotContain("The failed question", requests[1]);
        }, CancellationToken.None);
    }

    // ── Comments: the pill's Comment, its editor at the text, the marks, and the composer's card ──

    [Fact]
    public async Task SelectingAnswerText_ThenComment_WritesItAtTheText_AndTheComposerCarriesIt()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);
        var editorOpened = false;
        var editorFocused = false;
        var draftMarked = false;
        var draftCleared = false;
        PendingCommentItem? pending = null;
        var cardVisible = false;
        var selectionCleared = false;
        var marks = 0;
        string? placeholder = null;
        var canSendWithoutText = false;

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, window) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var text = AnswerText(message, "small and focused");
                await WaitForScrollToSettleAsync(text.GetVisualAncestors().OfType<ScrollViewer>().Last());
                SelectText(text, "small and focused");
                await ReleaseAsync(window, text);

                var popup = Assert.IsType<Popup>(SelectionReplyPopup(message));
                Press(SelectionAction(popup, "PART_SelectionCommentButton"));
                for (var i = 0; i < 5; i++)
                    await PumpAsync();

                editorOpened = popup.IsOpen && message.IsCommentEditorOpen;
                // The words stay marked while the comment is written, even once the selection gives way to the editor.
                draftMarked = HighlightMarks(message).Any(mark => mark.IsDraft && mark.Block == text);
                var box = Assert.IsType<TextBox>(message.CommentEditorBox);
                editorFocused = box.IsFocused;
                box.Text = "Why only one job?";
                box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                for (var i = 0; i < 5; i++)
                    await PumpAsync();

                pending = vm.PendingComments.SingleOrDefault();
                cardVisible = view.FindControl<Border>("ComposerCommentsCard")!.IsVisible;
                selectionCleared = string.IsNullOrEmpty(text.SelectedText);
                marks = await WaitForHighlightMarksAsync(message);
                draftCleared = !HighlightMarks(message).Any(mark => mark.IsDraft || mark.IsActive);
                placeholder = vm.ComposerPlaceholder;
                canSendWithoutText = view.FindControl<StrataChatComposer>("Composer")!.CanSendWithoutPrompt;
            });
        }, CancellationToken.None);

        Assert.True(editorOpened, "Comment should turn the pill into an editor at the selection.");
        Assert.True(editorFocused, "The editor should take the keyboard, so the comment can be typed at once.");
        Assert.True(draftMarked, "The words being commented on stay marked while the editor is open.");
        Assert.NotNull(pending);
        Assert.Equal("small and focused", pending!.Comment.Quote);
        Assert.Equal("Why only one job?", pending.Text);
        Assert.Equal(answer.Id, pending.Comment.MessageId);
        Assert.True(cardVisible, "The composer should show the comments the next message carries.");
        Assert.True(selectionCleared, "Once commented on, the words give way to their mark.");
        Assert.True(marks > 0, "The commented words should stay marked in the answer.");
        Assert.True(draftCleared, "Once written, the draft's mark gives way to the comment's own.");
        Assert.Equal("Add a message, or send your comments\u2026", placeholder);
        Assert.True(canSendWithoutText, "Comments can be sent with nothing typed.");
    }

    [Fact]
    public async Task ClickingCommentedWords_OpensTheComment_ToChangeOrRemoveIt()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);
        string? openedWith = null;
        string? changedTo = null;
        var removed = false;
        var markGone = false;

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, window) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var text = AnswerText(message, "small and focused");
                await WaitForScrollToSettleAsync(text.GetVisualAncestors().OfType<ScrollViewer>().Last());
                vm.AddComment(answer.Id, "small and focused", "Why?", "Lumi");
                Assert.True(await WaitForHighlightMarksAsync(message) > 0);

                var inside = (text.Inlines?.Text ?? text.Text)!.IndexOf("small and focused", StringComparison.Ordinal) + 3;
                await ClickTextAsync(window, text, inside);
                var box = Assert.IsType<TextBox>(message.CommentEditorBox);
                Assert.True(message.IsCommentEditorOpen, "A click on the marked words should open their comment.");
                Assert.Contains(HighlightMarks(message), mark => mark.IsActive && !mark.IsDraft);
                openedWith = box.Text;
                box.Text = "Why only one?";
                box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                await PumpAsync();
                changedTo = vm.PendingComments.Single().Text;
                Assert.DoesNotContain(HighlightMarks(message), mark => mark.IsActive);

                await ClickTextAsync(window, text, inside);
                var popup = Assert.IsType<Popup>(SelectionReplyPopup(message));
                SelectionAction(popup, "PART_CommentRemoveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for (var i = 0; i < 5; i++)
                    await PumpAsync();
                removed = vm.PendingComments.Count == 0;
                markGone = !message.GetVisualChildren().OfType<StrataCommentHighlightLayer>().Any();
            });
        }, CancellationToken.None);

        Assert.Equal("Why?", openedWith);
        Assert.Equal("Why only one?", changedTo);
        Assert.True(removed, "Remove should take the comment out of the composer.");
        Assert.True(markGone, "A removed comment leaves no mark behind.");
    }

    [Fact]
    public async Task ComposerCard_ChangesACommentInPlace_AndRemovesIt()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);
        var editorFocused = false;
        string? saved = null;
        string? afterEscape = null;
        var removedByCross = false;

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, _) =>
            {
                await WaitForAnswerAsync(view, answer.Id);
                vm.AddComment(answer.Id, "small and focused", "", "Lumi");
                vm.AddComment(answer.Id, "Name things clearly", "Which names?", "Lumi");
                await PumpAsync();
                var list = view.FindControl<ItemsControl>("ComposerCommentList")!;
                var first = vm.PendingComments[0];

                // A comment that only points at its words offers to add some; clicking there edits it in place.
                list.GetVisualDescendants().OfType<Button>()
                    .First(button => button.Classes.Contains("composer-comment-text") && ReferenceEquals(button.DataContext, first))
                    .Command!.Execute(null);
                for (var i = 0; i < 5; i++)
                    await PumpAsync();
                var editor = list.GetVisualDescendants().OfType<TextBox>().Single(box => ReferenceEquals(box.DataContext, first));
                editorFocused = editor.IsFocused;
                editor.Text = "Too vague";
                editor.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                await PumpAsync();
                saved = first.Text;

                first.EditCommand.Execute(null);
                for (var i = 0; i < 5; i++)
                    await PumpAsync();
                editor = list.GetVisualDescendants().OfType<TextBox>().Single(box => ReferenceEquals(box.DataContext, first));
                editor.Text = "discarded";
                editor.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                await PumpAsync();
                afterEscape = first.Text;

                first.RemoveCommand.Execute(null);
                await PumpAsync();
                removedByCross = vm.PendingComments.Count == 1 && vm.PendingComments[0].Text == "Which names?";
            });
        }, CancellationToken.None);

        Assert.True(editorFocused, "Editing a comment in the composer puts the caret in it.");
        Assert.Equal("Too vague", saved);
        Assert.Equal("Too vague", afterEscape);
        Assert.True(removedByCross);
    }

    private static SelectableTextBlock AnswerText(StrataChatMessage message, string excerpt)
        => message.GetVisualDescendants().OfType<SelectableTextBlock>()
            .First(block => block.FindAncestorOfType<StrataCodeBlock>() is null
                && (block.Inlines?.Text ?? block.Text)?.Contains(excerpt, StringComparison.Ordinal) == true);

    /// <summary>How many line marks the message draws over commented words, once its layout has run.</summary>
    private static async Task<int> WaitForHighlightMarksAsync(StrataChatMessage message)
    {
        for (var i = 0; i < 20; i++)
        {
            if (message.GetVisualChildren().OfType<StrataCommentHighlightLayer>().SingleOrDefault() is { Marks.Count: > 0 } layer)
                return layer.Marks.Count;
            await PumpAsync();
        }

        return 0;
    }

    private static IReadOnlyList<StrataCommentHighlightLayer.Mark> HighlightMarks(StrataChatMessage message)
        => message.GetVisualChildren().OfType<StrataCommentHighlightLayer>().SingleOrDefault()?.Marks ?? [];

    /// <summary>A plain click on <paramref name="text"/> at a character, which selects nothing.</summary>
    private static async Task ClickTextAsync(Window window, SelectableTextBlock text, int index)
    {
        DragSelect(window, text, index, index);
        for (var i = 0; i < 5; i++)
            await PumpAsync();
    }

    private const string MarkdownAnswer =
        "Three habits that pay off:\n\n"
        + "1. **Name things clearly** so code reads like prose.\n"
        + "2. Keep each method small and focused on one job.\n\n"
        + "```csharp\nvar total = items.Sum(item => item.Price);\n```";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DismissingSelectionPill_KeepsItsPositionUntilTheExitFinishes(bool clearSelection)
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (_, view, window) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var text = message.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .First(block => (block.Inlines?.Text ?? block.Text)?
                        .Contains("small and focused", StringComparison.Ordinal) == true);
                var transcript = text.GetVisualAncestors().OfType<ScrollViewer>().Last();
                await WaitForScrollToSettleAsync(transcript);
                SelectText(text, "small and focused");
                await ReleaseAsync(window, text);

                var popup = Assert.IsType<Popup>(SelectionReplyPopup(message));
                // The popup's one child holds Reply, Comment and Ask on one accent pill.
                var pill = Assert.IsAssignableFrom<Control>(popup.Child);
                var capsule = pill.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "PART_SelectionActions");
                var reply = SelectionAction(popup, "PART_SelectionReplyButton");
                Assert.True(SelectionAction(popup, "PART_SelectionCommentButton").IsVisible);
                Assert.Equal(new Thickness(9, 4, 11, 4), reply.Padding);
                Assert.Equal(FontWeight.SemiBold, reply.FontWeight);
                Assert.True(capsule.TryFindResource("Brush.AccentGradient", capsule.ActualThemeVariant, out var accent));
                Assert.Same(accent, capsule.Background);
                for (var i = 0; i < 2; i++)
                {
                    using var frame = window.CaptureRenderedFrame();
                    await PumpAsync();
                }

                Assert.True(popup.IsOpen);
                var position = pill.PointToScreen(default);
                var anchor = popup.PlacementRect;
                if (clearSelection)
                    text.SelectionEnd = text.SelectionStart;
                else
                    DragSelect(window, text, from: 0, to: 0);
                await PumpAsync();
                using (window.CaptureRenderedFrame())
                    await PumpAsync();

                Assert.False(popup.IsOpen);
                Assert.True(pill.IsAttachedToVisualTree(), "The check must run while the pill is fading out.");
                Assert.False(pill.IsHitTestVisible);
                Assert.Equal(position, pill.PointToScreen(default));
                Assert.Same(text, popup.PlacementTarget);
                Assert.Equal(anchor, popup.PlacementRect);

                for (var i = 0; i < 50 && pill.IsAttachedToVisualTree(); i++)
                {
                    await Task.Delay(10);
                    using var frame = window.CaptureRenderedFrame();
                    await PumpAsync();
                }

                Assert.False(pill.IsAttachedToVisualTree());
                Assert.Null(popup.PlacementTarget);
            });
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ReselectingAnotherBlock_DuringSelectionPillExit_UsesTheNewAnchorAndQuote()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, window) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var prose = message.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .First(block => (block.Inlines?.Text ?? block.Text)?
                        .Contains("small and focused", StringComparison.Ordinal) == true);
                var code = message.GetVisualDescendants().OfType<StrataCodeBlock>().Single()
                    .GetVisualDescendants().OfType<SelectableTextBlock>().Single();
                var transcript = prose.GetVisualAncestors().OfType<ScrollViewer>().Last();
                await WaitForScrollToSettleAsync(transcript);
                SelectText(prose, "small and focused");
                await ReleaseAsync(window, prose);
                var popup = Assert.IsType<Popup>(SelectionReplyPopup(message));
                for (var i = 0; i < 2; i++)
                {
                    using var frame = window.CaptureRenderedFrame();
                    await PumpAsync();
                }

                DragSelect(window, prose, from: 0, to: 0);
                Assert.False(popup.IsOpen);
                Assert.True(popup.Child!.IsAttachedToVisualTree());
                SelectText(code, "items.Sum");
                await ReleaseAsync(window, code);

                Assert.True(popup.IsOpen);
                Assert.Same(code, popup.PlacementTarget);
                Press(SelectionAction(popup, "PART_SelectionReplyButton"));
                await PumpAsync();
                Assert.Equal("items.Sum", vm.PendingReply?.Quote);
                Assert.Equal(answer.Id, vm.PendingReply?.MessageId);
            });
        }, CancellationToken.None);
    }

    [Fact]
    public async Task JumpToReplySource_ReselectsTheQuoteAcrossMarkdownLineBreaks()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);
        string? reselected = null;
        var flashed = false;
        var clearedAfterFlash = false;

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, _) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                vm.BeginReply(answer.Id, "small and focused", isSelection: true, author: "Lumi");
                vm.JumpToPendingReplySourceCommand.Execute(null);
                for (var i = 0; i < 10; i++)
                    await PumpAsync();

                string? SelectedInAnswer() => message.GetVisualDescendants()
                    .OfType<SelectableTextBlock>()
                    .Select(block => block.SelectedText)
                    .FirstOrDefault(text => !string.IsNullOrEmpty(text));
                reselected = SelectedInAnswer();
                flashed = message.Classes.Contains("reply-flash");

                // The highlight leaves with the glow, so it cannot linger as a selection for the
                // message's copy and reply actions.
                await Task.Delay(TimeSpan.FromSeconds(2.4));
                await PumpAsync();
                clearedAfterFlash = SelectedInAnswer() is null && !message.Classes.Contains("reply-flash");
            });
        }, CancellationToken.None);

        Assert.Equal("small and focused", reselected);
        Assert.True(flashed, "The replied-to answer should briefly glow after the jump.");
        Assert.True(clearedAfterFlash, "The jump highlight should clear when the glow ends.");
    }

    [Fact]
    public async Task JumpToReplySource_ReselectsAQuoteWithFormulasInIt()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);
        answer.Content = "The spread $x^2$ adds up:\n\n$$\ny = 1\n$$\n\nso the total grows.\n\n$$\nz = 2\n$$\n\nThen it stops.";

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, _) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                vm.BeginReply(answer.Id, "spread $x^2$ adds up:\n\n$$y = 1$$\n\nso the total grows.\n\n$$z = 2$$\n\nThen it", isSelection: true, author: "Lumi");
                vm.JumpToPendingReplySourceCommand.Execute(null);
                for (var i = 0; i < 10; i++)
                    await PumpAsync();

                // The formula among the words is one character of theirs; the one on its own has no text to select.
                Assert.Equal(["spread \uFFFC adds up:", "so the total grows.", "Then it"], SelectedTexts(message));
            });
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("before the jump", new[] { "First" })]
    [InlineData("across its texts", new[] { "rst words.", "Second words.", "The s" })]
    [InlineData("within one of them", new[] { "Second" })]
    public async Task JumpToReplySource_HighlightGoesWithTheGlow_ButNotWhatTheUserSelected(string selection, string[] kept)
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);
        answer.Content = "First words.\n\n$$\ny = 1\n$$\n\nSecond words.\n\n$$\nz = 2\n$$\n\nThe **sum** is $x_1 + x_2";

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, window) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                await WaitForScrollToSettleAsync(message.GetVisualAncestors().OfType<ScrollViewer>().Last());
                var texts = StrataTextSelection.TextBlocksIn(message);
                if (selection == "before the jump")
                    DragSelect(window, view.GetVisualDescendants().OfType<SelectableTextBlock>().First(text => text.Text == "How do I keep code clean?"), 7, texts[0], 5);

                vm.BeginReply(answer.Id, "words.\n\n$$y = 1$$\n\nSecond words.\n\n$$z = 2$$\n\nThe sum is $x_1", isSelection: true, author: "Lumi");
                vm.JumpToPendingReplySourceCommand.Execute(null);
                for (var i = 0; i < 10; i++)
                    await PumpAsync();
                Assert.Equal(["words.", "Second words.", "The sum is $x_1"], SelectedTexts(message));

                // The answer goes on: the words highlighted last turn into a formula, one character of the text.
                ((AssistantMessageItem)message.DataContext!).Content = $"{answer.Content}$";
                await PumpAsync();
                texts = StrataTextSelection.TextBlocksIn(message);
                Assert.Equal("The sum is \uFFFC", StrataTextSelection.GetSelectableText(texts[2]));
                if (selection == "across its texts")
                    DragSelect(window, texts[0], 2, texts[2], 5);
                else if (selection == "within one of them")
                    DragSelect(window, texts[1], 0, 6);

                await Task.Delay(TimeSpan.FromSeconds(2.4));
                await PumpAsync();
                Assert.DoesNotContain("reply-flash", message.Classes);
                Assert.Equal(kept, SelectedTexts(message));
            });
        }, CancellationToken.None);
    }

    [Fact]
    public async Task JumpToReplySource_LeavesNothingSelectedWhenInterrupted()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, _) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var text = StrataTextSelection.TextBlocksIn(message)
                    .First(block => StrataTextSelection.GetSelectableText(block).Contains("small and focused", StringComparison.Ordinal));
                // Go to latest after the quote is highlighted, but before the jump can land on it.
                var interrupted = false;
                text.PropertyChanged += (_, change) =>
                {
                    if (interrupted || change.Property != SelectableTextBlock.SelectionEndProperty) return;
                    interrupted = true;
                    view.FindControl<StrataChatShell>("ChatShell")!.JumpToLatest();
                };

                vm.BeginReply(answer.Id, "small and focused", isSelection: true, author: "Lumi");
                vm.JumpToPendingReplySourceCommand.Execute(null);
                for (var i = 0; i < 10; i++)
                    await PumpAsync();

                Assert.True(interrupted);
                Assert.DoesNotContain("reply-flash", message.Classes);
                Assert.Empty(SelectedTexts(message));
            });
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SelectionPill_InACodeBlock_ClosesOnTranscriptScroll_AndIgnoresAnOlderHighlight()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 12);
        const string code = "items.Sum";
        var closedOnScroll = false;
        MessageReply? pending = null;

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, window) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var prose = message.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .First(block => block.FindAncestorOfType<StrataCodeBlock>() is null
                        && (block.Inlines?.Text ?? block.Text)?.Contains("Keep each method", StringComparison.Ordinal) == true);
                var codeText = message.GetVisualDescendants().OfType<StrataCodeBlock>().Single()
                    .GetVisualDescendants().OfType<SelectableTextBlock>().Single();

                // A highlight the host left earlier in the message (e.g. from a jump) never takes focus.
                SelectText(prose, "Keep");
                var transcript = codeText.GetVisualAncestors().OfType<ScrollViewer>().Last();
                await WaitForScrollToSettleAsync(transcript);
                SelectText(codeText, code);
                await ReleaseAsync(window, codeText);
                var popup = SelectionReplyPopup(message);
                Assert.True(popup?.IsOpen, "Selecting code should float the Reply pill.");

                // The code sits in its own scroller; scrolling the transcript around it must still close the pill.
                var offset = transcript.Offset;
                transcript.Offset = offset.WithY(offset.Y >= 40 ? offset.Y - 40 : offset.Y + 40);
                await PumpAsync();
                closedOnScroll = popup!.IsOpen == false;

                // The pill fades out briefly once closed; nobody can select again before it is gone.
                for (var i = 0; i < 50 && popup.Child!.IsAttachedToVisualTree(); i++)
                {
                    await Task.Delay(10);
                    await PumpAsync();
                }

                SelectText(codeText, code);
                await ReleaseAsync(window, codeText);
                Press(SelectionAction(popup, "PART_SelectionReplyButton"));
                await PumpAsync();
                pending = vm.PendingReply;
            });
        }, CancellationToken.None);

        Assert.True(closedOnScroll, "Scrolling the transcript should close the pill over code.");
        Assert.Equal(code, pending?.Quote);
    }

    [Fact]
    public async Task BackwardCrossBlockSelection_AnchorsTheReplyPillAtTheReleaseBlock()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);
        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (_, view, window) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var prose = message.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .First(block => block.FindAncestorOfType<StrataCodeBlock>() is null
                        && (block.Inlines?.Text ?? block.Text)?.Contains("Keep each method", StringComparison.Ordinal) == true);
                var code = message.GetVisualDescendants().OfType<StrataCodeBlock>().Single()
                    .GetVisualDescendants().OfType<SelectableTextBlock>().Single();
                await WaitForScrollToSettleAsync(message.GetVisualAncestors().OfType<ScrollViewer>().Last());

                DragSelect(window, code, 10, prose, 5);
                for (var index = 0; index < 5; index++)
                    await PumpAsync();
                var popup = SelectionReplyPopup(message);
                Assert.True(popup?.IsOpen);
                Assert.Same(prose, popup!.PlacementTarget);

                Press(SelectionAction(popup, "PART_SelectionAskButton"));
                await PumpAsync();
                var host = view.FindControl<ContentControl>("SideChatHost")!;
                var side = Assert.IsType<SideChatViewModel>(host.Content);
                Assert.Contains("small and focused on one job.\n\nvar total", side.Selection);
                Assert.True(string.IsNullOrEmpty(prose.SelectedText) && string.IsNullOrEmpty(code.SelectedText));
            });
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CopyAsMarkdown_OnAReply_CopiesJustTheMessageWithoutItsQuote()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 0);
        chat.Messages.Add(new ChatMessage
        {
            Role = "user",
            Content = "Why **small**?",
            ReplyTo = new MessageReply { MessageId = answer.Id, Quote = "small and focused", IsSelection = true, Author = "Lumi" }
        });
        string? copied = null;

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (_, view, _) =>
            {
                StrataChatMessage? bubble = null;
                for (var i = 0; i < 60 && bubble is null; i++)
                {
                    bubble = view.GetVisualDescendants().OfType<StrataChatMessage>()
                        .FirstOrDefault(message => message.DataContext is UserMessageItem { HasReply: true });
                    await PumpAsync();
                }

                // What Strata copies from the rendered bubble, quote block included.
                bubble!.RaiseEvent(new StrataCopyRequestedEventArgs(
                    StrataChatMessage.CopyRequestedEvent,
                    "Lumi\nsmall and focused\nWhy small?",
                    isSelection: false,
                    StrataCopyFormat.Markdown));
                await Task.Delay(50);
                await PumpAsync();
                copied = await TopLevel.GetTopLevel(bubble)!.Clipboard!.TryGetTextAsync();
            });
        }, CancellationToken.None);

        Assert.Equal("Why **small**?", copied);
    }

    [Fact]
    public async Task SearchHit_DeepInFoldedWork_ScrollsTheFoldAndTheTranscriptToIt()
    {
        using var session = HeadlessTestSession.Start();
        const string needle = "needle-in-the-fold";
        var (chat, answer, _, data) = CreateLongWorkChat(steps: 30, needleStep: 30, needle, answerParagraphs: 50);

        var foldedAway = false;
        string? selected = null;
        double inFold = double.NaN, foldHeight = double.NaN, inTranscript = double.NaN, transcriptHeight = double.NaN;

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (_, view, _) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var transcript = message.GetVisualAncestors().OfType<ScrollViewer>().Last();
                await WaitForScrollToSettleAsync(transcript);
                foldedAway = !view.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .Any(block => (block.Inlines?.Text ?? block.Text)?.Contains(needle, StringComparison.Ordinal) == true);

                var input = view.FindControl<TextBox>("SearchInput")!;
                input.Text = needle;
                await Task.Delay(350);
                await PumpAsync();
                input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });

                SelectableTextBlock? hit = null;
                for (var waited = System.Diagnostics.Stopwatch.StartNew(); hit is null && waited.Elapsed < TimeSpan.FromSeconds(20);)
                {
                    await Task.Delay(10);
                    await PumpAsync();
                    hit = view.GetVisualDescendants().OfType<SelectableTextBlock>()
                        .FirstOrDefault(block => string.Equals(block.SelectedText, needle, StringComparison.Ordinal));
                }

                await WaitForScrollToSettleAsync(transcript);
                if (hit is null)
                    return;

                selected = hit.SelectedText;
                var fold = hit.GetVisualAncestors().OfType<ScrollViewer>()
                    .First(scroller => scroller.FindAncestorOfType<StrataTurnSummary>() is not null);
                inFold = hit.TranslatePoint(default, fold)?.Y ?? double.NaN;
                foldHeight = fold.Bounds.Height;
                inTranscript = hit.TranslatePoint(default, transcript)?.Y ?? double.NaN;
                transcriptHeight = transcript.Bounds.Height;
            });
        }, CancellationToken.None);

        Assert.True(foldedAway, "The work should start folded away under its Worked row.");
        Assert.Equal(needle, selected);
        Assert.InRange(inFold, 0, foldHeight - 1);
        Assert.InRange(inTranscript, 0, transcriptHeight - 1);
    }

    [Fact]
    public async Task OpeningLongWork_BuildsAScreenAheadAndTheRestAsTheReaderScrolls()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, _, data) = CreateLongWorkChat(steps: 150, needleStep: 0, needle: "", answerParagraphs: 1);
        int folded = -1, shownWithTheOpen = -1, shownAfterTheOpen = -1, shownAfterScrolling = -1, shownWhenClosed = -1, shownWhenReopened = -1;

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, window) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var transcript = message.GetVisualAncestors().OfType<ScrollViewer>().Last();
                await WaitForScrollToSettleAsync(transcript);

                var summary = vm.TranscriptTurns.SelectMany(turn => turn.Items).OfType<TurnSummaryItem>().Single();
                folded = summary.InnerItems.Count;
                summary.IsExpanded = true;
                window.UpdateLayout();
                var steps = view.GetVisualDescendants().OfType<ProgressiveItemsControl>().Single();
                shownWithTheOpen = steps.ShownCount;

                // Nothing more is built once a screen of steps waits below the view.
                await Task.Delay(ProgressiveItemsControl.FillDelay + TimeSpan.FromMilliseconds(200));
                var deadline = System.Diagnostics.Stopwatch.StartNew();
                for (var settled = 0; settled < 8 && deadline.Elapsed < TimeSpan.FromSeconds(30);
                     settled = steps.ShownCount == shownAfterTheOpen ? settled + 1 : 0)
                {
                    shownAfterTheOpen = steps.ShownCount;
                    await Task.Delay(50);
                    await PumpAsync();
                }

                var area = steps.FindAncestorOfType<ScrollViewer>()!;
                for (var waited = System.Diagnostics.Stopwatch.StartNew(); steps.ShownCount < folded && waited.Elapsed < TimeSpan.FromSeconds(60);)
                {
                    area.Offset = area.Offset.WithY(area.Extent.Height);
                    await Task.Delay(20);
                    await PumpAsync();
                }

                shownAfterScrolling = steps.ShownCount;
                summary.IsExpanded = false;
                await WaitForScrollToSettleAsync(transcript);
                shownWhenClosed = steps.ShownCount;
                summary.IsExpanded = true;
                window.UpdateLayout();
                shownWhenReopened = steps.ShownCount;
            });
        }, CancellationToken.None);

        Assert.Equal(150, folded);
        Assert.Equal(ProgressiveItemsControl.FirstPageSize, shownWithTheOpen);
        Assert.InRange(shownAfterTheOpen, ProgressiveItemsControl.FirstPageSize, 60);
        Assert.Equal(150, shownAfterScrolling);
        Assert.Equal(0, shownWhenClosed);
        Assert.Equal(ProgressiveItemsControl.FirstPageSize, shownWhenReopened);
    }

    [Fact]
    public async Task OpeningLongWorkByHand_GlidesOpenOverItsFirstSteps()
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, _, data) = CreateLongWorkChat(steps: 150, needleStep: 0, needle: "", answerParagraphs: 1);
        var reveals = new List<double>();
        double settledReveal = double.NaN, settledHeight = double.NaN, areaHeight = double.NaN;

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (_, view, _) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                await WaitForScrollToSettleAsync(message.GetVisualAncestors().OfType<ScrollViewer>().Last());

                // The reader's own toggle, raised directly: headless pointer input runs every pending job,
                // so the whole opening would already be over when it returned.
                var row = view.GetVisualDescendants().OfType<StrataTurnSummary>().Single();
                row.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });

                var reveal = row.GetVisualDescendants().OfType<TurnSummaryRevealHost>().Single();
                reveals.Add(reveal.Reveal);
                for (var frame = 0; frame < 60 && reveal.Reveal < 1; frame++)
                {
                    await Task.Delay(16);
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
                    reveals.Add(reveal.Reveal);
                }

                await PumpAsync();
                settledReveal = reveal.Reveal;
                settledHeight = reveal.Bounds.Height;
                areaHeight = row.GetVisualDescendants().OfType<ScrollViewer>().First().Bounds.Height;
            });
        }, CancellationToken.None);

        Assert.True(reveals.Any(value => value is > 0.01 and < 0.99),
            $"The row should glide open: {string.Join(", ", reveals.Select(value => value.ToString("0.00")))}");
        Assert.Equal(1, settledReveal, 3);
        Assert.True(settledHeight >= areaHeight, $"The opened row ({settledHeight}) should show its whole scroll area ({areaHeight}).");
        Assert.Equal(420, areaHeight, 1);
    }

    [Fact]
    public async Task ProgressUpdates_HaveNoFooter_AndReadQuietlyOnlyInsideTheFold()
    {
        using var session = HeadlessTestSession.Start();
        var chat = new Chat { Title = "Quiet updates" };
        chat.Messages.Add(new ChatMessage { Role = "user", Content = "Fix the script." });
        chat.Messages.Add(new ChatMessage { Role = "assistant", Author = "Lumi", IsProgress = true, Content = "My helper was named `Cat`, which collides with the `cat` alias. Renaming it:" });
        chat.Messages.Add(new ChatMessage { Role = "assistant", Author = "Lumi", IsProgress = true, Content = "That file is fully clear. Next, the view model:" });
        var answer = new ChatMessage { Role = "assistant", Author = "Lumi", IsProgress = false, Content = "Fixed: the helper is now `Read-Text`." };
        chat.Messages.Add(answer);
        // A stopped turn keeps its last update in view, outside any fold.
        chat.Messages.Add(new ChatMessage { Role = "user", Content = "Now check the config." });
        chat.Messages.Add(new ChatMessage { Role = "assistant", Author = "Lumi", IsProgress = true, Content = "Reading `settings.json` first:" });
        // History recorded before Lumi kept roles, cut off while the tools its last update requested ran.
        chat.Messages.Add(new ChatMessage { Role = "user", Content = "Then rebuild it." });
        chat.Messages.Add(new ChatMessage { Role = "assistant", Author = "Lumi", Content = "Rebuilding with the new `settings.json`:" });
        chat.Messages.Add(new ChatMessage
        {
            Role = "tool",
            ToolName = "powershell",
            ToolCallId = "tool-rebuild",
            ToolStatus = "Completed",
            Content = "{\"command\":\"dotnet build\"}",
        });
        var data = new AppData { Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false } };
        data.Chats.Add(chat);

        var folded = new List<(string Text, string Color)>();
        var shown = new List<(string Text, string Color)>();
        var updateFooters = new List<bool>();
        string? quiet = null, answerColor = null;
        var answerFooter = false;

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, _) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var transcript = message.GetVisualAncestors().OfType<ScrollViewer>().Last();
                await WaitForScrollToSettleAsync(transcript);
                foreach (var summary in vm.TranscriptTurns.SelectMany(turn => turn.Items).OfType<TurnSummaryItem>())
                    summary.IsExpanded = true;
                await WaitForScrollToSettleAsync(transcript);

                quiet = message.TryFindResource("Brush.TextSecondary", message.ActualThemeVariant, out var brush) ? brush?.ToString() : null;
                answerColor = TextColors(message).First().Color;
                answerFooter = Footer(message).IsVisible;
                foreach (var update in view.GetVisualDescendants().OfType<StrataChatMessage>().Where(candidate => candidate.IsProgressUpdate))
                {
                    var isFolded = update.GetVisualAncestors().OfType<StrataTurnSummary>().Any();
                    (isFolded ? folded : shown).AddRange(TextColors(update));
                    updateFooters.Add(Footer(update).IsVisible);
                }
            });
        }, CancellationToken.None);

        Assert.NotNull(quiet);
        Assert.NotEqual(quiet, answerColor);
        // Folded with the work it narrates, an update reads in the quieter voice, markdown included.
        Assert.Equal(2, folded.Select(update => update.Text).Distinct().Count());
        Assert.All(folded, update => Assert.True(update.Color == quiet, $"Folded \"{update.Text}\" is {update.Color}, not the quieter {quiet}."));
        // Outside the fold, like a stopped turn's last word or older history cut off mid-work, it keeps the answer's voice.
        Assert.Equal(2, shown.Select(update => update.Text).Distinct().Count());
        Assert.Contains(shown, update => update.Text.StartsWith("Rebuilding", StringComparison.Ordinal));
        Assert.All(shown, update => Assert.True(update.Color == answerColor, $"Unfolded \"{update.Text}\" is {update.Color}, not the answer's {answerColor}."));
        Assert.True(answerFooter, "The answer keeps its actions, model and time.");
        Assert.Equal(4, updateFooters.Count);
        Assert.All(updateFooters, footer => Assert.False(footer, "An update must not carry the answer's actions, model and time."));

        static IEnumerable<(string Text, string Color)> TextColors(StrataChatMessage message)
            => message.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Where(block => block.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(block.Inlines?.Text ?? block.Text))
                .Select(block => ((block.Inlines?.Text ?? block.Text)!, block.Foreground?.ToString() ?? "null"));

        static WrapPanel Footer(StrataChatMessage message)
            => message.GetVisualDescendants().OfType<WrapPanel>().First(panel => panel.Name == "PART_HeaderRow");
    }

    [Fact]
    public async Task SearchHit_InMixedWork_LandsAndTheAppKeepsResponding()
    {
        using var session = HeadlessTestSession.Start();
        const string needle = "collides with PowerShell";
        var (chat, answer, data) = CreateMixedWorkChat(
            "R999 A78 Tpowershell R439 A171 Tpowershell Tpowershell R252 A124 Tpowershell R999 Tpowershell R738 Tpowershell Tview R999 A96 "
            + "Tpowershell Tview Tview R171 A73 Tview Tpowershell Tview R999 A158 Tgrep Tgrep Tgrep Tpowershell R999 Tview Tpowershell R877 Tview "
            + "Tgrep R999 Tpowershell Tgrep Tview R473 A167 Tpowershell R999 Tpowershell R999 A92 Tpowershell R999",
            needleUpdate: 2,
            "My helper function was named `Cat`, which collides with PowerShell's `cat` alias for Get-Content. Renaming it and rerunning:");
        string? selected = null;
        double inFold = double.NaN, foldHeight = double.NaN, inTranscript = double.NaN, transcriptHeight = double.NaN;

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, _) =>
            {
                var message = await WaitForAnswerAsync(view, answer.Id);
                var transcript = message.GetVisualAncestors().OfType<ScrollViewer>().Last();
                await WaitForScrollToSettleAsync(transcript);
                vm.TranscriptTurns.SelectMany(turn => turn.Items).OfType<TurnSummaryItem>().Single().IsExpanded = true;
                await WaitForScrollToSettleAsync(transcript);

                var input = view.FindControl<TextBox>("SearchInput")!;
                input.Text = needle;
                await Task.Delay(350);
                await PumpAsync();
                input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });

                SelectableTextBlock? hit = null;
                for (var waited = System.Diagnostics.Stopwatch.StartNew(); hit is null && waited.Elapsed < TimeSpan.FromSeconds(20);)
                {
                    await Task.Delay(10);
                    await PumpAsync();
                    hit = view.GetVisualDescendants().OfType<SelectableTextBlock>()
                        .FirstOrDefault(block => string.Equals(block.SelectedText, needle, StringComparison.Ordinal));
                }

                await WaitForScrollToSettleAsync(transcript);
                if (hit is null)
                    return;

                selected = hit.SelectedText;
                var fold = hit.GetVisualAncestors().OfType<ScrollViewer>()
                    .First(scroller => scroller.FindAncestorOfType<StrataTurnSummary>() is not null);
                inFold = hit.TranslatePoint(default, fold)?.Y ?? double.NaN;
                foldHeight = fold.Bounds.Height;
                inTranscript = hit.TranslatePoint(default, transcript)?.Y ?? double.NaN;
                transcriptHeight = transcript.Bounds.Height;
            });
        }, CancellationToken.None);

        Assert.Equal(needle, selected);
        Assert.InRange(inFold, 0, foldHeight - 1);
        Assert.InRange(inTranscript, 0, transcriptHeight - 1);
    }

    /// <summary>
    /// A finished turn recorded before Lumi kept message roles, whose steps follow
    /// <paramref name="steps"/>: R&lt;length&gt; reasoning, A&lt;length&gt; an update, T&lt;tool&gt; a tool call.
    /// Update <paramref name="needleUpdate"/> (0-based) reads <paramref name="needleText"/>.
    /// </summary>
    private static (Chat Chat, ChatMessage Answer, AppData Data) CreateMixedWorkChat(string steps, int needleUpdate, string needleText)
    {
        var chat = new Chat { Title = "Mixed work" };
        chat.Messages.Add(new ChatMessage { Role = "user", Content = "Tidy the helper scripts." });
        var updates = 0;
        var calls = 0;
        foreach (var step in steps.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var kind = step[0];
            var rest = step[1..];
            switch (kind)
            {
                case 'R':
                    chat.Messages.Add(new ChatMessage { Role = "reasoning", Content = Filler("Weighing the next step. ", int.Parse(rest)) });
                    break;
                case 'A':
                    chat.Messages.Add(new ChatMessage
                    {
                        Role = "assistant",
                        Author = "Lumi",
                        Content = updates == needleUpdate ? needleText : Filler($"Update {updates}: checking `file{updates}.cs` next. ", int.Parse(rest)),
                    });
                    updates++;
                    break;
                case 'T':
                    calls++;
                    chat.Messages.Add(new ChatMessage
                    {
                        Role = "tool",
                        ToolCallId = $"call-{calls}",
                        ToolName = rest,
                        ToolStatus = "Completed",
                        Content = rest == "powershell" ? "{\"command\":\"git status\"}" : "{\"path\":\"E:\\\\repo\\\\src\\\\File.cs\"}",
                        ToolOutput = string.Join("\n", Enumerable.Range(1, 12).Select(line => $"output line {line}")),
                    });
                    break;
            }
        }

        var answer = new ChatMessage
        {
            Role = "assistant",
            Author = "Lumi",
            Content = "## Summary\n\n" + string.Join("\n", Enumerable.Range(1, 40).Select(line => $"- Point {line} of the answer, with `code` and **bold** text.")),
        };
        chat.Messages.Add(answer);
        var data = new AppData { Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false } };
        data.Chats.Add(chat);
        return (chat, answer, data);

        static string Filler(string seed, int length)
        {
            var text = string.Concat(Enumerable.Repeat(seed, length / seed.Length + 1));
            return text[..Math.Max(1, Math.Min(length, text.Length))].TrimEnd();
        }
    }

    [Theory]
    [InlineData("assistant")]
    [InlineData("user")]
    public async Task ChatLinkJump_LandsOnAnEarlierMessageAndGlowsIt(string role)
    {
        using var session = HeadlessTestSession.Start();
        var (chat, answer, data) = CreateMarkdownChat(fillerTurns: 12);
        var target = chat.Messages.First(message => message.Role == role && message.Content.Contains(" 1", StringComparison.Ordinal));
        var visible = false;
        var flashed = false;

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, _) =>
            {
                var transcript = (await WaitForAnswerAsync(view, answer.Id)).GetVisualAncestors().OfType<ScrollViewer>().Last();
                await WaitForScrollToSettleAsync(transcript);

                vm.RequestMessageJump(target.Id);
                for (var waited = System.Diagnostics.Stopwatch.StartNew(); !flashed && waited.Elapsed < TimeSpan.FromSeconds(10);)
                {
                    await Task.Delay(10);
                    await PumpAsync();
                    var landed = view.GetVisualDescendants().OfType<StrataChatMessage>().FirstOrDefault(message => message.DataContext switch
                    {
                        AssistantMessageItem item => item.MessageId == target.Id,
                        UserMessageItem item => item.Message.Id == target.Id,
                        _ => false,
                    });
                    flashed = landed?.Classes.Contains("reply-flash") == true;
                    if (flashed)
                    {
                        await WaitForScrollToSettleAsync(transcript);
                        var top = landed!.TranslatePoint(default, transcript)?.Y ?? double.NaN;
                        visible = top >= 0 && top < transcript.Bounds.Height;
                    }
                }
            });
        }, CancellationToken.None);

        Assert.True(flashed, "The linked message should glow once the transcript lands on it.");
        Assert.True(visible, "The linked message should be on screen after the jump.");
    }

    [Fact]
    public async Task JumpToReplySource_DeepInFoldedWork_OpensTheRowAndShowsTheQuote()
    {
        using var session = HeadlessTestSession.Start();
        const string needle = "needle-in-the-fold";
        var (chat, _, steps, data) = CreateLongWorkChat(steps: 40, needleStep: 35, needle, answerParagraphs: 50);
        string? selected = null;
        double inFold = double.NaN, foldHeight = double.NaN, inTranscript = double.NaN, transcriptHeight = double.NaN;

        await session.Dispatch(async () =>
        {
            await WithChatViewAsync(data, chat, async (vm, view, _) =>
            {
                var transcript = (await WaitForAnswerAsync(view, chat.Messages[^1].Id))
                    .GetVisualAncestors().OfType<ScrollViewer>().Last();
                await WaitForScrollToSettleAsync(transcript);

                vm.BeginReply(steps[34].Id, needle, isSelection: true, author: "Lumi");
                vm.JumpToPendingReplySourceCommand.Execute(null);

                SelectableTextBlock? quote = null;
                for (var waited = System.Diagnostics.Stopwatch.StartNew(); quote is null && waited.Elapsed < TimeSpan.FromSeconds(20);)
                {
                    await Task.Delay(10);
                    await PumpAsync();
                    quote = view.GetVisualDescendants().OfType<SelectableTextBlock>()
                        .FirstOrDefault(block => string.Equals(block.SelectedText, needle, StringComparison.Ordinal));
                }

                await WaitForScrollToSettleAsync(transcript);
                if (quote is null)
                    return;

                selected = quote.SelectedText;
                var fold = quote.GetVisualAncestors().OfType<ScrollViewer>()
                    .First(scroller => scroller.FindAncestorOfType<StrataTurnSummary>() is not null);
                inFold = quote.TranslatePoint(default, fold)?.Y ?? double.NaN;
                foldHeight = fold.Bounds.Height;
                inTranscript = quote.TranslatePoint(default, transcript)?.Y ?? double.NaN;
                transcriptHeight = transcript.Bounds.Height;
            });
        }, CancellationToken.None);

        Assert.Equal(needle, selected);
        Assert.InRange(inFold, 0, foldHeight - 1);
        Assert.InRange(inTranscript, 0, transcriptHeight - 1);
    }

    /// <summary>
    /// A finished turn whose progress updates fold under one Worked row above its answer. Step
    /// <paramref name="needleStep"/> (1-based; 0 for none) mentions <paramref name="needle"/>.
    /// </summary>
    private static (Chat Chat, ChatMessage Answer, List<ChatMessage> Steps, AppData Data) CreateLongWorkChat(
        int steps,
        int needleStep,
        string needle,
        int answerParagraphs)
    {
        var chat = new Chat { Title = "Long work" };
        chat.Messages.Add(new ChatMessage { Role = "user", Content = "Ship the release." });
        var stepMessages = new List<ChatMessage>();
        for (var step = 1; step <= steps; step++)
        {
            var message = new ChatMessage
            {
                Role = "assistant",
                Author = "Lumi",
                IsProgress = true,
                Content = step == needleStep ? $"Step {step}: found the {needle} at last." : $"Step {step}: checking another part of the release."
            };
            stepMessages.Add(message);
            chat.Messages.Add(message);
        }

        var answer = new ChatMessage
        {
            Role = "assistant",
            Author = "Lumi",
            IsProgress = false,
            Content = string.Join("\n\n", Enumerable.Range(1, answerParagraphs)
                .Select(paragraph => $"Paragraph {paragraph} of the answer."))
        };
        chat.Messages.Add(answer);
        var data = new AppData { Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false } };
        data.Chats.Add(chat);
        return (chat, answer, stepMessages, data);
    }

    private static (Chat Chat, ChatMessage Answer, AppData Data) CreateMarkdownChat(int fillerTurns)
    {
        var chat = new Chat { Title = "Markdown replies" };
        for (var i = 0; i < fillerTurns; i++)
        {
            chat.Messages.Add(new ChatMessage { Role = "user", Content = $"Question {i}" });
            chat.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Author = "Lumi",
                Content = $"Answer {i}.\n\nA second paragraph so the transcript needs to scroll."
            });
        }

        var answer = new ChatMessage { Role = "assistant", Author = "Lumi", Content = MarkdownAnswer };
        chat.Messages.AddRange([new ChatMessage { Role = "user", Content = "How do I keep code clean?" }, answer]);
        var data = new AppData
        {
            Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false }
        };
        data.Chats.Add(chat);
        return (chat, answer, data);
    }

    private static async Task WithChatViewAsync(
        AppData data,
        Chat chat,
        Func<ChatViewModel, ChatView, Window, Task> body)
    {
        Lumi.Localization.Loc.Load(data.Settings.Language);
        var vm = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
        var view = new ChatView { DataContext = vm };
        var window = new Window
        {
            Width = 1000, Height = 800, Content = view,
            FlowDirection = Lumi.Localization.Loc.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight
        };
        window.Show();
        try
        {
            await PumpAsync();
            await vm.LoadChatAsync(chat);
            await body(vm, view, window);
        }
        finally
        {
            window.Close();
            vm.Dispose();
            if (data.Settings.Language != "en")
                Lumi.Localization.Loc.Load("en");
        }
    }

    private static async Task<StrataChatMessage> WaitForAnswerAsync(ChatView view, Guid answerId)
    {
        var deadline = Environment.TickCount64 + 5_000;
        while (Environment.TickCount64 < deadline)
        {
            var message = view.GetVisualDescendants()
                .OfType<StrataChatMessage>()
                .FirstOrDefault(candidate => candidate.DataContext is AssistantMessageItem item && item.MessageId == answerId);
            // The first paragraph may already exist while the answer's other
            // blocks are being prepared behind the loading surface.
            if (!view.IsChatSurfaceLoading && message is { IsArrangeValid: true, Bounds.Height: > 0 }
                && message.FindAncestorOfType<TranscriptTurnControl>() is { ShowsContent: true }
                && message.GetVisualDescendants().OfType<SelectableTextBlock>().Any())
                return message;

            await PumpAsync();
            await Task.Delay(5);
        }

        throw new InvalidOperationException("The answer was never realized.");
    }

    /// <summary>
    /// A freshly opened transcript keeps adjusting (turns realize, deferred height work lands on
    /// timers), so wait until its extent and offset have been still for a stretch of real time.
    /// </summary>
    private static async Task WaitForScrollToSettleAsync(ScrollViewer scroller)
    {
        var stableTicks = 0;
        for (var i = 0; i < 120 && stableTicks < 16; i++)
        {
            var (offset, extent) = (scroller.Offset, scroller.Extent);
            await Task.Delay(25);
            await PumpAsync();
            stableTicks = scroller.Offset == offset && scroller.Extent == extent ? stableTicks + 1 : 0;
        }
    }

    /// <summary>Selects <paramref name="excerpt"/> in the text block's own selection index space.</summary>
    private static void SelectText(SelectableTextBlock text, string excerpt)
    {
        var length = (text.Inlines?.Text ?? text.Text ?? "").Length;
        for (var start = 0; start + excerpt.Length <= length; start++)
        {
            text.SelectionStart = start;
            text.SelectionEnd = start + excerpt.Length;
            if (text.SelectedText == excerpt)
                return;
        }

        throw new InvalidOperationException($"'{excerpt}' is not in the text.");
    }

    /// <summary>Finishes a mouse selection on <paramref name="text"/>, which is what floats the pill.</summary>
    private static async Task ReleaseAsync(Window window, SelectableTextBlock text)
    {
        var pointer = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        text.RaiseEvent(new PointerReleasedEventArgs(
            text, pointer, window, text.TranslatePoint(new Point(4, 4), window) ?? default, 0,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None,
            MouseButton.Left));
        for (var i = 0; i < 5; i++)
            await PumpAsync();
    }

    /// <summary>What is selected in each text of <paramref name="message"/>; a formula among words is one character.</summary>
    private static IEnumerable<string> SelectedTexts(StrataChatMessage message) =>
        StrataTextSelection.TextBlocksIn(message).Where(text => text.SelectionStart != text.SelectionEnd)
            .Select(text => StrataTextSelection.GetSelectableText(text)[text.SelectionStart..text.SelectionEnd]);

    private static Popup? SelectionReplyPopup(StrataChatMessage message)
        => typeof(StrataChatMessage)
            .GetField("_selectionReplyPopup", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(message) as Popup;

    /// <summary>One of the pill's actions (or the comment editor's buttons), by name.</summary>
    private static Button SelectionAction(Popup popup, string name)
        => Assert.IsAssignableFrom<Control>(popup.Child)
            .GetLogicalDescendants().OfType<Button>()
            .Single(button => button.Name == name);

    /// <summary>
    /// Presses the pill with the left button, the way a user does. The pill acts on press so the
    /// selection it quotes is still intact when the click lands.
    /// </summary>
    private static void Press(Button pill)
    {
        var pointer = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        pill.RaiseEvent(new PointerPressedEventArgs(
            pill, pointer, pill, default, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None));
    }

    /// <summary>Drags the mouse across <paramref name="text"/> from one character index to another.</summary>
    private static void DragSelect(Window window, SelectableTextBlock text, int from, int to)
        => DragSelect(window, text, from, text, to);

    private static void DragSelect(
        Window window, SelectableTextBlock fromText, int from, SelectableTextBlock toText, int to)
    {
        Point PointAt(SelectableTextBlock text, int index)
        {
            var caret = text.TextLayout.HitTestTextPosition(index);
            return text.TranslatePoint(new Point(caret.X + 0.5, caret.Center.Y), window)!.Value;
        }

        var pointer = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        fromText.RaiseEvent(new PointerPressedEventArgs(
            fromText, pointer, window, PointAt(fromText, from), 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None));
        fromText.RaiseEvent(new PointerEventArgs(
            InputElement.PointerMovedEvent, fromText, pointer, window, PointAt(toText, to), 1,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
            KeyModifiers.None));
        var releaseTarget = pointer.Captured as Control ?? fromText;
        releaseTarget.RaiseEvent(new PointerReleasedEventArgs(
            releaseTarget, pointer, window, PointAt(toText, to), 2,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None,
            MouseButton.Left));
    }

    private static async Task PumpAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }
}
