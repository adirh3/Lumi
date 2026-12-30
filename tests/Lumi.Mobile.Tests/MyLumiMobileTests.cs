using System.Runtime.ExceptionServices;
using Avalonia.Threading;
using Lumi.Models;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using StrataTheme.Controls;
using Xunit;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Tests;

/// <summary>My Lumi on the phone: its transcript laid out as the PC's bubbles, and a reaction that reaches the PC.</summary>
[Collection("Headless mobile UI")]
public sealed class MyLumiMobileTests
{
    [Fact]
    public void ACompanionTranscriptBecomesBubbles_GroupedWithTicksAndAWakeBetweenThem()
    {
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(new RecordingSink());
        chat.Reset(chatId, "Pixel");

        chat.ApplyTranscript(Companion(chatId, revision: 1,
            Turn("t0", Bubble("a0", RemoteProtocol.ItemKinds.Assistant, "Hey!"),
                Bubble("a0-1", RemoteProtocol.ItemKinds.Assistant, "What's up?", messageId: "a0", reaction: "❤️")),
            Turn("t1", Bubble("u1", RemoteProtocol.ItemKinds.User, "remind me at 9")),
            Turn("t2", Bubble("u2", RemoteProtocol.ItemKinds.User, "to call mom"),
                Bubble("a2", RemoteProtocol.ItemKinds.Assistant, "Done ✅")),
            Turn("t3", new RemoteTranscriptItem
            {
                Id = "w3", Kind = RemoteProtocol.ItemKinds.User, Author = "Lumi Job - Call mom",
                Text = "Background job triggered: Call mom\n\nJob instructions:\nRemind them."
            }, Bubble("a3", RemoteProtocol.ItemKinds.Assistant, "Time to call mom 📞")),
            Turn("t4", Bubble("u4", RemoteProtocol.ItemKinds.User, "thanks"))));

        Assert.True(chat.IsCompanion);
        Assert.Equal("Pixel", chat.CompanionFace?.Name);
        Assert.Equal("Message Pixel", chat.ComposerPlaceholder);

        var items = chat.Turns.SelectMany(static turn => turn.Items).ToList();
        Assert.IsType<CompanionEventItemViewModel>(items[5]);
        Assert.Equal("Call mom", ((CompanionEventItemViewModel)items[5]).Text);
        var bubbles = items.OfType<CompanionBubbleItemViewModel>().ToList();
        Assert.Equal(
            ["Hey!", "What's up?", "remind me at 9", "to call mom", "Done ✅", "Time to call mom 📞", "thanks"],
            bubbles.Select(static bubble => bubble.Text));
        Assert.Equal([false, true, false, true, false, false, false], bubbles.Select(static bubble => bubble.IsContinuation));
        Assert.Equal("❤️", bubbles[1].Reaction);

        // Answered messages are seen; the newest, which nothing has answered and Lumi isn't working on, is sent.
        Assert.Equal(StrataBubbleDelivery.Seen, bubbles[2].Delivery);
        Assert.Equal(StrataBubbleDelivery.Seen, bubbles[3].Delivery);
        Assert.Equal(StrataBubbleDelivery.Sent, bubbles[6].Delivery);
        // Only the newest says how far it got, under it; answered ones say nothing.
        Assert.Null(bubbles[2].Receipt);
        Assert.Equal(Strings.Get("CompanionDelivered"), bubbles[6].Receipt);
        Assert.False(chat.ShowsWorkingIndicator);

        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });
        Assert.Equal(StrataBubbleDelivery.Seen, bubbles[6].Delivery);
        Assert.Equal(Strings.Get("CompanionSeen"), bubbles[6].Receipt);
        // At work on the user's newest message, Lumi is typing back.
        Assert.True(chat.ShowsWorkingIndicator);
        Assert.Equal(Strings.Get("CompanionTyping"), chat.CompanionStatusText);

        // Done without a word (a reaction): the PC says Lumi took it, so it stays seen.
        var thanks = Bubble("u4", RemoteProtocol.ItemKinds.User, "thanks", reaction: "❤️");
        thanks.IsSeen = true;
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId });
        chat.ApplyTranscript(Companion(chatId, revision: 2,
            Turn("t0", Bubble("a0", RemoteProtocol.ItemKinds.Assistant, "Hey!")),
            Turn("t4", thanks)));
        var reacted = chat.Turns.SelectMany(static turn => turn.Items).OfType<CompanionBubbleItemViewModel>().Last();
        Assert.Equal(StrataBubbleDelivery.Seen, reacted.Delivery);
        Assert.Equal(Strings.Get("CompanionSeen"), reacted.Receipt);
        Assert.False(chat.ShowsWorkingIndicator);
    }

    [Fact]
    public void AfterLumiAnswersItLooksBusyNotTyping_AndChatCardsFilesAndPausesShowAsOnThePc()
    {
        var chatId = Guid.NewGuid();
        var worker = Guid.NewGuid();
        var chat = new MobileChatViewModel(new RecordingSink());
        (Guid Id, string Title)? opened = null;
        chat.LinkedChatOpenRequested += (id, title) => opened = (id, title);
        chat.Reset(chatId, "Pixel");
        var morning = DateTimeOffset.Now.AddHours(-3);

        chat.ApplyTranscript(Companion(chatId, revision: 1,
            Turn("t0", Bubble("u0", RemoteProtocol.ItemKinds.User, "chart One Piece episodes", at: morning),
                Bubble("a0", RemoteProtocol.ItemKinds.Assistant, "On it 📊", at: morning),
                new RemoteTranscriptItem
                {
                    Id = "c0", Kind = RemoteProtocol.ItemKinds.Chat, LinkedChatId = worker,
                    Label = "One Piece Episodes per Year", Timestamp = morning
                }),
            Turn("t1", Bubble("u1", RemoteProtocol.ItemKinds.User, "how's it going?"),
                Bubble("a1", RemoteProtocol.ItemKinds.Assistant, "Almost there"),
                new RemoteTranscriptItem
                {
                    Id = "f1", Kind = RemoteProtocol.ItemKinds.File, Timestamp = DateTimeOffset.Now,
                    Attachments = [new RemoteAttachment { FileName = "episodes.png", Extension = ".png", MessageId = Guid.NewGuid() }]
                },
                // A picture it linked, its address holding parentheses as Wikipedia's often do.
                Bubble("a1-1", RemoteProtocol.ItemKinds.Assistant, "![Orion](https://upload.wikimedia.org/Orion_(M42).jpg)",
                    messageId: "a1"))));
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });

        // Lumi answered the newest message and works on: busy, not typing.
        Assert.False(chat.ShowsWorkingIndicator);
        Assert.Equal(Strings.Get("CompanionWorking"), chat.CompanionStatusText);

        var items = chat.Turns.SelectMany(static turn => turn.Items).ToList();
        var card = Assert.IsType<CompanionChatCardItemViewModel>(items[2]);
        Assert.Equal("One Piece Episodes per Year", card.Title);
        card.OpenCommand.Execute(null);
        Assert.Equal((worker, "One Piece Episodes per Year"), opened);

        var file = Assert.IsType<CompanionBubbleItemViewModel>(items[5]);
        Assert.True(file.IsIncoming);
        Assert.True(file.IsMedia);
        Assert.Equal("episodes.png", Assert.Single(file.Attachments).FileName);
        Assert.False(file.CanReact);
        Assert.True(Assert.IsType<CompanionBubbleItemViewModel>(items[^1]).IsMedia);

        // The time sits over the first exchange, and again over one after a pause.
        Assert.True(((CompanionBubbleItemViewModel)items[0]).HasTimeHeader);
        Assert.True(((CompanionBubbleItemViewModel)items[3]).HasTimeHeader);
        Assert.False(((CompanionBubbleItemViewModel)items[4]).HasTimeHeader);
    }

    /// <summary>
    /// The card of a chat Lumi started says how that chat stands, as the PC says with it: a phone showing My Lumi doesn't
    /// follow its list. One that is gone, or on a PC that doesn't say, keeps its name.
    /// </summary>
    [Fact]
    public void AChatCardSaysHowItsChatStands()
    {
        var chat = new MobileChatViewModel(new RecordingSink());
        var chatId = Guid.NewGuid();
        var worker = Guid.NewGuid();
        var revision = 0;
        chat.Reset(chatId, "Pixel");

        var card = Show("Parser", null);
        Assert.Equal((null, "Parser"), (card.LinkedChat, card.FallbackTitle));

        Assert.Same(card, Show("Parser speed-up", ChatListState.Working));
        var standing = card.LinkedChat!;
        Assert.Equal(("Parser speed-up", ChatListState.Working), (standing.Title, standing.ListState));
        Show("Parser speed-up", ChatListState.NeedsYouNow);
        Assert.Same(standing, card.LinkedChat);
        Assert.Equal(ChatListState.NeedsYouNow, standing.ListState);

        Show("Parser", null);
        Assert.Null(card.LinkedChat);

        CompanionChatCardItemViewModel Show(string title, ChatListState? state)
        {
            chat.ApplyTranscript(Companion(chatId, ++revision, Turn("t0", new RemoteTranscriptItem
            {
                Id = "c0", Kind = RemoteProtocol.ItemKinds.Chat, LinkedChatId = worker, Label = title,
                LinkedChatState = state?.ToString(), Timestamp = DateTimeOffset.Now
            })));
            return Assert.IsType<CompanionChatCardItemViewModel>(Assert.Single(Assert.Single(chat.Turns).Items));
        }
    }

    [Fact]
    public void LongPressingABubbleOfLumisOpensTheMenuWithReactions()
    {
        var sink = new RecordingSink();
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Pixel");
        chat.ApplyTranscript(Companion(chatId, revision: 1,
            Turn("t0", Bubble("u0", RemoteProtocol.ItemKinds.User, "hi"), Bubble("a0", RemoteProtocol.ItemKinds.Assistant, "Hey!"))));
        var bubbles = chat.Turns.SelectMany(static turn => turn.Items).OfType<CompanionBubbleItemViewModel>().ToList();

        bubbles[0].OpenActionsCommand!.Execute(null);
        Assert.True(chat.IsMessageMenuOpen);
        Assert.False(chat.CanReactToSelectedMessage);
        Assert.Equal("hi", chat.SelectedMessageText);
        chat.CloseMessageActionsCommand.Execute(null);

        bubbles[1].OpenActionsCommand!.Execute(null);
        Assert.True(chat.CanReactToSelectedMessage);
        chat.ReactToSelectedMessageCommand.Execute("😂");
        Assert.False(chat.IsMessageMenuOpen);
        Assert.Equal("😂", bubbles[1].Reaction);
        Assert.Equal("😂", Assert.Single(sink.Commands).Get("emoji"));
    }

    [Fact]
    public void AReactionOnAnyBubbleOfAReplyHangsFromItsLastBubble_AsThePcShowsIt()
    {
        var sink = new RecordingSink();
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Pixel");
        chat.ApplyTranscript(Companion(chatId, revision: 1,
            Turn("t0", Bubble("a0", RemoteProtocol.ItemKinds.Assistant, "Hey!"),
                Bubble("a0-1", RemoteProtocol.ItemKinds.Assistant, "What's up?", messageId: "a0", reaction: "❤️"))));
        var bubbles = chat.Turns.SelectMany(static turn => turn.Items).OfType<CompanionBubbleItemViewModel>().ToList();

        // The same heart again, from the reply's first bubble, takes back the message's heart.
        bubbles[0].ReactCommand.Execute("❤️");

        Assert.Null(bubbles[0].Reaction);
        Assert.Null(bubbles[1].Reaction);
        Assert.Equal("a0", Assert.Single(sink.Commands).Get("messageId"));
    }

    [Fact]
    public async Task TheUsersBubble_EditsFromItsMenu_AsTheirMessageOnThePc()
    {
        var sink = new RecordingSink { SupportsMessageEditing = true };
        var chatId = Guid.NewGuid();
        var messageId = Guid.NewGuid().ToString("N");
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Pixel");
        chat.ApplyTranscript(Companion(chatId, revision: 1,
            Turn("t0", Bubble(messageId, RemoteProtocol.ItemKinds.User, "is the pharmacy open?"),
                Bubble("a0", RemoteProtocol.ItemKinds.Assistant, "Till 10 👍"))));
        var mine = chat.Turns.SelectMany(static turn => turn.Items).OfType<CompanionBubbleItemViewModel>().First();

        chat.OpenMessageActionsCommand.Execute(mine);
        Assert.True(chat.IsUserMessageSelected);
        Assert.True(chat.CanEditSelectedMessage);
        chat.EditSelectedMessageCommand.Execute(null);
        Assert.Equal("is the pharmacy open?", chat.EditedMessageText);
        chat.EditedMessageText = "is the pharmacy open tonight?";
        await chat.SaveMessageEditCommand.ExecuteAsync(null);

        var command = Assert.Single(sink.Commands);
        Assert.Equal(RemoteProtocol.Actions.EditMessage, command.Action);
        Assert.Equal(messageId, command.Get("messageId"));
        Assert.Equal("is the pharmacy open tonight?", command.Get("message"));
        Assert.False(chat.IsMessageActionsOpen);
    }

    [Fact]
    public void AReactionShowsAtOnceAndTellsThePcWhichMessage()
    {
        var sink = new RecordingSink();
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Pixel");
        chat.ApplyTranscript(Companion(chatId, revision: 1,
            Turn("t0", Bubble("a0", RemoteProtocol.ItemKinds.Assistant, "Hey!"),
                Bubble("a0-1", RemoteProtocol.ItemKinds.Assistant, "What's up?", messageId: "a0"))));
        var last = chat.Turns.SelectMany(static turn => turn.Items).OfType<CompanionBubbleItemViewModel>().Last();

        last.ReactCommand.Execute("👍");

        Assert.Equal("👍", last.Reaction);
        var command = Assert.Single(sink.Commands);
        Assert.Equal(RemoteProtocol.Actions.ReactToMessage, command.Action);
        Assert.Equal(chatId.ToString(), command.Get("chatId"));
        Assert.Equal("a0", command.Get("messageId"));
        Assert.Equal("👍", command.Get("emoji"));
    }

    [Fact]
    public void ABubbleOfLumisTakesNoReactionUntilTheDesktopConfirmsItsChat()
    {
        var sink = new RecordingSink();
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Pixel");
        chat.ApplyTranscript(Companion(chatId, revision: 1,
            Turn("t0", Bubble("a0", RemoteProtocol.ItemKinds.Assistant, "Hey!"))));
        // Shown from a read made before the chat's subscription, which the desktop has not confirmed yet.
        chat.IsConfirmingTranscript = true;
        var bubble = chat.Turns.SelectMany(static turn => turn.Items).OfType<CompanionBubbleItemViewModel>().Single();

        // Its menu offers no reactions, and none goes from the bubble itself either.
        bubble.OpenActionsCommand!.Execute(null);
        Assert.True(chat.IsMessageMenuOpen);
        Assert.False(chat.CanReactToSelectedMessage);
        bubble.ReactCommand.Execute("👍");
        chat.ReactToSelectedMessageCommand.Execute("😂");
        Assert.Null(bubble.Reaction);
        Assert.Empty(sink.Commands);

        // Once the desktop confirms the chat, an open menu offers them again.
        bubble.OpenActionsCommand!.Execute(null);
        var offered = false;
        chat.PropertyChanged += (_, e) => offered |= e.PropertyName == nameof(MobileChatViewModel.CanReactToSelectedMessage);
        chat.IsConfirmingTranscript = false;
        Assert.True(offered);
        Assert.True(chat.CanReactToSelectedMessage);
        chat.ReactToSelectedMessageCommand.Execute("😂");
        Assert.Equal("😂", bubble.Reaction);
        Assert.Equal("😂", Assert.Single(sink.Commands).Get("emoji"));
    }

    [Fact]
    public async Task APictureLumiSharedShowsInItsBubble_FetchedOnceWhileItsRowIsBuiltAgain_OtherFilesStayFiles()
    {
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(async () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "Lumi.Mobile.Tests", Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(folder);
                var sink = new RecordingSink
                {
                    Files = file =>
                    {
                        var path = Path.Combine(folder, $"{Guid.NewGuid():N}-{file.FileName}");
                        File.WriteAllBytes(path, Convert.FromBase64String(
                            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9ZQMcAAAAASUVORK5CYII="));
                        return path;
                    }
                };
                var chatId = Guid.NewGuid();
                var chat = new MobileChatViewModel(sink);
                chat.Reset(chatId, "Pixel");
                var chart = new RemoteAttachment { FileName = "episodes.png", Extension = ".png", MessageId = Guid.NewGuid() };
                var report = new RemoteAttachment { FileName = "report.pdf", Extension = ".pdf", MessageId = Guid.NewGuid() };
                RemoteTranscriptItem Shared(RemoteAttachment file) => new()
                {
                    Id = file.MessageId!.Value.ToString("N"), Kind = RemoteProtocol.ItemKinds.File, Attachments = [file],
                    Timestamp = DateTimeOffset.Now
                };
                CompanionBubbleItemViewModel Showing(RemoteAttachment file) => chat.Turns
                    .SelectMany(static turn => turn.Items).OfType<CompanionBubbleItemViewModel>()
                    .Single(bubble => bubble.Attachments.Any(shown => shown.File == file));

                // The PC numbers the turns of the window it sends; the oldest exchange leaves as new ones come.
                chat.ApplyTranscript(Companion(chatId, revision: 1,
                    Turn("turn-0", Bubble("u0", RemoteProtocol.ItemKinds.User, "hi")),
                    Turn("turn-1", Bubble("u1", RemoteProtocol.ItemKinds.User, "chart it"), Shared(chart), Shared(report))));
                object Shown(RemoteAttachment file) => Assert.Single(Showing(file).DisplayAttachments.Cast<object>());
                for (var frame = 0; frame < 200 && Shown(chart) is not SharedPictureViewModel; frame++)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(10);
                }

                var first = Showing(chart);
                Assert.Equal("episodes.png", Assert.IsType<SharedPictureViewModel>(Shown(chart)).FileName);
                Assert.Equal("report.pdf", Assert.IsType<FileChipViewModel>(Shown(report)).FileName);
                // Only the decoded picture is kept: the download it came from is gone.
                Assert.Empty(Directory.GetFiles(folder));

                // The window moves on, so every row is built again: the picture shows at once, without fetching it again.
                chat.ApplyTranscript(Companion(chatId, revision: 2,
                    Turn("turn-0", Bubble("u1", RemoteProtocol.ItemKinds.User, "chart it"), Shared(chart), Shared(report)),
                    Turn("turn-1", Bubble("u2", RemoteProtocol.ItemKinds.User, "thanks"))));
                var rebuilt = Showing(chart);
                Assert.NotSame(first, rebuilt);
                Assert.Null(first.Picture);
                Assert.IsType<SharedPictureViewModel>(Shown(chart));
                Assert.Equal(["episodes.png"], sink.Downloads);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }
        }, CancellationToken.None);
        failure?.Throw();
    }

    [Fact]
    public void ATurnLumiEndsWithNothingToShowLeavesItOnline()
    {
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(new RecordingSink());
        chat.Reset(chatId, "Pixel");
        var hi = Bubble("u0", RemoteProtocol.ItemKinds.User, "hi");
        hi.IsSeen = true;
        chat.ApplyTranscript(Companion(chatId, revision: 1,
            Turn("t0", hi, Bubble("a0", RemoteProtocol.ItemKinds.Assistant, "Hey!"))));

        // A job, another chat or a note wakes Lumi, and it decides nothing is worth saying.
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });
        Assert.Equal(Strings.Get("CompanionWorking"), chat.CompanionStatusText);
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId });

        Assert.False(chat.IsWorking);
        Assert.Equal(Strings.Get("CompanionOnline"), chat.CompanionStatusText);
    }

    [Fact]
    public void AnOrdinaryChatAfterTheCompanionIsLaidOutAsUsual()
    {
        var chat = new MobileChatViewModel(new RecordingSink());
        var companionId = Guid.NewGuid();
        chat.Reset(companionId, "Pixel");
        chat.ApplyTranscript(Companion(companionId, revision: 1,
            Turn("t0", Bubble("u0", RemoteProtocol.ItemKinds.User, "hi"))));

        var otherId = Guid.NewGuid();
        chat.Reset(otherId, "Work");
        // A chat opened after it (or a new one) shows as usual before its transcript arrives.
        Assert.False(chat.IsCompanion);
        Assert.Null(chat.CompanionFace);
        Assert.Equal(Strings.Get("Chat_Placeholder"), chat.ComposerPlaceholder);
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = otherId, Revision = 2, Status = new RemoteChatStatus { ChatId = otherId },
            Turns = [Turn("t0", Bubble("u0", RemoteProtocol.ItemKinds.User, "hi"))]
        });

        Assert.False(chat.IsCompanion);
        Assert.IsType<UserTurnItemViewModel>(Assert.Single(Assert.Single(chat.Turns).Items));
    }

    [Fact]
    public void AnUpdateAnotherChatSentLumiIsAQuietLine_NotTheUsersBubble()
    {
        var chatId = Guid.NewGuid();
        var worker = Guid.NewGuid();
        var chat = new MobileChatViewModel(new RecordingSink());
        (Guid Id, string Title)? opened = null;
        chat.LinkedChatOpenRequested += (id, title) => opened = (id, title);
        chat.Reset(chatId, "Pixel");
        chat.ApplyTranscript(Companion(chatId, revision: 1,
            Turn("t0", Bubble("u0", RemoteProtocol.ItemKinds.User, "find 3 fun facts about Eilat")),
            Turn("t1", new RemoteTranscriptItem
            {
                Id = "m1", Kind = RemoteProtocol.ItemKinds.User, Text = "Three verified fun facts: …",
                Author = RemoteChatSender.AuthorFor("Eilat Facts"), LinkedChatId = worker, Timestamp = DateTimeOffset.Now
            }, Bubble("a1", RemoteProtocol.ItemKinds.Assistant, "Here they are 😊"))));

        var items = chat.Turns.SelectMany(static turn => turn.Items).ToList();
        var line = Assert.IsType<CompanionEventItemViewModel>(items[1]);
        Assert.True(line.IsChatEvent);
        Assert.True(line.CanOpen);
        Assert.Equal(Strings.Get("CompanionChatUpdate", "Eilat Facts"), line.Text);
        line.OpenCommand.Execute(null);
        Assert.Equal((worker, "Eilat Facts"), opened);
        Assert.Equal(
            ["find 3 fun facts about Eilat", "Here they are 😊"],
            items.OfType<CompanionBubbleItemViewModel>().Select(static bubble => bubble.Text));
    }

    /// <summary>A line says what woke Lumi and opens it, as on the desktop: the chat that finished, else the job.</summary>
    [Fact]
    public void WhatWokeLumiOpensFromItsLine()
    {
        var chatId = Guid.NewGuid();
        var docs = Guid.NewGuid();
        var chat = new MobileChatViewModel(new RecordingSink());
        var opened = new List<string>();
        chat.LinkedChatOpenRequested += (id, title) => opened.Add($"{id == docs} {title}");
        chat.JobRequested += (name, id) =>
        {
            Assert.Null(id);
            opened.Add(name);
        };
        chat.Reset(chatId, "Pixel");
        RemoteTranscriptItem Wake(string id, string job, string trigger) => new()
        {
            Id = id, Kind = RemoteProtocol.ItemKinds.User, Author = $"Lumi Job - {job}", Timestamp = DateTimeOffset.Now,
            Text = $"Background job triggered: {job}\n\nJob instructions:\nTell me.\n\nTrigger context:\n{trigger}\n\nRespond as Lumi"
        };
        chat.ApplyTranscript(Companion(chatId, revision: 1,
            Turn("t0", Wake("w0", "Follow docs", $"Chat event 'idle' occurred in source chat \"Docs\" ({docs}) at 2026-12-01 10:00:00 +00:00.")),
            Turn("t1", Wake("w1", "Stretch", "Scheduled background job run at 2026-12-01 11:00:00 +00:00."))));

        var lines = chat.Turns.SelectMany(static turn => turn.Items).Cast<CompanionEventItemViewModel>().ToList();
        Assert.Equal([("“Docs” finished", true), ("Stretch", false)], lines.Select(static line => (line.Text, line.IsChatEvent)));
        foreach (var line in lines)
            line.OpenCommand.Execute(null);
        Assert.Equal(["True Docs", "Stretch"], opened);
    }

    [Fact]
    public void TappingLumisHeaderOpensItsCard_SayingHowItTalks_WhileAnyOtherChatsOpensItsSettings()
    {
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(new RecordingSink());
        chat.Reset(chatId, "Pixel");
        var transcript = Companion(chatId, revision: 1, Turn("t0", Bubble("a0", RemoteProtocol.ItemKinds.Assistant, "Hey!")));
        transcript.Companion!.Personality = "crisp";
        chat.ApplyTranscript(transcript);

        chat.OpenChatDetailsCommand.Execute(null);
        Assert.True(chat.IsCompanionCardOpen);
        Assert.False(chat.IsRunSettingsSheetOpen);
        Assert.True(chat.HasOpenSheet);
        Assert.Equal(Strings.Get("MyLumi_PersonalityCrisp"), chat.CompanionMannerTitle);
        Assert.Equal(Strings.Get("MyLumi_PersonalityCrispDesc"), chat.CompanionMannerDescription);

        // Back closes it, as any sheet.
        Assert.True(chat.DismissTopmostSheet());
        Assert.False(chat.IsCompanionCardOpen);

        // It never follows the user into another chat, whose header opens that chat's settings.
        chat.OpenChatDetailsCommand.Execute(null);
        chat.Reset(Guid.NewGuid(), "Work");
        Assert.False(chat.IsCompanionCardOpen);
        chat.OpenChatDetailsCommand.Execute(null);
        Assert.True(chat.IsRunSettingsSheetOpen);
        Assert.False(chat.IsCompanionCardOpen);
    }

    private static RemoteTranscript Companion(Guid chatId, long revision, params RemoteTranscriptTurn[] turns) => new()
    {
        ChatId = chatId,
        Revision = revision,
        IsCompanion = true,
        Companion = new RemoteCompanionProfile { Name = "Pixel", Glyph = "🦊", ColorId = "sunset" },
        Status = new RemoteChatStatus { ChatId = chatId },
        Turns = [.. turns]
    };

    private static RemoteTranscriptTurn Turn(string id, params RemoteTranscriptItem[] items) => new() { Id = id, Items = [.. items] };

    private static RemoteTranscriptItem Bubble(string id, string kind, string text, string? messageId = null,
        string? reaction = null, DateTimeOffset? at = null) => new()
    {
        Id = id,
        Kind = kind,
        Text = text,
        MessageId = messageId ?? id,
        Reaction = reaction,
        IsProgress = kind == RemoteProtocol.ItemKinds.Assistant ? false : null,
        Timestamp = at ?? DateTimeOffset.Now
    };

    private sealed class RecordingSink : IRemoteCommandSink, IRemoteFilePreviewSink
    {
        public List<RemoteCommand> Commands { get; } = [];

        public bool SupportsMessageEditing { get; init; }

        /// <summary>Serves a file Lumi shared, as the PC would, into a local path; null when it has none.</summary>
        public Func<RemoteAttachment, string?>? Files { get; init; }

        public List<string> Downloads { get; } = [];

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            Commands.Add(command);
            return Task.FromResult(new RemoteCommandResult { Ok = true });
        }

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = false });

        public Task<ProducedFileDownload> DownloadPreviewFileAsync(Guid chatId, RemoteAttachment file, CancellationToken cancellationToken)
        {
            Downloads.Add(file.FileName);
            return Task.FromResult(new ProducedFileDownload(Files?.Invoke(file), null));
        }
    }
}
