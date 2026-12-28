using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.Behaviors;
using Lumi.Mobile.Localization;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Mobile.Tests;

[Collection("Headless mobile UI")]
public sealed class MobileMessageActionsTests
{
    [Theory]
    [InlineData(360, "en")]
    [InlineData(720, "he")]
    public Task AskLumiKeepsTheSelectionAndSideDraftSeparateUntilTheChatChanges(double width, string language) =>
        RunUiAsync(width, async (shell, view, window, server) =>
        {
            var chat = shell.Chat;
            var host = Named<Lumi.Views.Controls.SideChatHost>(view, "SideChatHost");
            var answer = Assert.IsType<AssistantItemViewModel>(chat.Turns[0].Items[1]);
            var selection = new StrataTextSelectionRequest("message", new Border { DataContext = answer });
            Assert.False(chat.AskAboutSelectionCommand.CanExecute(selection));
            server.Capabilities.Add(RemoteProtocol.Capabilities.SideQuestionsV1);
            await shell.Client.HelloAsync(server.BaseUrl, CancellationToken.None);
            chat.RefreshReplyCapabilities();
            chat.IsConfirmingTranscript = true;
            Assert.False(chat.AskAboutSelectionCommand.CanExecute(selection));
            chat.IsConfirmingTranscript = false;
            chat.PromptText = "main draft";
            chat.IsBusy = true;
            await SettleAsync(window);
            await LongPressAsync(window, AnswerWord(view, window, "message"));
            Assert.Equal("message", StrataTextSelection.GetTouchSelectionText());
            var ask = AssertButtonHit(window, BarButton(ChatSessionStrings.Get("Chat_Ask")));
            window.TouchEnd(window.TouchBegin(ask), ask);
            await SettleAsync(window);
            Assert.False(StrataTextSelection.HasTouchSelection());
            var side = Assert.IsType<Lumi.ViewModels.SideChatSession>(host.Content);
            Assert.Equal("message", side.Selection);
            side.Draft = "side draft";
            await SettleAsync(window);
            var minimize = Named<Button>(host, "SideChatMinimize");
            Assert.True(minimize.Bounds.Width >= 48 && minimize.Bounds.Height >= 48);
            Assert.True(Named<Button>(host, "PART_SendButton").Bounds.Height >= 48);
            Assert.False(Named<Panel>(view, "ComposerLayer").IsHitTestVisible);
            Tap(window, minimize);
            await SettleAsync(window);
            Assert.True(Named<Panel>(view, "ComposerLayer").IsHitTestVisible);
            Tap(window, Named<Button>(host, "SideChatRestore"));
            await SettleAsync(window);
            Assert.False(side.IsMinimized);
            Assert.Equal("side draft", side.Draft);
            Assert.Equal("message", side.Selection);
            Assert.Equal("main draft", chat.PromptText);
            Assert.True(chat.IsBusy);
            chat.Reset(Guid.NewGuid(), "Next");
            Assert.Null(host.Content);
        }, language: language);

    [Fact]
    public async Task EditSendsExplicitIdsAndPreservesTheConversationAndComposerUntilAccepted()
    {
        var sink = new EditSink();
        var chat = CreateChat(sink);
        var user = Assert.IsType<UserTurnItemViewModel>(chat.Turns[0].Items[0]);
        chat.PromptText = "Unsent newer draft";
        var attachment = new PendingAttachment("draft.txt", @"C:\draft.txt");
        chat.Attachments.Add(attachment);
        chat.OpenMessageActionsCommand.Execute(user);
        chat.EditSelectedMessageCommand.Execute(null);
        chat.EditedMessageText = "Updated message";

        var operation = chat.SaveMessageEditCommand.ExecuteAsync(null);
        var command = Assert.Single(sink.Commands);
        Assert.Equal(RemoteProtocol.Actions.EditMessage, command.Action);
        Assert.Equal(chat.ChatId, command.GetGuid("chatId"));
        Assert.Equal(user.Id, command.Get("messageId"));
        Assert.Equal("Updated message", command.Get("message"));
        Assert.False(string.IsNullOrWhiteSpace(command.RequestId));
        Assert.True(chat.IsSavingMessageEdit);
        Assert.Equal("Original user message", user.Text);
        Assert.Equal("Unsent newer draft", chat.PromptText);
        Assert.Same(attachment, Assert.Single(chat.Attachments));
        Guid? acceptedChat = null;
        chat.MessageEditAccepted += id => acceptedChat = id;
        sink.Completion.SetResult(new RemoteCommandResult { Ok = true, ChatId = chat.ChatId });
        await operation;

        Assert.Equal(chat.ChatId, acceptedChat);
        Assert.False(chat.HasOpenSheet);
        Assert.Equal("Unsent newer draft", chat.PromptText);
        Assert.Same(attachment, Assert.Single(chat.Attachments));
    }

    [Fact]
    public async Task FailedEditKeepsItsTextAndAnAmbiguousRetryReusesTheRequestId()
    {
        var sink = new EditSink();
        var chat = CreateChat(sink);
        chat.OpenMessageActionsCommand.Execute(chat.Turns[0].Items[0]);
        chat.EditSelectedMessageCommand.Execute(null);
        chat.EditedMessageText = "Keep this edit";
        var first = chat.SaveMessageEditCommand.ExecuteAsync(null);
        sink.Completion.SetResult(new RemoteCommandResult { Error = "Connection interrupted", IsOutcomeUnknown = true });
        await first;

        Assert.True(chat.IsEditingMessage);
        Assert.Equal("Keep this edit", chat.EditedMessageText);
        Assert.Equal("Connection interrupted", chat.MessageActionError);
        var requestId = sink.Commands[0].RequestId;
        sink.Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = chat.SaveMessageEditCommand.ExecuteAsync(null);
        Assert.Equal(requestId, sink.Commands[1].RequestId);
        sink.Completion.SetResult(new RemoteCommandResult { Ok = true });
        await retry;
        Assert.False(chat.IsMessageActionsOpen);
    }

    [Theory]
    [InlineData("""{"isPaused":true,"continuation":"Paused"}""")]
    [InlineData("""{"continuation":"Interrupted"}""")]
    public async Task AnOlderHostCanResumeButDoesNotOfferUnscopedCancellation(string json)
    {
        var sink = new EditSink();
        var chat = CreateChat(sink);
        var status = System.Text.Json.JsonSerializer.Deserialize(json, RemoteJsonContext.Default.RemoteChatStatus)!;
        status.ChatId = chat.ChatId;
        chat.ApplyStatus(status);
        Lumi.UI.IContinuation bar = chat;
        Assert.True(bar.ShowContinuationStatus);
        Assert.False(bar.IsPaused);
        bar.StopGenerationCommand.Execute(null);
        Assert.Empty(sink.Commands);
        sink.Completion.SetResult(new RemoteCommandResult { Ok = true });
        await chat.ResumeChatCommand.ExecuteAsync(null);
        var resume = Assert.Single(sink.Commands);
        Assert.Equal(RemoteProtocol.Actions.SetChatPaused, resume.Action);
        Assert.False(resume.GetBool("paused"));
    }

    [Fact]
    public async Task TryAgainNamesOnlyTheError_AndDoesNotRearmAfterTheChatMovesOn()
    {
        var sink = new EditSink { SupportsMessageEditing = false };
        var chat = new MobileChatViewModel(sink, action => action());
        chat.Reset(Guid.NewGuid(), "Failed");
        var errorId = Guid.NewGuid().ToString("N");
        var transcript = new RemoteTranscript
        {
            ChatId = chat.ChatId, Revision = 1,
            Turns = [new RemoteTranscriptTurn { Id = "turn", Items =
            [
                new() { Id = errorId, Kind = RemoteProtocol.ItemKinds.Error, Text = "The connection dropped.", CanRetry = true }
            ] }]
        };
        chat.ApplyTranscript(transcript);
        var error = Assert.IsType<ErrorItemViewModel>(chat.Turns[0].Items[0]);
        Assert.True(error.ShowRetryButton);

        error.RetryCommand!.Execute(null);
        Assert.False(error.ShowRetryButton);
        var command = Assert.Single(sink.Commands);
        Assert.Equal((RemoteProtocol.Actions.RetryError, chat.ChatId, errorId),
            (command.Action, command.GetGuid("chatId"), command.Get("errorId")));
        Assert.Null(command.Get("message"));
        Assert.Null(command.Get("messageId"));
        chat.ApplyTranscript(transcript);
        Assert.False(error.ShowRetryButton);
        sink.Completion.SetResult(new RemoteCommandResult { Error = "Lost reply", IsOutcomeUnknown = true });
        for (var attempt = 0; !error.ShowRetryButton && attempt < 200; attempt++)
            await Task.Delay(10);
        Assert.True(error.ShowRetryButton);
        sink.Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        error.RetryCommand.Execute(null);
        Assert.NotNull(command.RequestId);
        Assert.Equal(command.RequestId, sink.Commands[1].RequestId);
        transcript.Revision++;
        transcript.Turns[0].Items[0].CanRetry = false;
        transcript.Turns.Add(new RemoteTranscriptTurn { Id = "later", Items =
            [new() { Id = "later-user", Kind = RemoteProtocol.ItemKinds.User, Text = "More work" }] });
        chat.ApplyTranscript(transcript);
        sink.Completion.SetResult(new RemoteCommandResult { Error = "The chat changed." });
        for (var attempt = 0; chat.ErrorText is null && attempt < 200; attempt++)
            await Task.Delay(10);
        Assert.Equal("The chat changed.", chat.ErrorText);
        Assert.False(error.ShowRetryButton);
    }

    /// <summary>In a desktop's window a comment is written, changed and removed in the answer itself, without the sheet.</summary>
    [Fact]
    public void ACommentWrittenInTheAnswerJoinsTheNextMessage_AndIsChangedAndRemovedThere()
    {
        var chat = CreateChat(new EditSink());
        var answer = Assert.IsType<AssistantItemViewModel>(chat.Turns[0].Items[1]);

        chat.ApplyComment(answer, " message text ", " Why? ", highlight: null, isRemoval: false);
        var comment = Assert.Single(chat.PendingComments);
        Assert.Equal((AnswerId, "message text", "Why?"), (comment.Comment.MessageId, comment.Comment.Quote, comment.Text));
        chat.ApplyComment(answer, "message text", "Say more", Assert.Single(answer.CommentHighlights!), isRemoval: false);
        Assert.Equal("Say more", Assert.Single(chat.PendingComments).Text);
        Assert.False(chat.HasOpenSheet);

        chat.ApplyComment(answer, "message text", "", Assert.Single(answer.CommentHighlights!), isRemoval: true);
        Assert.Empty(chat.PendingComments);
        Assert.Null(answer.CommentHighlights);
    }

    [Fact]
    public async Task ChangingComputerOrChatCannotApplyAnOldEditResultToTheNewSurface()
    {
        var sink = new EditSink();
        var chat = CreateChat(sink);
        chat.OpenMessageActionsCommand.Execute(chat.Turns[0].Items[0]);
        chat.EditSelectedMessageCommand.Execute(null);
        chat.EditedMessageText = "Old edit";
        var operation = chat.SaveMessageEditCommand.ExecuteAsync(null);
        chat.ResetHostState();
        var newChatId = Guid.NewGuid();
        chat.Reset(newChatId, "Different computer");
        chat.PromptText = "New draft";
        sink.Completion.SetResult(new RemoteCommandResult { Error = "Old error" });
        await operation;

        Assert.Equal(newChatId, chat.ChatId);
        Assert.Equal("New draft", chat.PromptText);
        Assert.Null(chat.MessageActionError);
        Assert.False(chat.HasOpenSheet);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void UnsupportedOrTruncatedMessagesKeepCopyAndSelectionButCannotBeEdited(bool supported, bool truncated)
    {
        var chat = CreateChat(new EditSink { SupportsMessageEditing = supported },
            truncated ? "Partial text" + RemoteProtocol.MobileTruncationMarker : "Original user message");
        var original = Assert.IsType<UserTurnItemViewModel>(chat.Turns[0].Items[0]);
        chat.OpenMessageActionsCommand.Execute(original);
        Assert.True(chat.HasSelectedMessageText);
        // Copy and Select text get the phone's localized notice, never the raw wire marker.
        Assert.Equal(ChatSessionStrings.LocalizeMobileTruncation(original.Text), chat.SelectedMessageText);
        if (truncated)
        {
            var language = ChatSessionStrings.Language;
            ChatSessionStrings.Load("he");
            try
            {
                Assert.DoesNotContain(RemoteProtocol.MobileTruncationMarker, chat.SelectedMessageText);
                Assert.EndsWith(ChatSessionStrings.Get("MobileTruncationNotice"), chat.SelectedMessageText);
            }
            finally
            {
                ChatSessionStrings.Load(language);
            }
        }
        Assert.False(chat.CanEditSelectedMessage);
        Assert.False(string.IsNullOrWhiteSpace(chat.MessageEditUnavailableReason));
        chat.EditSelectedMessageCommand.Execute(null);
        Assert.False(chat.IsEditingMessage);
    }

    [Fact]
    public Task HoldingTheBubblePaddingOpensReachableUserActionsAndCopyCopiesTheWholeMessage() =>
        RunUiAsync(412, async (shell, view, window) =>
        {
            var bubble = UserBubble(view);
            Assert.True(MessageLongPress.GetIsEnabled(bubble));
            var point = bubble.TranslatePoint(new Point(6, bubble.Bounds.Height - 6), window)!.Value;
            var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(point));
            Assert.True(ReferenceEquals(hit, bubble) || hit.GetVisualAncestors().Contains(bubble));
            var touch = window.TouchBegin(point);
            await Task.Delay(850);
            Pump(window);
            Assert.True(shell.Chat.IsMessageActionsOpen,
                $"Hold target: {(hit as Control)?.Name ?? hit.GetType().Name}; "
                + $"holding enabled: {InputElement.GetIsHoldingEnabled((StyledElement)hit)}");
            window.TouchEnd(touch, point);
            await SettleAsync(window);
            Assert.False(shell.Chat.IsEditingMessage);
            foreach (var name in new[] { "CopyMessageButton", "EditMessageButton", "SelectMessageTextButton" })
            {
                var button = Named<Button>(view, name);
                Assert.True(button.IsEffectivelyVisible);
                Assert.True(button.Bounds.Height >= 48 && button.Bounds.Width >= 48, $"{name}: {button.Bounds}");
            }
            Tap(window, Named<Button>(view, "CopyMessageButton"));
            await SettleAsync(window);
            Assert.False(shell.Chat.IsMessageActionsOpen);
            Assert.Equal("Original user message", await window.Clipboard!.TryGetTextAsync());
        });

    [Fact]
    public Task QuoteCopyUsesPhoneLanguageAndRequiresATapEvenWhenTheTranscriptCannotScroll() =>
        RunUiAsync(412, async (shell, view, window) =>
        {
            var transcript = Transcript(shell.Chat.ChatId);
            transcript.Revision++;
            var answer = transcript.Turns[0].Items[1];
            answer.Text = ">Hi team,\n>Thanks for reviewing.";
            answer.InteractionLanguage = "ja";
            shell.Chat.ApplyTranscript(transcript);
            await SettleAsync(window);

            var copy = Named<Button>(view, "PART_CopyQuoteButton");
            Assert.True(copy.Bounds.Width >= 48 && copy.Bounds.Height >= 48);
            var chip = Named<Panel>(copy, "PART_Chip");
            Assert.Equal(26, chip.Bounds.Width, precision: 1);
            Assert.Equal(26, chip.Bounds.Height, precision: 1);
            Assert.Equal("Copy", AutomationProperties.GetName(copy));

            var clipboard = window.Clipboard!;
            await clipboard.SetTextAsync("Previous clipboard contents");
            var start = copy.TranslatePoint(new Point(copy.Bounds.Width / 2, copy.Bounds.Height - 6), window)!.Value;
            var end = start - new Vector(0, 32);
            var touch = window.TouchBegin(start);
            window.TouchMove(touch, end);
            window.TouchEnd(touch, end);
            Pump(window);
            Assert.Equal("Previous clipboard contents", await clipboard.TryGetTextAsync());

            window.TouchEnd(window.TouchBegin(end), end);
            Pump(window);
            Assert.Equal("Hi team,\nThanks for reviewing.", await clipboard.TryGetTextAsync());
            Assert.Contains("copied", copy.Classes);
            Assert.Equal("Copied!", AutomationProperties.GetName(copy));
        });

    [Fact]
    public Task LongPressingAnAnswerSelectsAWordInPlace_AndItsBarRepliesWithIt() =>
        RunUiAsync(412, async (shell, view, window, server) =>
        {
            await PairClientAsync(shell, server);
            await LongPressAsync(window, AnswerWord(view, window, "message"));
            Assert.Equal("message", StrataTextSelection.GetTouchSelectionText());
            Assert.False(shell.Chat.IsMessageActionsOpen);
            // The words stay where they are, with Copy, then the PC's Reply and Comment, then Select all.
            Assert.Equal(["Copy", "Reply", "Comment", "Select All"], BarLabels());

            Tap(window, BarButton("Reply"));
            await SettleAsync(window);
            Assert.False(StrataTextSelection.HasTouchSelection());
            var reply = shell.Chat.PendingReply!;
            Assert.Equal((AnswerId, "message", true), (reply.MessageId, reply.Quote, reply.IsSelection));
            Assert.True(Named<Border>(view, "ComposerReplyBar").IsEffectivelyVisible);
            Assert.Equal("Replying to Lumi", shell.Chat.PendingReplyTitle);
            Assert.Equal(ChatSessionStrings.Get("Chat_ReplyPlaceholder"), shell.Chat.ComposerPlaceholder);

            shell.Chat.PromptText = "Why this word?";
            await shell.Chat.SendCommand.ExecuteAsync(null);
            var sent = await SentMessageAsync(server);
            Assert.Equal("Why this word?", sent.Get("message"));
            Assert.Equal((AnswerId, "message", true), (sent.ReplyTo!.MessageId, sent.ReplyTo.Quote, sent.ReplyTo.IsSelection));
            Assert.Null(sent.Comments);
            Assert.False(shell.Chat.HasPendingReply);
            // The message shows what it replied to at once.
            var echo = shell.Chat.Turns.SelectMany(turn => turn.Items).OfType<UserTurnItemViewModel>().Last();
            Assert.Equal(("Lumi", "message"), (echo.Reply!.ReplyAuthor, echo.Reply.ReplyPreview));
        });

    [Fact]
    public Task CommentingOnWordsMarksThem_AndTheirMessageGoesWithNothingTyped() =>
        RunUiAsync(412, async (shell, view, window, server) =>
        {
            await PairClientAsync(shell, server);
            await LongPressAsync(window, AnswerWord(view, window, "text"));
            Tap(window, BarButton("Comment"));
            await SettleAsync(window);
            Assert.True(shell.Chat.IsCommentEditorOpen);
            var box = Named<TextBox>(view, "CommentTextBox");
            Assert.True(box.IsFocused);
            Assert.Equal("text", shell.Chat.CommentEditor!.Excerpt);
            var answer = Assert.Single(shell.Chat.Turns.SelectMany(turn => turn.Items).OfType<AssistantItemViewModel>());
            // The words being commented on stay marked while the sheet is open.
            Assert.Equal("text", Assert.Single(answer.CommentHighlights!).Quote);

            box.Text = "Which text?";
            Tap(window, Named<Button>(view, "SaveCommentButton"));
            await SettleAsync(window);
            Assert.False(shell.Chat.IsCommentEditorOpen);
            var comment = Assert.Single(shell.Chat.PendingComments);
            Assert.Equal(("text", "Which text?"), (comment.Comment.Quote, comment.Text));
            Assert.True(Named<Button>(view, "ComposerCommentsBar").IsEffectivelyVisible);
            var mark = Assert.Single(answer.CommentHighlights!);
            Assert.Same(comment, mark.Tag);

            // A tap on the marked words opens their comment again.
            var markdown = Named<StrataMarkdown>(view, "AnswerMarkdown");
            markdown.RaiseEvent(new StrataCommentHighlightEventArgs(StrataMarkdown.CommentHighlightTappedEvent, mark));
            await SettleAsync(window);
            Assert.True(shell.Chat.IsCommentEditorOpen);
            Assert.Same(comment, shell.Chat.CommentEditor!.Existing);
            Tap(window, Named<Button>(view, "CancelCommentButton"));
            await SettleAsync(window);

            Assert.True(shell.Chat.SendCommand.CanExecute(null));
            await shell.Chat.SendCommand.ExecuteAsync(null);
            var sent = await SentMessageAsync(server);
            Assert.Equal("", sent.Get("message"));
            var carried = Assert.Single(sent.Comments!);
            Assert.Equal((AnswerId, "text", "Which text?"), (carried.MessageId, carried.Quote, carried.Text));
            Assert.Empty(shell.Chat.PendingComments);
            Assert.Null(answer.CommentHighlights);
            var echo = shell.Chat.Turns.SelectMany(turn => turn.Items).OfType<UserTurnItemViewModel>().Last();
            Assert.Equal("", echo.Text);
            Assert.Equal("Which text?", Assert.Single(echo.Comments).Text);
        });

    [Fact]
    public Task SelectTextSelectsTheBubbleInPlace_WhoseBarCopiesIt() =>
        RunUiAsync(412, async (shell, view, window) =>
        {
            Hold(UserBubble(view));
            await SettleAsync(window);
            Tap(window, Named<Button>(view, "SelectMessageTextButton"));
            await SettleAsync(window);
            Assert.False(shell.Chat.IsMessageActionsOpen);
            Assert.Equal("Original user message", StrataTextSelection.GetTouchSelectionText());
            // The user's own words aren't replied to or commented on, and all of them are already selected.
            Assert.Equal(["Copy"], BarLabels());

            Tap(window, BarButton("Copy"));
            await SettleAsync(window);
            Assert.Equal("Original user message", await window.Clipboard!.TryGetTextAsync());
        });

    [Fact]
    public Task APcWithoutRepliesOffersOnlyCopy() =>
        RunUiAsync(412, async (shell, view, window, _) =>
        {
            Assert.False(AnswerAction(view, "PART_ReplyButton").IsEffectivelyVisible);
            await LongPressAsync(window, AnswerWord(view, window, "message"));
            Assert.Equal(["Copy", "Select All"], BarLabels());
        }, replies: false);

    [Fact]
    public async Task RepliesAndCommentsStayWithTheirChatsDraft_AndComeBackWhenASendFails()
    {
        var sink = new EditSink();
        var chat = CreateChat(sink);
        var first = chat.ChatId;
        var answer = Assert.Single(chat.Turns.SelectMany(turn => turn.Items).OfType<AssistantItemViewModel>());
        chat.ReplyToMessageCommand.Execute(answer);
        Assert.Equal((AnswerId, "Assistant message text.", false), (chat.PendingReply!.MessageId, chat.PendingReply.Quote, chat.PendingReply.IsSelection));
        chat.CommentOnSelectionCommand.Execute(new StrataTextSelectionRequest("message", new Border { DataContext = answer }));
        chat.CommentEditor!.Text = "Why?";
        chat.SaveCommentCommand.Execute(null);

        chat.Reset(Guid.NewGuid(), "Another chat");
        Assert.False(chat.HasPendingReply);
        Assert.Empty(chat.PendingComments);
        chat.Reset(first, "Message actions");
        chat.ApplyTranscript(Transcript(first));
        Assert.Equal("Assistant message text.", chat.PendingReply!.Quote);
        Assert.Equal("Why?", Assert.Single(chat.PendingComments).Text);
        Assert.Single(Assert.Single(chat.Turns.SelectMany(turn => turn.Items).OfType<AssistantItemViewModel>()).CommentHighlights!);

        chat.PromptText = "Tell me more";
        var send = chat.SendCommand.ExecuteAsync(null);
        Assert.False(chat.HasPendingReply);
        Assert.Empty(chat.PendingComments);
        sink.Completion.SetResult(new RemoteCommandResult { Error = "The PC said no." });
        await send;
        // Turned down, the message comes back whole: its words, its reply and its comment.
        Assert.Equal("Tell me more", chat.PromptText);
        Assert.Equal("Assistant message text.", chat.PendingReply!.Quote);
        Assert.Equal("Why?", Assert.Single(chat.PendingComments).Text);
    }

    [Fact]
    public async Task ASendThePcTookAfterAll_LeavesOnlyTheRepliesAndCommentsMadeSince()
    {
        var sink = new EditSink();
        var chat = CreateChat(sink);
        var answer = Assert.Single(chat.Turns.SelectMany(turn => turn.Items).OfType<AssistantItemViewModel>());
        chat.ReplyToMessageCommand.Execute(answer);
        AddComment(chat, answer, "message", "Why?");

        var send = chat.SendCommand.ExecuteAsync(null);
        sink.Completion.SetResult(new RemoteCommandResult { Error = "Connection interrupted", IsOutcomeUnknown = true });
        await send;
        // Its answer was lost: the reply and comment come back, and a comment is added after them.
        Assert.True(chat.HasPendingReply);
        AddComment(chat, answer, "text", "And this?");
        Assert.Equal(["Why?", "And this?"], chat.PendingComments.Select(comment => comment.Text));

        // The PC had taken it: what it carried leaves the draft, so it can't go twice; what came since stays.
        var request = Assert.Single(chat.GetPendingSendReconciliations());
        Assert.True(chat.TryReconcilePendingSend(request, AcceptedSend(chat.ChatId, request.RequestId)));
        Assert.False(chat.HasPendingReply);
        Assert.Equal("And this?", Assert.Single(chat.PendingComments).Text);
    }

    [Fact]
    public async Task ASendGivenBackWhileACommentIsOpen_KeepsWhatItsSheetSays()
    {
        var sink = new EditSink();
        var chat = CreateChat(sink);
        var answer = Assert.Single(chat.Turns.SelectMany(turn => turn.Items).OfType<AssistantItemViewModel>());
        AddComment(chat, answer, "message", "Why?");
        var send = chat.SendCommand.ExecuteAsync(null);

        // While the message is on its way, a new comment is written, then opened again to change it.
        AddComment(chat, answer, "text", "And this?");
        chat.EditCommentCommand.Execute(Assert.Single(chat.PendingComments));
        chat.CommentEditor!.Text = "And this, too?";
        sink.Completion.SetResult(new RemoteCommandResult { Error = "The PC said no." });
        await send;
        Assert.Equal(["message", "text"], chat.PendingComments.Select(comment => comment.Comment.Quote));
        var mark = Assert.Single(answer.CommentHighlights!, highlight => highlight.Quote == "text");
        Assert.Equal(mark, answer.ActiveCommentHighlight);

        // The comments came back as the draft holds them, and the open sheet's change still lands on its comment.
        chat.SaveCommentCommand.Execute(null);
        Assert.Equal(["Why?", "And this, too?"], chat.PendingComments.Select(comment => comment.Text));
    }

    private static void AddComment(MobileChatViewModel chat, AssistantItemViewModel answer, string words, string text)
    {
        chat.CommentOnSelectionCommand.Execute(new StrataTextSelectionRequest(words, new Border { DataContext = answer }));
        chat.CommentEditor!.Text = text;
        chat.SaveCommentCommand.Execute(null);
    }

    /// <summary>A transcript in which the PC holds the message a send asked for.</summary>
    private static RemoteTranscript AcceptedSend(Guid chatId, string requestId) => new()
    {
        ChatId = chatId, Revision = 2, TotalRawMessageCount = 3,
        Turns =
        [
            new RemoteTranscriptTurn
            {
                Id = "sent",
                Items = [new() { Id = Guid.NewGuid().ToString("N"), Kind = RemoteProtocol.ItemKinds.User, RequestId = requestId }]
            }
        ],
        Status = new RemoteChatStatus { ChatId = chatId }
    };

    [Fact]
    public Task AnAnswerThatFinishesStreaming_CanBeRepliedToAtOnce() =>
        RunUiAsync(412, async (shell, view, window) =>
        {
            var chatId = Guid.NewGuid();
            var userId = Guid.NewGuid().ToString("N");
            RemoteTranscript Answer(bool streaming, long revision) => new()
            {
                ChatId = chatId, Revision = revision,
                Turns =
                [
                    new RemoteTranscriptTurn
                    {
                        Id = "turn", FinalAnswerId = AnswerId.ToString("N"),
                        Items =
                        [
                            new() { Id = userId, Kind = RemoteProtocol.ItemKinds.User, Text = "Original user message" },
                            new()
                            {
                                Id = AnswerId.ToString("N"), Kind = RemoteProtocol.ItemKinds.Assistant,
                                Text = "Assistant message text.", IsStreaming = streaming
                            }
                        ]
                    }
                ]
            };

            // The answer's actions are built while Lumi still writes it, then it finishes in place.
            shell.Chat.Reset(chatId, "Streaming");
            shell.Chat.ApplyTranscript(Answer(streaming: true, revision: 1));
            await SettleAsync(window);
            shell.Chat.ApplyTranscript(Answer(streaming: false, revision: 2));
            await SettleAsync(window);

            var reply = AnswerAction(view, "PART_ReplyButton");
            Assert.True(reply.IsEffectivelyEnabled);
            Tap(window, reply);
            Assert.Equal(AnswerId, shell.Chat.PendingReply!.MessageId);
        });

    private static StrataChatMessage UserBubble(Control view) =>
        view.GetVisualDescendants().OfType<StrataChatMessage>().First(message => message.DataContext is UserTurnItemViewModel);

    private static Button AnswerAction(Control view, string name) =>
        view.GetVisualDescendants().OfType<StrataChatMessage>().First(message => message.DataContext is AssistantItemViewModel)
            .GetVisualDescendants().OfType<Button>().Single(button => button.Name == name);

    private static Point AnswerWord(Control view, Window window, string word)
    {
        var block = view.GetVisualDescendants().OfType<SelectableTextBlock>().Single(candidate =>
            StrataTextSelection.GetSelectableText(candidate).Contains("Assistant message text", StringComparison.Ordinal));
        var start = StrataTextSelection.GetSelectableText(block).IndexOf(word, StringComparison.Ordinal);
        var center = block.TextLayout.HitTestTextRange(start, word.Length).First().Center
                     + new Vector(block.Padding.Left, block.Padding.Top);
        return block.TranslatePoint(center, window)!.Value;
    }

    /// <summary>A finger rests on <paramref name="point"/> past the long-press time, then lifts.</summary>
    private static async Task LongPressAsync(Window window, Point point)
    {
        var touch = window.TouchBegin(point);
        await Task.Delay(850);
        Pump(window);
        window.TouchEnd(touch, point);
        await SettleAsync(window);
    }

    /// <summary>The PC takes commands only from a phone it paired with.</summary>
    private static async Task PairClientAsync(MobileShellViewModel shell, FakeLumiDesktop server)
    {
        var pairing = await shell.Client.PairAsync(server.BaseUrl, server.PairingCode!, CancellationToken.None);
        Assert.True(pairing.Ok, pairing.Error);
        shell.Client.Configure(server.BaseUrl, pairing.Token);
    }

    private static async Task<RemoteCommand> SentMessageAsync(FakeLumiDesktop server)
    {
        // The bubble shows before the network call, so the PC hears the message a moment later.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            lock (server.ReceivedCommands)
            {
                if (server.ReceivedCommands.LastOrDefault(command => command.Action == RemoteProtocol.Actions.SendMessage) is { } sent)
                    return sent;
            }
            Assert.True(DateTime.UtcNow < deadline, "The message never reached the PC.");
            await Task.Delay(25);
        }
    }
    private static string[] BarLabels() =>
        [.. StrataTextSelection.GetTouchSelectionLayer()!.BarButtons.Select(button => AutomationProperties.GetName(button) ?? "")];

    private static Button BarButton(string label) =>
        StrataTextSelection.GetTouchSelectionLayer()!.BarButtons.Single(button => AutomationProperties.GetName(button) == label);

    [Theory]
    [InlineData(320, "en", false)]
    [InlineData(884, "he", true)]
    public Task EditIsLocalizedAndCancelableWithoutChangingAnyComposerDraft(double width, string language, bool light) =>
        RunUiAsync(width, async (shell, view, window) =>
        {
            shell.Chat.PromptText = "Newer draft";
            Hold(UserBubble(view));
            await SettleAsync(window);
            Tap(window, Named<Button>(view, "EditMessageButton"));
            await SettleAsync(window);
            var editor = Named<TextBox>(view, "MessageEditTextBox");
            Assert.True(editor.IsFocused);
            Assert.Equal("Original user message", editor.Text);
            Assert.Equal("Newer draft", shell.Chat.PromptText);
            editor.Text = "An unsent correction";
            Pump(window);
            Assert.Equal("An unsent correction", shell.Chat.EditedMessageText);
            var sheet = Named<StrataBottomSheet>(view, "MessageEditSheet");
            Assert.Equal(ChatSessionStrings.Get("EditMessage"), sheet.Title);
            Assert.Equal(ChatSessionStrings.Get("MessageEditWarning"), sheet.Description);
            Assert.False(Named<Panel>(view, "MessageMenuLayer").IsVisible);
            var save = Named<Button>(view, "SaveMessageEditButton");
            Assert.True(save.Bounds.Height >= 48);
            Assert.True(save.TranslatePoint(new Point(save.Bounds.Width, save.Bounds.Height), view)!.Value.Y <= view.Bounds.Height);
            Tap(window, Named<Button>(view, "CancelMessageEditButton"));
            await SettleAsync(window);
            // Cancel ends the message's actions, as a phone's editor does, rather than reopening its menu.
            Assert.False(shell.Chat.IsMessageActionsOpen);
            Assert.False(shell.Chat.HasOpenSheet);
            Assert.False(Named<Panel>(view, "MessageMenuLayer").IsVisible);
            Assert.Equal("Newer draft", shell.Chat.PromptText);
            Assert.Equal("Original user message", Assert.IsType<UserTurnItemViewModel>(shell.Chat.Turns[0].Items[0]).Text);
            Assert.False(shell.Chat.DismissTopmostSheet());
        }, language, light);

    private static readonly string LongMessage = string.Join("\n\n", Enumerable.Range(1, 16)
        .Select(i => $"Paragraph {i}: a long message needs room to scroll and to be edited."));

    [Theory]
    [InlineData(412, 800, "en", 262, false)]
    [InlineData(884, 800, "he", 300, false)]
    [InlineData(852, 393, "en", 145, false)]
    [InlineData(852, 393, "he", 145, true)]
    public Task LongMessageEditorFitsAboveTheKeyboardAndKeepsItsActionsReachable(
        double width, double height, string language, double keyboardTop, bool hostResizesViewport) =>
        RunUiAsync(width, async (shell, view, window) =>
        {
            Hold(UserBubble(view));
            await SettleAsync(window);
            Tap(window, Named<Button>(view, "EditMessageButton"));
            await SettleAsync(window);

            if (hostResizesViewport)
                window.Height = keyboardTop;
            view.ApplyPlatformInsets(new Thickness(0, 36, 0, 20), hostResizesViewport ? 0 : height - keyboardTop);
            await SettleAsync(window);

            var editor = Named<TextBox>(view, "MessageEditTextBox");
            Assert.Equal(LongMessage, editor.Text);
            var placement = NativeTextInputOverlay.GetVisiblePlacement(editor, window);
            Assert.NotNull(placement);
            Assert.Equal(placement.Value.Bounds, placement.Value.ClipBounds);
            Assert.True(placement.Value.Bounds.Height >= (hostResizesViewport ? 30 : 48),
                $"Editor bounds: {placement.Value.Bounds}");
            Assert.True(placement.Value.Bounds.Bottom <= keyboardTop, $"Editor bounds: {placement.Value.Bounds}");
            var scroll = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.True(scroll.Extent.Height > scroll.Viewport.Height,
                $"Editor: {editor.Bounds}, scroll bounds: {scroll.Bounds}, extent: {scroll.Extent}, viewport: {scroll.Viewport}");
            var save = Named<Button>(view, "SaveMessageEditButton");
            var saveBounds = ScreenRect(save, window);
            Assert.True(saveBounds.Bottom <= keyboardTop && saveBounds.Height >= 48, $"Save bounds: {saveBounds}");
            Assert.True(saveBounds.Top > placement.Value.Bounds.Bottom,
                $"Save bounds: {saveBounds}; editor bounds: {placement.Value.Bounds}");
            AssertButtonHit(window, save);
            Tap(window, Named<Button>(view, "CancelMessageEditButton"));
            Assert.False(shell.Chat.IsMessageEditorOpen);
        }, language, userText: LongMessage, height: height);

    [Theory]
    [InlineData(852, 393, "en", 145, false)]
    [InlineData(852, 393, "he", 145, true)]
    public Task TheCommentEditorFitsAboveTheKeyboard_ClearOfItsActions(
        double width, double height, string language, double keyboardTop, bool hostResizesViewport) =>
        RunUiAsync(width, async (shell, view, window) =>
        {
            var answer = shell.Chat.Turns.SelectMany(turn => turn.Items).OfType<AssistantItemViewModel>().Single();
            shell.Chat.CommentOnSelectionCommand.Execute(new StrataTextSelectionRequest("text", new Border { DataContext = answer }));
            await SettleAsync(window);
            Assert.True(shell.Chat.IsCommentEditorOpen);

            if (hostResizesViewport)
                window.Height = keyboardTop;
            view.ApplyPlatformInsets(new Thickness(0, 36, 0, 20), hostResizesViewport ? 0 : height - keyboardTop);
            await SettleAsync(window);

            var editor = Named<TextBox>(view, "CommentTextBox");
            var placement = NativeTextInputOverlay.GetVisiblePlacement(editor, window);
            Assert.NotNull(placement);
            Assert.Equal(placement.Value.Bounds, placement.Value.ClipBounds);
            // An empty comment needs a line, and its box grows as the comment does.
            Assert.True(placement.Value.Bounds.Top >= 0 && placement.Value.Bounds.Height >= 30,
                $"Editor bounds: {placement.Value.Bounds}");
            var save = Named<Button>(view, "SaveCommentButton");
            var saveBounds = ScreenRect(save, window);
            Assert.True(saveBounds.Bottom <= keyboardTop && saveBounds.Height >= 48, $"Save bounds: {saveBounds}");
            Assert.True(saveBounds.Top >= placement.Value.Bounds.Bottom,
                $"Save bounds: {saveBounds}; editor bounds: {placement.Value.Bounds}");
            AssertButtonHit(window, save);
        }, language, height: height);

    [Theory]
    [InlineData(412, "en")]
    [InlineData(884, "he")]
    public Task TheMenuFloatsBesideTheLitBubbleAlignedToItsOuterEdge(double width, string language) =>
        RunUiAsync(width, async (shell, view, window) =>
        {
            var chatView = view.GetVisualDescendants().OfType<ChatDetailView>().Single();
            var bubble = UserBubble(view);
            Hold(bubble);
            await SettleAsync(window);
            Assert.True(shell.Chat.IsMessageMenuOpen);

            var layer = Named<Panel>(view, "MessageMenuLayer");
            Assert.True(layer.IsEffectivelyVisible);
            Assert.Equal(Avalonia.Media.FlowDirection.LeftToRight, layer.FlowDirection);
            Assert.Equal(ChatSessionStrings.UiFlowDirection, Named<Border>(view, "MessageMenu").FlowDirection);
            var part = bubble.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Bubble");
            var lit = ScreenRect(part, layer);
            AssertClose(lit, chatView.MessageHighlightBounds);

            var menu = ScreenRect(Named<Panel>(view, "MessageMenuSurface"), layer);
            AssertClose(chatView.MessageMenuBounds, menu);
            Assert.True(new Rect(layer.Bounds.Size).Contains(menu), $"{menu} leaves {layer.Bounds}");
            Assert.False(menu.Intersects(lit), $"{menu} covers the message {lit}");
            Assert.InRange(Math.Abs(menu.Right - lit.Right), 0, 1);
            Assert.InRange(menu.Top - lit.Bottom, ChatDetailView.MessageMenuGap - 1, ChatDetailView.MessageMenuGap + 1);

            // The page dims around the message, which stays lit.
            var scrim = Named<Avalonia.Controls.Shapes.Path>(view, "MessageMenuScrim");
            Assert.False(scrim.IsHitTestVisible);
            var dim = Assert.IsType<Avalonia.Media.CombinedGeometry>(scrim.Data);
            Assert.Equal(Avalonia.Media.GeometryCombineMode.Exclude, dim.GeometryCombineMode);
            Assert.Equal(new Rect(layer.Bounds.Size), Assert.IsType<Avalonia.Media.RectangleGeometry>(dim.Geometry1).Rect);
            Assert.NotNull(dim.Geometry2);
            Assert.Equal(part.CornerRadius, chatView.MessageHighlightCorners);

            // Every row is a 48 dp target with its glyph in one column, centred on the label.
            var rows = new[] { "CopyMessageButton", "EditMessageButton", "SelectMessageTextButton" }
                .Select(name => Named<Button>(view, name)).ToArray();
            var icons = rows.Select(row => row.GetVisualDescendants().OfType<StrataLineIcon>().Single()).ToArray();
            foreach (var (row, icon) in rows.Zip(icons))
            {
                Assert.True(row.IsEffectivelyVisible);
                Assert.True(row.Bounds.Height >= 48 && row.Bounds.Width >= 48, $"{row.Name}: {row.Bounds}");
                var glyph = ScreenRect(icon, layer);
                var label = ScreenRect(row.GetVisualDescendants().OfType<TextBlock>().First(), layer);
                Assert.InRange(Math.Abs(glyph.Center.Y - label.Center.Y), 0, 1);
                Assert.Equal(20, glyph.Width);
            }
            var columns = icons.Select(icon => ScreenRect(icon, layer).Center.X).ToArray();
            Assert.All(columns, x => Assert.InRange(Math.Abs(x - columns[0]), 0, 0.5));
        }, language);

    [Fact]
    public Task TouchingTheDimOrPressingBackClosesTheMenu() =>
        RunUiAsync(412, async (shell, view, window) =>
        {
            Hold(UserBubble(view));
            await SettleAsync(window);
            var layer = Named<Panel>(view, "MessageMenuLayer");
            var point = layer.TranslatePoint(new Point(layer.Bounds.Width / 2, 24), window)!.Value;
            var hit = Assert.IsAssignableFrom<Control>(window.InputHitTest(point));
            Assert.Equal("MessageMenuDismissArea", hit.Name);
            var touch = window.TouchBegin(point);
            window.TouchEnd(touch, point);
            await SettleAsync(window);
            Assert.False(shell.Chat.IsMessageActionsOpen);
            Assert.False(layer.IsVisible);

            Hold(UserBubble(view));
            await SettleAsync(window);
            Assert.True(shell.Chat.IsMessageMenuOpen);
            Assert.True(shell.Chat.DismissTopmostSheet());
            Assert.False(shell.Chat.HasOpenSheet);
        });

    [Fact]
    public void TheMenuGoesBelowThenAboveThenBesideThePressAndStaysOnScreen()
    {
        var area = new Rect(12, 12, 388, 776);
        var menu = new Size(220, 160);

        var below = ChatDetailView.PlaceMessageMenu(area, new Rect(200, 100, 190, 60), menu, alignEnd: true, press: null);
        Assert.True(below.IsBelow);
        Assert.Equal(new Rect(170, 168, 220, 160), below.Bounds);

        var above = ChatDetailView.PlaceMessageMenu(area, new Rect(200, 680, 190, 60), menu, alignEnd: true, press: null);
        Assert.False(above.IsBelow);
        Assert.Equal(512, above.Bounds.Y);

        // A message taller than the screen: the card sits by the finger, centred on it over an answer.
        var tall = new Rect(0, -400, 412, 1600);
        var byPress = ChatDetailView.PlaceMessageMenu(area, tall, menu, alignEnd: false, press: new Point(30, 300));
        Assert.True(byPress.IsBelow);
        Assert.Equal(new Rect(12, 308, 220, 160), byPress.Bounds);
        var nearBottom = ChatDetailView.PlaceMessageMenu(area, tall, menu, alignEnd: false, press: new Point(300, 760));
        Assert.False(nearBottom.IsBelow);
        Assert.Equal(new Rect(180, 592, 220, 160), nearBottom.Bounds);

        var noPress = ChatDetailView.PlaceMessageMenu(area, tall, menu, alignEnd: false, press: null);
        Assert.True(area.Contains(noPress.Bounds));
    }

    [Fact]
    public Task MenuGlyphsShareThePencilsBoxOnTheLineIconGrid() =>
        RunUiAsync(412, (shell, view, window) =>
        {
            var pencil = StrataIcons.Pencil.Bounds;
            foreach (var key in new[] { "Mobile.Icon.Copy", "Mobile.Icon.SelectText" })
            {
                Assert.True(view.TryFindResource(key, view.ActualThemeVariant, out var resource), key);
                var bounds = Assert.IsAssignableFrom<Avalonia.Media.Geometry>(resource).Bounds;
                Assert.InRange(bounds.Center.X, 11.5, 12.5);
                Assert.InRange(bounds.Center.Y, 11.5, 12.5);
                Assert.InRange(bounds.Width, pencil.Width - 1, pencil.Width + 1);
                Assert.InRange(bounds.Height, pencil.Height - 1, pencil.Height + 1);
            }
            return Task.CompletedTask;
        });

    [Fact]
    public Task TheMenuFollowsItsMessageWhenTheTranscriptScrollsUnderIt() =>
        RunUiAsync(412, async (shell, view, window) =>
        {
            var long_ = string.Join("\n\n", Enumerable.Range(1, 40).Select(i => $"Paragraph {i} of a streaming answer."));
            var transcript = Transcript(shell.Chat.ChatId);
            transcript.Revision = 2;
            transcript.Turns[0].Items[1].Text = long_;
            shell.Chat.ApplyTranscript(transcript);
            await SettleAsync(window);

            var chatView = view.GetVisualDescendants().OfType<ChatDetailView>().Single();
            var bubble = UserBubble(view);
            var scroller = bubble.GetVisualAncestors().OfType<ScrollViewer>().First();
            scroller.Offset = new Vector(0, 0);
            await SettleAsync(window);
            Hold(bubble);
            await SettleAsync(window);
            var before = chatView.MessageHighlightBounds;

            // A streaming answer's follow moves the transcript while the menu is open.
            scroller.Offset = new Vector(0, 60);
            await SettleAsync(window);
            Assert.True(shell.Chat.IsMessageMenuOpen);
            var part = bubble.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Bubble");
            var lit = ScreenRect(part, Named<Panel>(view, "MessageMenuLayer"));
            Assert.InRange(before.Y - lit.Y, 59, 61);
            AssertClose(lit, chatView.MessageHighlightBounds);
            Assert.InRange(chatView.MessageMenuBounds.Top - lit.Bottom,
                ChatDetailView.MessageMenuGap - 1, ChatDetailView.MessageMenuGap + 1);
        });

    [Fact]
    public async Task TheJustSentBubbleOpensTheMenuWithEditWaitingForTheDesktop()
    {
        var sink = new EditSink();
        var chat = CreateChat(sink);
        chat.PromptText = "Just sent";
        var send = chat.SendCommand.ExecuteAsync(null);
        var echo = chat.Turns.SelectMany(turn => turn.Items).OfType<UserTurnItemViewModel>()
            .Single(item => item.Text == "Just sent");

        Assert.NotNull(echo.OpenActionsCommand);
        echo.OpenActionsCommand!.Execute(null);
        Assert.True(chat.IsMessageMenuOpen);
        Assert.Equal("Just sent", chat.SelectedMessageText);
        Assert.False(chat.CanEditSelectedMessage);
        Assert.Equal(ChatSessionStrings.Get("MessageEditPending"), chat.MessageEditUnavailableReason);

        sink.Completion.SetResult(new RemoteCommandResult { Ok = true, ChatId = chat.ChatId });
        await send;
    }

    [Theory]
    [InlineData("en")]
    [InlineData("he")]
    public Task MyLumisBubblesStayLitExactlyAsTheyAreDrawn_TightCornerAndAll(string language) =>
        RunUiAsync(412, async (shell, view, window) =>
        {
            var id = Guid.NewGuid();
            shell.Chat.Reset(id, "Pixel");
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = id, Revision = 1, IsCompanion = true,
                Companion = new RemoteCompanionProfile { Name = "Pixel", Glyph = "🦊", ColorId = "sunset" },
                Status = new RemoteChatStatus { ChatId = id },
                Turns =
                [
                    new RemoteTranscriptTurn
                    {
                        Id = "t0",
                        Items =
                        [
                            CompanionBubble("u0", RemoteProtocol.ItemKinds.User, "hi"),
                            CompanionBubble("a0", RemoteProtocol.ItemKinds.Assistant, "Hey! Good to see you."),
                            CompanionBubble("a1", RemoteProtocol.ItemKinds.Assistant, "How was the day?")
                        ]
                    }
                ]
            });
            await SettleAsync(window);

            var chatView = view.GetVisualDescendants().OfType<ChatDetailView>().Single();
            var layer = Named<Panel>(view, "MessageMenuLayer");
            var scrim = Named<Avalonia.Controls.Shapes.Path>(view, "MessageMenuScrim");
            var bubbles = view.GetVisualDescendants().OfType<StrataChatBubble>()
                .Where(bubble => bubble.Name == "CompanionBubble").ToList();
            Assert.Equal(3, bubbles.Count);
            foreach (var bubble in bubbles)
            {
                Hold(bubble);
                await SettleAsync(window);
                Assert.True(shell.Chat.IsMessageMenuOpen);
                var part = bubble.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Bubble");
                var lit = ScreenRect(part, layer);
                AssertClose(lit, chatView.MessageHighlightBounds);
                // The transcript keeps its sides in every language, so the corners are the bubble's own.
                var drawn = part.CornerRadius;
                Assert.Equal(drawn, chatView.MessageHighlightCorners);

                // The page dims everywhere but the bubble: lit through its body and into each corner only
                // as far as that corner's own curve (Lumi's tail corner is tight, the others round).
                var dim = scrim.Data!;
                Assert.False(dim.FillContains(lit.Center));
                Assert.True(dim.FillContains(new Point(lit.Center.X, lit.Top - 2)));
                AssertCornerFollowsItsCurve(dim, lit.TopLeft, 1, 1, drawn.TopLeft);
                AssertCornerFollowsItsCurve(dim, lit.TopRight, -1, 1, drawn.TopRight);
                AssertCornerFollowsItsCurve(dim, lit.BottomRight, -1, -1, drawn.BottomRight);
                AssertCornerFollowsItsCurve(dim, lit.BottomLeft, 1, -1, drawn.BottomLeft);

                shell.Chat.CloseMessageActionsCommand.Execute(null);
                await SettleAsync(window);
            }
        }, language, rendered: true);

    /// <summary>
    /// Two DIPs in from both edges of a corner lies beyond its curve once the radius passes
    /// 2 / (1 - 1/√2) ≈ 6.8: dimmed at a round corner, lit at a tight one.
    /// </summary>
    private static void AssertCornerFollowsItsCurve(Avalonia.Media.Geometry dim, Point corner, int x, int y, double radius) =>
        Assert.True(dim.FillContains(new Point(corner.X + 2 * x, corner.Y + 2 * y)) == radius > 6.83,
            $"The corner at {corner} (radius {radius}) is {(radius > 6.83 ? "lit beyond its curve" : "dimmed within it")}");

    private static RemoteTranscriptItem CompanionBubble(string id, string kind, string text) => new()
    {
        Id = id, Kind = kind, Text = text, MessageId = id,
        IsProgress = kind == RemoteProtocol.ItemKinds.Assistant ? false : null,
        Timestamp = DateTimeOffset.Now
    };

    private static Rect ScreenRect(Visual visual, Visual layer) =>
        new Rect(visual.Bounds.Size).TransformToAABB(visual.TransformToVisual(layer)!.Value);

    private static void AssertClose(Rect expected, Rect actual)
    {
        Assert.True(Math.Abs(expected.X - actual.X) < 1 && Math.Abs(expected.Y - actual.Y) < 1
            && Math.Abs(expected.Width - actual.Width) < 1 && Math.Abs(expected.Height - actual.Height) < 1,
            $"Expected {expected}, got {actual}");
    }

    private static MobileChatViewModel CreateChat(EditSink sink, string userText = "Original user message")
    {
        var chat = new MobileChatViewModel(sink, action => action());
        chat.Reset(Guid.NewGuid(), "Message actions");
        chat.ApplyTranscript(Transcript(chat.ChatId, userText));
        return chat;
    }

    /// <summary>The answer's message, which a reply or comment names.</summary>
    private static readonly Guid AnswerId = new("7b0c1f52-35d1-4a4e-9a51-2f6c58f0a3d1");

    private static RemoteTranscript Transcript(Guid id, string userText = "Original user message") => new()
    {
        ChatId = id, Revision = 1,
        Turns =
        [
            new RemoteTranscriptTurn
            {
                Id = "turn", FinalAnswerId = AnswerId.ToString("N"),
                Items =
                [
                    new() { Id = Guid.NewGuid().ToString("N"), Kind = RemoteProtocol.ItemKinds.User, Text = userText },
                    new() { Id = AnswerId.ToString("N"), Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Assistant message text." }
                ]
            }
        ]
    };

    private static Task RunUiAsync(double width, Func<MobileShellViewModel, MobileShellView, Window, Task> test,
        string language = "en", bool light = false, bool rendered = false, string userText = "Original user message",
        double height = 800) =>
        RunUiAsync(width, (shell, view, window, _) => test(shell, view, window), language, light, rendered, userText, height);

    private static async Task RunUiAsync(double width,
        Func<MobileShellViewModel, MobileShellView, Window, FakeLumiDesktop, Task> test,
        string language = "en", bool light = false, bool rendered = false, string userText = "Original user message",
        double height = 800, bool replies = true)
    {
        // A rendered session draws with Skia, so geometry (such as the dim around a lit message) is real.
        using var session = HeadlessMobileSession.Start(rendered ? typeof(MobileMotionRenderApp) : null);
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(async () =>
        {
            var previousLanguage = ChatSessionStrings.Language;
            ChatSessionStrings.Load(language);
            await using var server = new FakeLumiDesktop();
            server.Capabilities.Add(RemoteProtocol.Capabilities.MessageEditingV1);
            if (replies)
                server.Capabilities.Add(RemoteProtocol.Capabilities.RepliesCommentsV1);
            server.Start();
            await using var shell = new MobileShellViewModel(store: session.NewStore(), post: action =>
            {
                if (Dispatcher.UIThread.CheckAccess()) action();
                else Dispatcher.UIThread.Post(action);
            });
            await shell.Client.HelloAsync(server.BaseUrl, CancellationToken.None);
            shell.Chat.RefreshReplyCapabilities();
            shell.IsPaired = shell.IsConnected = shell.IsHostReady = true;
            shell.Chat.Reset(Guid.NewGuid(), "Message actions");
            shell.Chat.ApplyTranscript(Transcript(shell.Chat.ChatId, userText));
            shell.IsDrawerOpen = false;
            var view = new MobileShellView { DataContext = shell };
            var window = new Window
            {
                Width = width, Height = height, Content = view,
                RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark
            };
            try
            {
                window.Show();
                await SettleAsync(window);
                await test(shell, view, window, server);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                StrataTextSelection.ClearTouchSelection();
                window.Close();
                ChatSessionStrings.Load(previousLanguage);
            }
        }, CancellationToken.None);
        failure?.Throw();
    }

    private static T Named<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static void Pump(Window window)
    {
        window.InvalidateMeasure();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task SettleAsync(Window window)
    {
        Pump(window);
        using (window.CaptureRenderedFrame()) { }
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(StrataBottomSheet.OpenDuration + TimeSpan.FromMilliseconds(60));
        Pump(window);
        using var frame = window.CaptureRenderedFrame();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Hold(Control control)
    {
        var args = (HoldingRoutedEventArgs)Activator.CreateInstance(typeof(HoldingRoutedEventArgs),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
            binder: null, [HoldingState.Started, new Point(12, 12), PointerType.Touch, null], culture: null)!;
        control.RaiseEvent(args);
    }

    private static void Tap(Window window, Button button)
    {
        var point = AssertButtonHit(window, button);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Pump(window);
    }

    private static Point AssertButtonHit(Window window, Button button)
    {
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(point));
        Assert.True(ReferenceEquals(hit, button) || hit.GetVisualAncestors().Contains(button),
            $"{button.Name} at {point} ({button.Bounds}) is covered by "
            + $"{hit.GetType().Name} {(hit as Control)?.Name}; "
            + $"ancestry: {string.Join(" > ", hit.GetVisualAncestors().OfType<Control>().Select(control => control.Name ?? control.GetType().Name))}");
        return point;
    }

    private sealed class EditSink : IRemoteCommandSink
    {
        public bool SupportsMessageEditing { get; init; } = true;
        public bool SupportsRepliesAndComments { get; init; } = true;
        public List<RemoteCommand> Commands { get; } = [];
        public TaskCompletionSource<RemoteCommandResult> Completion { get; set; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            Commands.Add(command);
            return Completion.Task;
        }
        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            throw new NotSupportedException();
    }
}
