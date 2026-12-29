using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.MyLumi;
using Lumi.Services.Remote;
using Lumi.ViewModels;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// My Lumi, the companion you text: how its words become bubbles, what its prompt tells it, how its chat is laid
/// out on the PC and how the phone receives it.
/// </summary>
// Some tests build transcripts on the shared headless UI thread.
[Collection("Headless UI")]
public sealed class MyLumiTests
{
    [Fact]
    public void AReplysWordsAreOneBubble_OnlyABlockOrAPictureIsAMessageOfItsOwn()
    {
        // However many paragraphs its words run to, a reply is one message: a second one is Lumi's choice (send_message).
        Assert.Equal(["a\n\nb\n\nc\n\nd\n\ne"], CompanionText.SplitIntoBubbles("a\n\nb\n\nc\n\nd\n\ne"));
        Assert.Equal(["On it 👀\n\nFound it."], CompanionText.SplitIntoBubbles("On it 👀\n  \n\nFound it.\n"));
        // A list keeps its numbering and the indentation that nests a line under its item.
        const string list = "Two picks:\n\n1. Pasta\n\n   15 minutes\n\n2. Shakshuka";
        Assert.Equal([list], CompanionText.SplitIntoBubbles(list));

        // A block (a chart, a card, code) and a picture on a line of its own arrive as messages of their own.
        Assert.Equal(
            ["Here's the trend 👇", "```chart\n{\"type\":\"bar\"}\n```", "2014 was the peak."],
            CompanionText.SplitIntoBubbles("Here's the trend 👇\n\n```chart\n{\"type\":\"bar\"}\n```\n\n2014 was the peak."));
        var picture = CompanionText.ImageMarkdown(@"C:\charts\one piece.png");
        Assert.Equal(["Here it is:", picture, "Peak was 2014.\n\nWant the numbers?"],
            CompanionText.SplitIntoBubbles($"Here it is:\n\n{picture}\n\nPeak was 2014.\n\nWant the numbers?"));
        // As Strata's markdown shows it, a picture's address may hold parentheses (Wikipedia's often do).
        const string nebula = "![Orion](https://upload.wikimedia.org/Orion_(M42).jpg)";
        Assert.Equal(["The Orion Nebula 🌌", nebula], CompanionText.SplitIntoBubbles($"The Orion Nebula 🌌\n\n{nebula}"));
        Assert.True(CompanionText.IsMediaPart(nebula));
        // A picture on a line of its own stands apart without blank lines around it too.
        Assert.Equal(["Here it is:", nebula, "What do you think?"],
            CompanionText.SplitIntoBubbles($"Here it is:\n{nebula}\nWhat do you think?"));
        // A block left open runs to the end.
        Assert.Equal(["Run:", "```\ndotnet build"], CompanionText.SplitIntoBubbles("Run:\n```\ndotnet build"));

        Assert.True(CompanionText.IsMediaPart("```chart\n{}\n```"));
        Assert.True(CompanionText.IsMediaPart(picture));
        Assert.False(CompanionText.IsMediaPart("Found it."));

        Assert.Empty(CompanionText.SplitIntoBubbles("NO_REPLY"));
        Assert.Empty(CompanionText.SplitIntoBubbles("  `NO_REPLY`. "));
        Assert.Equal(["Found it 🎉"], CompanionText.SplitIntoBubbles("Found it 🎉\n\nNO_REPLY"));
    }

    [Fact]
    public void OnlyWhatTheUserSaysAndWhatLumiTellsThemShows()
    {
        Assert.Equal("hi", CompanionText.ShownText(new ChatMessage { Role = "user", Content = "hi" }));
        Assert.Null(CompanionText.ShownText(new ChatMessage { Role = "user", Author = CompanionText.EventAuthor, Content = "cue" }));
        Assert.Null(CompanionText.ShownText(new ChatMessage
        {
            Role = "user", Author = "Lumi Job - Remind me", Content = "Background job triggered: Remind me\n\nJob instructions:\nx"
        }));
        Assert.Null(CompanionText.ShownText(new ChatMessage { Role = "assistant", Content = "checking files", IsProgress = true }));
        Assert.Null(CompanionText.ShownText(new ChatMessage { Role = "assistant", Content = "NO_REPLY" }));
        Assert.Equal("Done ✅", CompanionText.ShownText(new ChatMessage { Role = "assistant", Content = "Done ✅", IsProgress = false }));
        Assert.Equal("on it 👀", CompanionText.ShownText(new ChatMessage
        {
            Role = "tool", ToolName = CompanionText.SendMessageTool, Content = """{"message":"on it 👀"}"""
        }));
        Assert.Null(CompanionText.ShownText(new ChatMessage { Role = "tool", ToolName = "powershell", Content = "{}" }));
    }

    [Fact]
    public void TheCompanionsPromptKeepsVisualBlocksButNotThePushOrTheWidgets_AndClosesWithItsOwnSection()
    {
        var settings = new UserSettings { Language = "en", UserName = "Adir" };
        settings.MyLumi.Name = "Pixel";
        settings.MyLumi.Personality = MyLumiSettings.PersonalityPlayful;

        var normal = SystemPromptBuilder.Build(settings, agent: null, project: null, allSkills: [], activeSkills: [],
            memories: [], platform: SystemPromptBuilder.PromptPlatform.Windows);
        var companion = SystemPromptBuilder.Build(settings, agent: null, project: null, allSkills: [], activeSkills: [],
            memories: [], platform: SystemPromptBuilder.PromptPlatform.Windows, isCompanion: true);

        Assert.Contains("### Visualization block adoption", normal);
        // What it leaves out is found by its heading in the shared prompt: a renamed heading fails here rather than
        // quietly putting the rich guidance back in its prompt.
        foreach (var anchor in new[]
                 {
                     "## Writing Style", "### Visualization guidelines", "## Link Deliverables",
                     "4. When the research turns up several real options",
                 })
        {
            Assert.Contains(anchor, normal);
            Assert.DoesNotContain(anchor, companion);
        }
        // It knows the blocks' formats and sends numbers as a chart, never a picture of one, but nothing pushes
        // it to put a block in every answer.
        Assert.Contains("```chart", companion);
        Assert.Contains("never as a picture of a chart", companion);
        Assert.Contains("## File Deliverables", companion);
        Assert.DoesNotContain("### Visualization block adoption", companion);
        Assert.DoesNotContain("```explorer", companion);
        Assert.DoesNotContain("```form", companion);
        Assert.DoesNotContain("## Link Deliverables", companion);
        Assert.DoesNotContain("My Lumi: you are", normal);
        Assert.Contains("you are Pixel, Adir's own Lumi", companion);
        Assert.Contains("playful", companion);
        Assert.Contains(CompanionText.SendMessageTool, companion);
        Assert.Contains(CompanionText.SilenceMarker, companion);
        Assert.Contains(MyLumiPrompt.DigestStart, companion);
        Assert.Contains("manage_jobs", companion);
        // Its own section closes the prompt, after everything it overrides.
        Assert.True(companion.LastIndexOf("--- My Lumi:", StringComparison.Ordinal)
                    > companion.LastIndexOf("## Memory", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhatTheUserTellsMyLumi_ReachesTheMemoryAgent_WhileAutomaticMemoriesAreOn()
    {
        // The memory agent that runs after each reply covers My Lumi as it does any chat: texting back, the companion
        // never stopped to save what it heard. A turn with nothing lasting in it is screened out without a model call,
        // and either way the agent records the turn it looked at.
        var chat = new Chat { Title = "Pixel", IsCompanion = true };
        var thanks = Message("user", "thanks!");
        var reply = Message("assistant", "Anytime 😊");
        chat.Messages.Add(thanks);
        chat.Messages.Add(reply);
        var data = new AppData { Chats = [chat] };
        var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
        var agent = Field<MemoryAgentService>(viewModel, "_memoryAgentService");
        string? Looked()
        {
            lock (Field<object>(agent, "_checkpointSync"))
                return Field<Dictionary<Guid, string>>(agent, "_lastCheckpointByChat").GetValueOrDefault(chat.Id);
        }
        void AfterReply() => typeof(ChatViewModel)
            .GetMethod("QueueAutonomousMemoryCheckpoint", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(viewModel, [chat]);
        async Task WaitUntilLookedAt(string turn)
        {
            for (var waited = 0; Looked() != turn && waited < 2000; waited += 20)
                await Task.Delay(20);
            Assert.Equal(turn, Looked());
        }

        // Turned off, nothing reaches it, in My Lumi as in any chat.
        data.Settings.EnableMemoryAutoSave = false;
        AfterReply();
        await Task.Delay(100);
        Assert.Null(Looked());

        data.Settings.EnableMemoryAutoSave = true;
        AfterReply();
        await WaitUntilLookedAt($"{thanks.Id:N}:{reply.Id:N}");

        // A turn the user never started (a job's wake) has nothing of theirs to remember.
        chat.Messages.Add(Message("user", "Background job triggered: Call mom\n\nJob instructions:\nRemind them.",
            author: "Lumi Job - Call mom"));
        chat.Messages.Add(Message("assistant", "Time to call mom 📞"));
        AfterReply();
        await Task.Delay(100);
        Assert.Equal($"{thanks.Id:N}:{reply.Id:N}", Looked());

        // It reads what the user and Lumi said to each other, never a cue the user didn't write, and news Lumi answered
        // with a reaction alone counts as a turn of its own.
        chat.Messages.Insert(0, Message("user", "Adir just turned on My Lumi.", author: CompanionText.EventAuthor));
        var news = Message("user", "I got married! Maya is my wife now");
        var silence = Message("assistant", CompanionText.SilenceMarker);
        chat.Messages.Add(news);
        chat.Messages.Add(silence);
        var checkpoint = Assert.IsType<MemoryAgentCheckpoint>(typeof(ChatViewModel)
            .GetMethod("CreateMemoryCheckpoint", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(viewModel, [chat]));
        Assert.Equal($"{news.Id:N}:{silence.Id:N}", checkpoint.InteractionSignature);
        Assert.Equal(news.Content, checkpoint.UserMessage);
        Assert.Equal("(no reply)", checkpoint.AssistantMessage);
        Assert.Equal(
            ["thanks!", "Anytime 😊", "Time to call mom 📞", news.Content],
            checkpoint.RecentConversation.Select(static item => item.Content));

        // A note that steers in mid-turn (an earlier message edited while Lumi replies) doesn't hide what the user
        // wrote to start the turn.
        var tea = Message("user", "my favorite tea is jasmine");
        chat.Messages.Add(tea);
        chat.Messages.Add(Message("user", MyLumiPrompt.BuildEditNote("thanks!", "thanks a lot!"), author: CompanionText.EventAuthor));
        chat.Messages.Add(Message("assistant", "Jasmine, lovely 🍵"));
        checkpoint = Assert.IsType<MemoryAgentCheckpoint>(typeof(ChatViewModel)
            .GetMethod("CreateMemoryCheckpoint", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(viewModel, [chat]));
        Assert.Equal(tea.Content, checkpoint.UserMessage);
        Assert.Equal("Jasmine, lovely 🍵", checkpoint.AssistantMessage);
    }

    [Fact]
    public void TheNoteOnWhatsBeenHappeningListsChatsAndHowTheyStand()
    {
        var since = DateTimeOffset.Now.AddHours(-2);
        Assert.Equal("", MyLumiPrompt.BuildActivityDigest([], brief: null, since));

        var worker = Guid.NewGuid();
        var note = MyLumiPrompt.BuildActivityDigest(
            [
                new MyLumiPrompt.DigestChat(worker, "One Piece Episodes per Year", "Anime", "working now", StartedByCompanion: true),
                new MyLumiPrompt.DigestChat(Guid.NewGuid(), "Weekend in Eilat", null, "waiting for the user's answer", StartedByCompanion: false),
            ],
            new ContextBrief { Content = "Adir is planning a trip.", UpdatedAt = DateTimeOffset.Now },
            since);

        Assert.StartsWith(MyLumiPrompt.DigestStart, note);
        Assert.Contains("\"One Piece Episodes per Year\" (Anime) · working now · you started it · id " + worker.ToString("N")[..8], note);
        Assert.Contains("\"Weekend in Eilat\" · waiting for the user's answer · id", note);
        Assert.Contains("Adir is planning a trip.", note);
        Assert.Contains(MyLumiPrompt.DigestEnd, note);

        Assert.Equal("working now", MyLumiPrompt.DescribeChatState(new Chat { IsRunning = true }));
        Assert.Equal("waiting for the user's answer", MyLumiPrompt.DescribeChatState(new Chat { IsAwaitingInput = true }));
    }

    [Fact]
    public void TheTypingBubbleShowsOnceLumiHasSeenTheMessage_StaysThroughItsWork_AndWaitsForWordsAfterABubble()
    {
        Loc.Load("en");
        var builder = CompanionBuilder();
        builder.FollowsLiveTail = true;
        var turns = builder.Rebuild([]);
        var question = Vm("user", "check the weather in Eilat?");
        builder.ProcessMessageToTranscript(question);
        builder.ShowTypingIndicator(null);
        var typing = turns.SelectMany(static turn => turn.Items).OfType<TypingIndicatorItem>().Single();
        var sent = turns.SelectMany(static turn => turn.Items).OfType<CompanionBubbleItem>().Single();

        // Delivered, not seen yet: Lumi isn't typing.
        Assert.False(typing.IsItemVisible);
        Assert.Equal(Loc.MyLumi_ReceiptDelivered, sent.Receipt);

        // The turn's first step (stating its intent) means Lumi has it; that step is no work worth "checking".
        builder.ProcessMessageToTranscript(Vm("tool", "{}", toolName: "report_intent", status: "InProgress"));
        Assert.True(typing.IsItemVisible);
        Assert.Equal(Loc.MyLumi_ReceiptSeen, sent.Receipt);
        Assert.False(builder.HasRunningCompanionWork);

        // Real work keeps the dots: Lumi is still working on its answer.
        builder.ProcessMessageToTranscript(Vm("tool", "{}", toolName: "web_search", status: "InProgress"));
        Assert.True(builder.HasRunningCompanionWork);
        Assert.True(typing.IsItemVisible);

        // A message sent while it works answers the user: the dots and the receipt go.
        builder.ProcessMessageToTranscript(Vm("tool", """{"message":"checking 👀"}""", toolName: CompanionText.SendMessageTool));
        Assert.False(typing.IsItemVisible);
        Assert.Null(sent.Receipt);

        // Then only words that are more than the start of a silence bring them back.
        var reply = new ChatMessageViewModel(new ChatMessage { Role = "assistant", Content = "", IsStreaming = true, Timestamp = DateTimeOffset.Now });
        builder.ProcessMessageToTranscript(reply);
        reply.Content = "NO_";
        Assert.False(typing.IsItemVisible);
        reply.Content = "Sunny, 24°";
        Assert.True(typing.IsItemVisible);
    }

    [Fact]
    public void LumisHelloShowsItTypingFromTheStart_InTheNameAndMannerChosenForIt()
    {
        Loc.Load("en");
        var builder = CompanionBuilder();
        builder.FollowsLiveTail = true;
        var turns = builder.Rebuild([]);
        builder.ProcessMessageToTranscript(Vm("user", "say hi", author: CompanionText.EventAuthor));
        builder.ShowTypingIndicator(null);
        var typing = turns.SelectMany(static turn => turn.Items).OfType<TypingIndicatorItem>().Single();

        // A cue alone isn't Lumi typing (it may answer an edit with silence), but its hello is, before any word streams.
        Assert.False(typing.IsItemVisible);
        builder.ExpectCompanionReply();
        Assert.True(typing.IsItemVisible);
        builder.ProcessMessageToTranscript(Vm("assistant", "Hi, I'm Nova. What do you need?"));
        Assert.False(typing.IsItemVisible);

        // Its hello goes by the name and manner just chosen, sounding like the hello the user chose the manner from,
        // never a fixed tone.
        var settings = new MyLumiSettings { Name = "Nova", Personality = MyLumiSettings.PersonalityCrisp };
        var cue = MyLumiPrompt.BuildGreetingCue(settings, "Adir");
        Assert.Contains("meeting you, Nova,", cue);
        Assert.Contains("crisp", cue);
        Assert.Contains("\"Hi, I'm Nova. Send me what you need.\"", cue);
        Assert.DoesNotContain("warm", cue, StringComparison.OrdinalIgnoreCase);

        // Someone who never gave their name is "the user" to it, not the general prompt's "there".
        var nameless = SystemPromptBuilder.Build(new UserSettings { Language = "en" }, agent: null, project: null, allSkills: [],
            activeSkills: [], memories: [], platform: SystemPromptBuilder.PromptPlatform.Windows, isCompanion: true);
        Assert.Contains("you are Lumi, the user's own Lumi", nameless);
        Assert.DoesNotContain("there's own", nameless);

        // The setup's preview hello follows the name as it is typed.
        var draft = new MyLumiProfile();
        var changed = new List<string?>();
        draft.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        draft.Name = "Nova";
        Assert.Contains(nameof(MyLumiProfile.Sample), changed);
        Assert.Contains("Nova", draft.Sample);
    }

    [Fact]
    public void BeforeLumiSaysAnything_ItsRowInvitesAHello_AndSaysItIsTypingWhileItWorksOnOne()
    {
        Loc.Load("en");
        var store = new DataStore(new AppData());
        var chat = new Chat { Id = Guid.NewGuid(), IsCompanion = true, Title = "Nova" };
        store.Data.Chats.Add(chat);
        store.Data.Settings.MyLumi.Enabled = true;
        store.Data.Settings.MyLumi.ChatId = chat.Id;
        var myLumi = new MyLumiViewModel(store, _ => Task.FromResult(true), () => null!, _ => { }, () => { }, () => { }, () => { });
        try
        {
            var changed = new List<string?>();
            myLumi.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            Assert.Equal(Loc.MyLumi_RowEmpty, myLumi.PreviewText);

            chat.IsRunning = true;
            Assert.Contains(nameof(MyLumiViewModel.PreviewText), changed);
            Assert.Equal(Loc.MyLumi_StatusTyping, myLumi.PreviewText);
        }
        finally
        {
            myLumi.Dispose();
        }
    }

    [Fact]
    public void TheTimeShowsOverAnExchangeAfterAPause_AlsoWhenItIsBuiltOnItsOwn()
    {
        Loc.Load("en");
        var now = DateTimeOffset.Now;
        var morning = Vm("user", "morning", at: now.AddHours(-3));
        var hello = Vm("assistant", "Morning! ☀️", at: now.AddHours(-3));
        var back = Vm("user", "back", at: now.AddMinutes(-20));
        var again = Vm("user", "and again", at: now.AddMinutes(-5));

        var bubbles = CompanionBuilder().Rebuild([morning, hello, back, again])
            .SelectMany(static turn => turn.Items).OfType<CompanionBubbleItem>().ToList();
        Assert.Equal([true, false, true, false], bubbles.Select(static bubble => bubble.HasTimeHeader));

        // An older exchange built on its own continues from the exchange before it.
        var seeded = CompanionBuilder().Rebuild(
                [Vm("user", "and again", at: again.Message.Timestamp)],
                forkOrigin: null,
                seed: new TranscriptSeed(2, [], new Dictionary<string, int>()) { PreviousExchangeAt = back.Message.Timestamp })
            .SelectMany(static turn => turn.Items).OfType<CompanionBubbleItem>().Single();
        Assert.False(seeded.HasTimeHeader);
    }

    [Fact]
    public void AChatLumiStartedIsALiveCard_AndWhatItSharesArrivesAsMedia()
    {
        var store = new DataStore(new AppData());
        var worker = new Chat { Id = Guid.NewGuid(), Title = "One Piece Episodes per Year" };
        store.Data.Chats.Add(worker);
        var create = Message("tool", """{"action":"create"}""", toolName: "manage_chats");
        create.LinkedChatId = worker.Id;
        create.LinkedChatTitle = worker.Title;
        var stampedLater = Message("tool", """{"action":"send"}""", toolName: "manage_chats");
        stampedLater.ToolStatus = "InProgress";
        var chart = SharedFile("episodes.png");
        var report = SharedFile("episodes.pdf");

        var builder = CompanionBuilder(store);
        var turns = builder.Rebuild([Vm("user", "chart One Piece episodes"), new(create), new(chart), new(report)]);
        var later = new ChatMessageViewModel(stampedLater);
        builder.ProcessMessageToTranscript(later);
        stampedLater.LinkedChatId = worker.Id;
        later.NotifyLinkedChatChanged();

        var items = turns.SelectMany(static turn => turn.Items).ToList();
        var cards = items.OfType<CompanionChatCardItem>().ToList();
        Assert.Equal(2, cards.Count);
        Assert.All(cards, card => Assert.Same(worker, card.LinkedChat));

        var shared = items.OfType<CompanionBubbleItem>().Where(static bubble => bubble.IsIncoming).ToList();
        Assert.Equal(2, shared.Count);
        Assert.Equal(CompanionText.ImageMarkdown(Path.Combine(TestProfile.Root, "episodes.png")), shared[0].Text);
        Assert.True(shared[0].IsMedia);
        Assert.False(shared[1].HasText);
        Assert.Single(shared[1].Attachments);
        Assert.True(shared[1].IsMedia);
    }

    [Fact]
    public void TheCompanionsChatIsBubbles_ItsWorkAndCuesStayOut()
    {
        var builder = CompanionBuilder();
        var cue = Vm("user", "say hi", author: CompanionText.EventAuthor);
        var greeting = Vm("assistant", "Hey! 😊\n\nWhat's up?");
        var question = Vm("user", "check the weather?");
        var working = Vm("assistant", "Let me search.", isProgress: true);
        var interim = Vm("tool", """{"message":"checking 👀"}""", toolName: CompanionText.SendMessageTool);
        var search = Vm("tool", "{}", toolName: "web_search");
        var answer = Vm("assistant", "Sunny, 24°.");
        var thanks = Vm("user", "thanks");
        var react = Vm("tool", """{"emoji":"🙏"}""", toolName: CompanionText.ReactTool);
        var silence = Vm("assistant", "NO_REPLY");

        var turns = builder.Rebuild([cue, greeting, question, working, interim, search, answer, thanks, react, silence]);

        var bubbles = turns.SelectMany(static turn => turn.Items).OfType<CompanionBubbleItem>().ToList();
        Assert.Equal(
            ["Hey! 😊\n\nWhat's up?", "check the weather?", "checking 👀", "Sunny, 24°.", "thanks"],
            bubbles.Select(static bubble => bubble.Text));
        Assert.Equal([false, true, false, false, true], bubbles.Select(static bubble => bubble.IsOutgoing));
        // A bubble that follows its own side's last tucks in: the message Lumi sent while it worked, then its answer.
        Assert.Equal([false, false, false, true, false], bubbles.Select(static bubble => bubble.IsContinuation));
        Assert.All(bubbles.Where(static bubble => bubble.IsOutgoing),
            bubble => Assert.Equal(StrataBubbleDelivery.Seen, bubble.Delivery));
        Assert.Empty(turns.SelectMany(static turn => turn.Items).OfType<ToolGroupItem>());
        Assert.Empty(turns.SelectMany(static turn => turn.Items).OfType<AssistantMessageItem>());
    }

    [Fact]
    public async Task ThePhoneReceivesTheCompanionAsBubbles_WithReactionsEditsAndQuotes()
    {
        Loc.Load("en");
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Pixel", IsCompanion = true };
        var greeting = Message("assistant", "Hey!\n\nWhat's up?");
        greeting.Reaction = "❤️";
        var question = Message("user", "what's 19*23?");
        question.EditedAt = DateTimeOffset.Now;
        question.ReplyTo = new MessageReply { MessageId = greeting.Id, Author = "Pixel", Quote = "What's up?" };
        var answer = Message("assistant", "437 👇\n\n```chart\n{\"type\":\"bar\"}\n```");
        answer.Reaction = "🤯";
        var messages = new List<ChatMessage>
        {
            Message("user", "say hi", author: CompanionText.EventAuthor),
            greeting,
            question,
            Message("reasoning", "multiply"),
            Message("assistant", "Working it out", isProgress: true),
            Message("tool", """{"message":"one sec"}""", toolName: CompanionText.SendMessageTool),
            Message("tool", "{}", toolName: "powershell"),
            answer,
        };

        // The profile is the app's, which views bind to: it changes on the UI thread.
        RemoteTranscript transcript = null!;
        using (var session = HeadlessTestSession.Start())
        {
            await session.Dispatch(() =>
            {
                MyLumiProfile.Current.Load(new MyLumiSettings { Name = "Pixel", Personality = MyLumiSettings.PersonalityCrisp });
                try
                {
                    transcript = RemoteProjector.BuildTranscript(chat, messages, new RemoteChatStatus { ChatId = chat.Id },
                        showReasoning: true, showToolCalls: true, revision: 1, compact: true);
                }
                finally
                {
                    MyLumiProfile.Current.Load(new MyLumiSettings());
                }
            }, CancellationToken.None);
        }

        Assert.True(transcript.IsCompanion);
        // Who it is, for the phone's header and card: its name, its face and how it talks.
        Assert.Equal("Pixel", transcript.Companion?.Name);
        Assert.Equal(MyLumiSettings.PersonalityCrisp, transcript.Companion?.Personality);
        var items = transcript.Turns.SelectMany(static turn => turn.Items).ToList();
        Assert.Equal(
            ["Hey!\n\nWhat's up?", "what's 19*23?", "one sec", "437 👇", "```chart\n{\"type\":\"bar\"}\n```"],
            items.Select(static item => item.Text));
        Assert.All(items, item => Assert.Contains(item.Kind, new[] { RemoteProtocol.ItemKinds.User, RemoteProtocol.ItemKinds.Assistant }));
        Assert.Equal("❤️", items[0].Reaction);

        // A reply's words and its chart share its message; its reaction hangs from the last of them.
        Assert.Equal(answer.Id.ToString("N"), items[3].MessageId);
        Assert.Equal(items[3].MessageId, items[4].MessageId);
        Assert.NotEqual(items[3].Id, items[4].Id);
        Assert.Null(items[3].Reaction);
        Assert.Equal("🤯", items[4].Reaction);

        var user = items[1];
        Assert.True(user.IsEdited);
        Assert.Equal("Pixel", user.QuoteAuthor);
        Assert.Equal("What's up?", user.QuoteText);
        // Lumi worked after it, so the phone shows it seen even once that work is done.
        Assert.True(user.IsSeen);
    }

    [Fact]
    public void AnUpdateAnotherChatSentLumiIsAQuietLine_NeverTheUsersWords()
    {
        Loc.Load("en");
        var update = Message("user", "Three verified fun facts about Eilat: …",
            author: RemoteChatSender.AuthorFor("Three Fun Facts About Eilat"));
        Assert.Equal("Three Fun Facts About Eilat", RemoteChatSender.TitleOf(update.Author));
        Assert.Equal("", RemoteChatSender.TitleOf(RemoteChatSender.AuthorFor(null)));
        Assert.Null(RemoteChatSender.TitleOf("You"));
        Assert.Null(CompanionText.ShownText(update));

        var turns = CompanionBuilder().Rebuild([
            Vm("user", "find 3 fun facts about Eilat"), Vm("assistant", "On it!"),
            new ChatMessageViewModel(update), Vm("assistant", "Here they are 😊")]);

        var items = turns.SelectMany(static turn => turn.Items).ToList();
        Assert.Equal("Update from “Three Fun Facts About Eilat”", Assert.Single(items.OfType<CompanionEventItem>()).Text);
        Assert.Equal(
            ["find 3 fun facts about Eilat", "On it!", "Here they are 😊"],
            items.OfType<CompanionBubbleItem>().Select(static bubble => bubble.Text));
    }

    [Fact]
    public async Task ChatUpdates_GroupAcrossTurnsAndShowTheAnswerOnDesktopAndPhone()
    {
        Loc.Load("en");
        var chat = new Chat { IsCompanion = true };
        var source = new Chat { Title = "Dinner" };
        var store = new DataStore(new AppData { Chats = [chat, source] });
        ChatMessage Update(string text, string outcome)
        {
            var message = Message("user", text, RemoteChatSender.AuthorFor(source.Title));
            message.SenderChatId = source.Id;
            message.Activity = new() { Kind = "chat_update", GroupKey = chat.Id, Outcome = outcome };
            return message;
        }
        var first = Update("Found a table", JobRunOutcomes.Quiet);
        var second = Update("Outside at 7", JobRunOutcomes.Notified);
        var third = Update("Also available at 8", JobRunOutcomes.Quiet);
        chat.Messages.AddRange([first, Message("assistant", "NO_REPLY"), second,
            Message("tool", """{"message":"Checking the menu"}""", toolName: "send_message"),
            Message("assistant", "Dinner at seven works."), third, Message("assistant", "NO_REPLY")]);
        var rows = ChatRunVisibility.Rows(ChatRunVisibility.Entries(chat.Messages));
        var builder = CompanionBuilder(store);
        builder.JobRunRows = () => rows;
        var desktop = builder.Rebuild(chat.Messages.Select(message => new ChatMessageViewModel(message))).SelectMany(turn => turn.Items).ToList();
        Assert.Equal(["2 chat updates", "1 chat update"], desktop.OfType<ChatActivityItem>().Select(item => item.Label));
        Assert.Equal(["Checking the menu", "Dinner at seven works."], desktop.OfType<CompanionBubbleItem>().Select(item => item.Text));
        Assert.Empty(desktop.OfType<CompanionEventItem>());

        var window = RemoteProjector.SelectCompanionTranscriptWindow(chat.Messages, null, 4, jobRunRows: rows);
        var phone = RemoteProjector.BuildTranscript(chat, window, new RemoteChatStatus(), true, true, 1, jobRunRows: rows);
        var items = phone.Turns.SelectMany(turn => turn.Items).ToArray();
        Assert.Equal(["2 chat updates", "Checking the menu", "Dinner at seven works.", "1 chat update"],
            items.Select(item => item.Label ?? item.Text));
        var details = await RemoteProjector.BuildGroupedActivityAsync(store, chat.Id, items[0].ActivityId!);
        Assert.Equal(["Dinner: Found a table", "Dinner: Outside at 7"], details!.Tools!.Select(tool => tool.DisplayName));
        var card = await RemoteProjector.BuildGroupedActivityAsync(store, chat.Id, items[0].ActivityId!, cards: true);
        Assert.Equal(["Found a table", "Outside at 7"], card!.Steps!.Select(step => step.Result));

        var latest = RemoteProjector.SelectCompanionTranscriptWindow(chat.Messages, null, 1, jobRunRows: rows);
        Assert.Equal(third.Id, Assert.Single(latest.Messages).Id);
        Assert.Equal(5, latest.StartMessageIndex);
        var earlier = RemoteProjector.SelectCompanionTranscriptWindow(chat.Messages, latest.StartMessageIndex, 4, jobRunRows: rows);
        Assert.DoesNotContain(earlier.Messages, message => message.Id == first.Id);
        Assert.Contains(earlier.Messages, message => message.Id == second.Id);
    }

    [Fact]
    public void ThePhoneReceivesTheChatsLumiStartedAndTheFilesItSharedAsTheirOwnRows()
    {
        Loc.Load("en");
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Pixel", IsCompanion = true };
        var worker = Guid.NewGuid();
        var create = Message("tool", """{"action":"create"}""", toolName: "manage_chats");
        create.LinkedChatId = worker;
        create.LinkedChatTitle = "One Piece Episodes per Year";
        var list = Message("tool", """{"action":"list"}""", toolName: "manage_chats");
        var shared = SharedFile("episodes.png");

        var transcript = RemoteProjector.BuildTranscript(chat,
            [Message("user", "chart One Piece episodes"), list, create, shared, Message("assistant", "Here it is 📊")],
            new RemoteChatStatus { ChatId = chat.Id }, showReasoning: true, showToolCalls: true, revision: 1, compact: true);

        var items = transcript.Turns.SelectMany(static turn => turn.Items).ToList();
        Assert.Equal(
            [RemoteProtocol.ItemKinds.User, RemoteProtocol.ItemKinds.Chat, RemoteProtocol.ItemKinds.File, RemoteProtocol.ItemKinds.Assistant],
            items.Select(static item => item.Kind));
        Assert.Equal(worker, items[1].LinkedChatId);
        Assert.Equal("One Piece Episodes per Year", items[1].Label);
        var file = Assert.Single(items[2].Attachments!);
        Assert.Equal("episodes.png", file.FileName);
        Assert.Equal(shared.Id, file.MessageId);
        // A phone from before My Lumi reads the card as words: the chat's title.
        Assert.Equal("One Piece Episodes per Year", items[1].Text);
    }

    [Fact]
    public void AMessageThatFailedToStartIsNeverSeen_OnlyLumisWorkSaysSo()
    {
        Loc.Load("en");
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Pixel", IsCompanion = true };
        var transcript = RemoteProjector.BuildTranscript(chat,
            [Message("user", "hello?"), Message("error", "The model is unavailable.")],
            new RemoteChatStatus { ChatId = chat.Id }, showReasoning: true, showToolCalls: true, revision: 1, compact: true);

        var user = transcript.Turns.SelectMany(static turn => turn.Items).Single(item => item.Kind == RemoteProtocol.ItemKinds.User);
        Assert.False(user.IsSeen);
    }

    [Fact]
    public async Task ANewFaceOrMannerIsANewTranscriptForThePhone()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Pixel", IsCompanion = true };
        string Version() => RemoteContentVersions.ComputeTranscriptVersion("epoch", 1, chat, [], 0, compact: false, limit: 40,
            showReasoning: false, showToolCalls: false, workingDirectory: null, runningBackgroundToolCallIds: null,
            new RemoteChatStatus { ChatId = chat.Id });
        // The profile is the app's, which views bind to: it changes on the UI thread.
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            try
            {
                MyLumiProfile.Current.Load(new MyLumiSettings { Name = "Pixel", AvatarGlyph = "🦊", AvatarColor = "sunset" });
                var before = Version();
                MyLumiProfile.Current.Load(new MyLumiSettings { Name = "Pixel", AvatarGlyph = "🐼", AvatarColor = "sunset" });
                var newFace = Version();
                MyLumiProfile.Current.Load(new MyLumiSettings
                {
                    Name = "Pixel", AvatarGlyph = "🐼", AvatarColor = "sunset", Personality = MyLumiSettings.PersonalityCrisp
                });

                Assert.NotEqual(before, newFace);
                Assert.NotEqual(newFace, Version());
            }
            finally
            {
                MyLumiProfile.Current.Load(new MyLumiSettings());
            }
        }, CancellationToken.None);
    }

    [Fact]
    public void MyLumisMessagesReserveTheirOwnSize_SoItsHistoryScrollsWithoutJumps()
    {
        Loc.Load("en");
        // Measured in the app: a bubble of one line is 41.7 DIPs, each further line adds 21.1, a reaction 17 and
        // the time over a message about 35; an ordinary chat's turn reserves at least 72.
        var reacted = Message("assistant", "It’s about **18°C (64°F)** in Eilat, with partly sunny skies and no rain expected right now. 🌤️");
        reacted.Reaction = "😂";
        var turns = CompanionBuilder().Rebuild([
            Vm("user", "hi", at: DateTimeOffset.Now.AddHours(-3)),
            Vm("assistant", "Hey!"),
            Vm("user", "weather?"),
            new ChatMessageViewModel(reacted),
            Vm("assistant", "```chart\n{\"type\":\"bar\",\"labels\":[\"2019\"],\"series\":[{\"name\":\"Episodes\",\"values\":[49]}]}\n```"),
            Vm("user", "dinner ideas?"),
            Vm("assistant", "Pasta tonight?\n\nOr shakshuka, done in 15 minutes."),
            Vm("user", "three picks?"),
            Vm("assistant", "Three picks:\n\n1. Pasta\n\n2. Shakshuka\n\n3. Tacos"),
            Vm("user", "bold ones?"),
            Vm("assistant", "Bold picks:\n\n1. **Pasta**\n\n2. **Shakshuka**\n\n3. **Tacos**"),
        ]);
        var bubbles = turns.SelectMany(static turn => turn.Items).OfType<CompanionBubbleItem>().ToList();
        double Size(string start) => CompanionLayoutEstimate.Turn([bubbles.Single(bubble => bubble.Text.StartsWith(start, StringComparison.Ordinal))]);

        Assert.InRange(Size("hi"), 70, 84);          // the time, then one line
        Assert.InRange(Size("Hey!"), 36, 48);        // one line
        Assert.InRange(Size("It’s about"), 74, 86);  // two lines and a reaction: 80 in the app
        Assert.InRange(Size("```chart"), 260, 340);  // a chart, tucked under Lumi's bubble before it
        // Two lines with a blank line between them, in one bubble: the blank line takes a line's height too (20 in the app).
        Assert.InRange(Size("Pasta"), 78, 90);
        // A list's items sit one under the other however the source spaces them, bold or not; the line before them
        // keeps its gap: four lines and one empty one.
        Assert.InRange(Size("Three picks"), 118, 134);
        Assert.InRange(Size("Bold picks"), 118, 134);
        // A turn not shown yet reserves what its bubbles will take, not an ordinary turn's 72 or more.
        Assert.All(turns, turn => Assert.Equal(
            CompanionLayoutEstimate.Turn(turn.Items), TranscriptEstimates.Turn(turn).Height.AtReferenceWidth));
        Assert.True(TranscriptEstimates.Turn(turns[1]).Height.AtReferenceWidth < TranscriptLayoutMetrics.MinimumEstimatedTurnHeight);

        // A stored exchange of a short question and answer, its hidden steps between them, reserves about what
        // it will measure, not a long answer's room. The outline reads only how the user's messages start.
        var at = DateTimeOffset.Now;
        IReadOnlyList<Lumi.Services.Storage.ChatOutlineEntry> exchange =
        [
            new(10, Guid.NewGuid(), "user", at, 12, TextStart: "how are you?"),
            new(14, Guid.NewGuid(), "assistant", at.AddSeconds(5), 20),
        ];
        Assert.InRange(CompanionLayoutEstimate.Exchange(exchange, previousExchangeAt: at.AddMinutes(-2)), 80, 100);
        Assert.InRange(CompanionLayoutEstimate.Exchange(exchange, previousExchangeAt: at.AddHours(-2)), 115, 135);
        Assert.True(TranscriptEstimates.Exchange(exchange, 10, 15).AtReferenceWidth > 140);
    }

    [Fact]
    public async Task AReactionReachesLumiWithWhateverItHearsNext_AMessageFromThePhoneToo()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Loc.Load("en");
            var answer = Message("assistant", "Pizza tonight? 🍕");
            var chat = new Chat { Title = "Pixel", IsCompanion = true, Messages = [Message("user", "dinner?"), answer] };
            var data = new AppData
            {
                Settings = new UserSettings { AutoSaveChats = false, MyLumi = new MyLumiSettings { Enabled = true, ChatId = chat.Id } },
                Chats = [chat],
            };
            using var main = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
            main.ChatVM.ReactToCompanionMessage(chat, answer, "❤️");

            // Every send builds its additions here, whether it came from this composer or a phone.
            var first = Additions(main.ChatVM, chat);
            Assert.Contains("❤️", first);
            Assert.Contains("Pizza tonight?", first);
            Assert.DoesNotContain("❤️", Additions(main.ChatVM, chat));
        }, CancellationToken.None);

        static string Additions(ChatViewModel surface, Chat chat)
            => (string)typeof(ChatViewModel)
                .GetMethod("BuildSendPromptAdditions", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(surface, [false, chat])!;
    }

    [Fact]
    public async Task MyLumiTurnedOff_TakesNoNewMessage_FromAWindowStillShowingIt()
    {
        // A window that still shows My Lumi (one it was detached to, or one search opened) can't start a turn in it
        // while it is off: the user is told why and keeps what they wrote.
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var (store, chat) = EnabledMyLumi();
            chat.Messages.Add(Message("user", "is the pharmacy open?"));
            chat.Messages.Add(Message("assistant", "Till 10 👍"));
            store.Data.Settings.MyLumi.Enabled = false;
            using var vm = new ChatViewModel(store, TestCopilot.Shared);
            await vm.LoadChatAsync(chat);
            vm.PromptText = "and the bakery?";

            await vm.SendMessageCommand.ExecuteAsync(null);

            Assert.DoesNotContain(chat.Messages, message => message.Role == "user" && message.Content == "and the bakery?");
            Assert.Equal(Loc.MyLumi_OffSendBlocked, chat.Messages[^1].Content);
            Assert.Equal("and the bakery?", vm.PromptText);

            // A message queued behind the reply it came during shows as not sent when its turn comes, never as sending forever.
            var queued = (ChatMessage)typeof(ChatViewModel)
                .GetMethod("QueueBusySendPrompt", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(vm, [chat.Id, "and the pharmacy?", null, null, null, ChatRunOptions.None, null, null, null, null])!;
            await (Task)typeof(ChatViewModel)
                .GetMethod("DrainQueuedBusySendAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(vm, [chat.Id, false])!;
            Assert.Equal(MessageSteerState.Failed, queued.SteerDelivery);

            // Nor does another chat or a phone.
            var external = await vm.StartExternalMessageAsync(chat, "check in", "Lumi Manager");
            Assert.False(external.Accepted);
            Assert.Equal(Loc.MyLumi_OffSendBlocked, external.Error);
        }, CancellationToken.None);
    }
    [Fact]
    public void ASilentTurnHasNoAnswerToNotifyAbout_AMessageSentWhileWorkingIsTheAnswer()
    {
        var chat = new Chat { Id = Guid.NewGuid(), IsCompanion = true };
        chat.Messages.AddRange([
            Message("user", "Background job triggered: Check in\n\nJob instructions:\nx", author: "Lumi Job - Check in"),
            Message("assistant", "Looking at the calendar", isProgress: true),
            Message("assistant", "NO_REPLY")]);
        Assert.Null(ChatViewModel.LatestAnswerText(chat));

        chat.Messages.Insert(2, Message("tool", """{"message":"Your 3pm moved to 4 🗓️"}""", toolName: CompanionText.SendMessageTool));
        Assert.Equal("Your 3pm moved to 4 🗓️", ChatViewModel.LatestAnswerText(chat));

        // An ordinary chat's answer is unchanged.
        var ordinary = new Chat { Messages = [Message("user", "hi"), Message("assistant", "Hello")] };
        Assert.Equal("Hello", ChatViewModel.LatestAnswerText(ordinary));
    }

    [Fact]
    public void ABlockLumiSentPreviewsAsWhatItIs_NeverItsSource()
    {
        Loc.Load("en");
        try
        {
            var chart = "```chart\n{\"type\":\"bar\",\"labels\":[\"2019\"],\"series\":[{\"name\":\"Episodes\",\"values\":[49]}]}\n```";
            Assert.Equal("📊 Chart", ChatPreviewHelper.FromMessages(
                [Message("user", "just 2019 as a chart?"), Message("assistant", chart)], companion: true));
            Assert.Equal("Here they are: 📊 Chart", ChatPreviewHelper.FromMessages(
                [Message("assistant", "Here they are:\n\n" + chart)], companion: true));
            Assert.Equal("🗺️ Diagram", ChatPreviewHelper.FromMessages(
                [Message("assistant", "```mermaid\nflowchart TD\nA-->B\n```")], companion: true));
            Assert.Equal("💻 Code", ChatPreviewHelper.FromMessages(
                [Message("assistant", "```js\nlet x = 1;\n```")], companion: true));
            // Words still read as words.
            Assert.Equal("See you at 8", ChatPreviewHelper.FromMessages(
                [Message("assistant", "See you at **8**")], companion: true));

            Loc.Load("he");
            Assert.Equal("📊 תרשים", ChatPreviewHelper.FromMessages([Message("assistant", chart)], companion: true));
        }
        finally
        {
            Loc.Load("en");
        }
    }

    [Fact]
    public void ANewNameOrMannerIsToldOnce_InWordsThatSayWhatChanged()
    {
        var now = new MyLumiSettings { Name = "Nova", Personality = MyLumiSettings.PersonalityCrisp };

        var both = MyLumiPrompt.BuildProfileChangeNote(now, "Pixel", null);
        Assert.Contains("renamed you from Pixel to Nova", both);
        Assert.Contains("crisp", both);
        Assert.Contains("you are Nova", both);

        var renamed = MyLumiPrompt.BuildProfileChangeNote(now, "Pixel", MyLumiSettings.PersonalityCrisp);
        Assert.Contains("renamed you from Pixel to Nova", renamed);
        Assert.DoesNotContain("manner to", renamed);

        var manner = MyLumiPrompt.BuildProfileChangeNote(now, "Nova", MyLumiSettings.PersonalityPlayful);
        Assert.Contains("changed your manner to crisp", manner);
        Assert.DoesNotContain("renamed", manner);

        // Changed and changed back: nothing to tell.
        Assert.Equal("", MyLumiPrompt.BuildProfileChangeNote(now, "Nova", MyLumiSettings.PersonalityCrisp));
        // The system prompt speaks the same name the note does.
        Assert.Contains("you are Nova", MyLumiPrompt.Build(now, "Adir"));
    }

    [Fact]
    public async Task RenamingLumiOrChangingItsManner_ReachesItsNextMessage_WithoutLosingTheConversation()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var chat = new Chat { Title = "Pixel", IsCompanion = true, CopilotSessionId = "session-live" };
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false,
                    MyLumi = new MyLumiSettings { Enabled = true, Name = "Pixel", ChatId = chat.Id },
                },
                Chats = [chat],
            };
            using var main = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService());
            try
            {
                var surface = main.ChatVM;
                surface.CurrentChat = chat;
                // A reply is under way: it finishes as it began.
                var runtimes = Field<Dictionary<Guid, ChatRuntimeState>>(surface, "_runtimeStates");
                runtimes[chat.Id] = new ChatRuntimeState { Chat = chat, IsBusy = true };

                main.MyLumi.EditProfileCommand.Execute(null);
                main.MyLumi.Draft.Name = "Nova";
                main.MyLumi.Draft.Personality = MyLumiSettings.PersonalityCrisp;
                await main.MyLumi.ConfirmSetupCommand.ExecuteAsync(null);

                Assert.Equal("Nova", chat.Title);
                // The next message builds its prompt again, in the same session, so the conversation stays.
                Assert.Equal("session-live", chat.CopilotSessionId);
                Assert.Contains(chat.Id, Field<HashSet<Guid>>(surface, "_pendingSessionReconfigurations"));

                // That message also tells it what changed, once.
                var first = Additions(surface, chat);
                Assert.Contains("renamed you from Pixel to Nova", first);
                Assert.Contains("crisp", first);
                Assert.DoesNotContain("renamed you", Additions(surface, chat));
            }
            finally
            {
                MyLumiProfile.Current.Load(new MyLumiSettings());
            }
        }, CancellationToken.None);

        static string Additions(ChatViewModel surface, Chat chat)
            => (string)typeof(ChatViewModel)
                .GetMethod("BuildSendPromptAdditions", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(surface, [false, chat])!;
    }

    [Fact]
    public void APhonePageOfMyLumi_CountsItsBubbles_NotTheWorkBetweenThem()
    {
        // A long run of steps with large outputs (a research turn) sits between the user's question, Lumi's heads-up and
        // its answer: the page still reaches the question, and the steps ride along unseen.
        var messages = new List<ChatMessage>
        {
            Message("user", "earlier question"),
            Message("assistant", "earlier answer"),
            Message("user", "find me a flight"),
            Message("tool", """{"message":"on it 👀"}""", toolName: CompanionText.SendMessageTool),
        };
        for (var step = 0; step < 80; step++)
        {
            var fetch = Message("tool", "{}", toolName: "web_fetch");
            fetch.ToolOutput = new string('x', 8 * 1024);
            messages.Add(fetch);
        }
        messages.Add(Message("assistant", "Found two ✈️"));

        var page = RemoteProjector.SelectCompanionTranscriptWindow(messages, beforeMessageIndex: null, maxRows: 3);
        Assert.Equal((2, messages.Count), (page.StartMessageIndex, page.EndMessageIndex));

        // The next page carries on from there.
        var earlier = RemoteProjector.SelectCompanionTranscriptWindow(messages, page.StartMessageIndex, maxRows: 3);
        Assert.Equal((0, 2), (earlier.StartMessageIndex, earlier.EndMessageIndex));
    }

    [Fact]
    public void APictureLumiMade_ShowsOnce_WhenItPutsItInItsWords()
    {
        // As in any chat, a picture Lumi generated shows once it puts it in its reply; one made along the way stays out.
        var sunset = CompanionText.ImageMarkdown(@"C:\pictures\sunset.png");
        var made = Vm("tool", "{}", toolName: "image_generation");
        made.Message.GeneratedImages = [@"C:\pictures\draft.png", @"C:\pictures\sunset.png"];

        var bubbles = CompanionBuilder()
            .Rebuild([Vm("user", "paint me a sunset"), made, Vm("assistant", $"Here you go 🌅\n\n{sunset}")])
            .SelectMany(static turn => turn.Items).OfType<CompanionBubbleItem>().ToList();

        Assert.Equal(["paint me a sunset", "Here you go 🌅", sunset], bubbles.Select(static bubble => bubble.Text));
    }

    [Fact]
    public void TheRailAndItsShortcutsFindTheUsersBubbles()
    {
        var turns = CompanionBuilder().Rebuild([Vm("user", "find me a flight"), Vm("assistant", "Found two ✈️")]);

        var mine = Assert.Single(turns, static turn => turn.Items.Any(TranscriptRailMarks.IsUserMessage));
        Assert.Equal("find me a flight", TranscriptRailMarks.Describe(mine)?.Text);
        // Lumi's words are no message of the user's.
        Assert.Null(TranscriptRailMarks.Describe(turns[^1]));
    }

    [Fact]
    public async Task TurningMyLumiOff_PausesItsFollowUpsAsAnyPauseIsSaved_AndBackOnResumesThem()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var (store, chat) = EnabledMyLumi();
            var checkIn = new BackgroundJob { Name = "Check in", ChatId = chat.Id, IntervalMinutes = 60, IsEnabled = true };
            var pausedByUser = new BackgroundJob { Name = "Old", ChatId = chat.Id, IntervalMinutes = 60, IsEnabled = false };
            var someoneElses = new BackgroundJob { Name = "Other", ChatId = Guid.NewGuid(), IntervalMinutes = 60, IsEnabled = true };
            checkIn.NextRunAt = DateTimeOffset.Now.AddMinutes(30);
            foreach (var job in new[] { checkIn, pausedByUser, someoneElses })
                store.AddBackgroundJob(job);
            var myLumi = new MyLumiViewModel(store, _ => Task.FromResult(true), () => null!, _ => { }, () => { }, () => { }, () => { });
            try
            {
                var dirtyBefore = Field<long>(store, "_dirtyBackgroundJobsVersion");
                await myLumi.TurnOffCommand.ExecuteAsync(null);

                // Paused as the Jobs page pauses one, so the save keeps it: only its own, and only those that ran.
                Assert.Equal((false, null), (checkIn.IsEnabled, checkIn.NextRunAt));
                Assert.True(Field<long>(store, "_dirtyBackgroundJobsVersion") > dirtyBefore);
                Assert.Equal([checkIn.Id], store.Data.Settings.MyLumi.PausedJobIds);
                Assert.False(pausedByUser.IsEnabled);
                Assert.True(someoneElses.IsEnabled);

                await myLumi.ConfirmSetupCommand.ExecuteAsync(null);

                Assert.True(checkIn.IsEnabled);
                Assert.NotNull(checkIn.NextRunAt);
                Assert.False(pausedByUser.IsEnabled);
                Assert.Empty(store.Data.Settings.MyLumi.PausedJobIds);
            }
            finally
            {
                myLumi.Dispose();
                MyLumiProfile.Current.Load(new MyLumiSettings());
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TurningMyLumiOffInOneWindow_TurnsItOffInEveryWindow()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var (store, chat) = EnabledMyLumi();
            var left = 0;
            var here = new MyLumiViewModel(store, _ => Task.FromResult(true), () => null!, _ => { }, () => { }, () => { }, () => { });
            var there = new MyLumiViewModel(store, _ => Task.FromResult(true), () => null!, _ => { }, () => { }, () => left++, () => { });
            try
            {
                there.NoteActiveChat(chat.Id);

                await here.TurnOffCommand.ExecuteAsync(null);

                // The other window drops its row and leaves the chat it was showing.
                Assert.False(there.IsEnabled);
                Assert.False(there.ShowRow);
                Assert.Equal(1, left);
            }
            finally
            {
                here.Dispose();
                there.Dispose();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EditingABubble_GivesTheComposerBackItsDraft()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var question = Message("user", "is the pharmacy open?");
            var chat = new Chat { Title = "Pixel", IsCompanion = true };
            chat.Messages.Add(question);
            chat.Messages.Add(Message("assistant", "Till 10 👍"));
            var other = new Chat { Title = "Groceries" };
            using var vm = new ChatViewModel(new DataStore(new AppData { Chats = [chat, other] }), TestCopilot.Shared);
            await vm.LoadChatAsync(chat);
            vm.PromptText = "and the bakery?";

            vm.BeginCompanionEdit(question);
            Assert.Equal("is the pharmacy open?", vm.PromptText);
            vm.CancelCompanionEditCommand.Execute(null);
            Assert.Equal("and the bakery?", vm.PromptText);

            // Leaving mid-edit keeps the draft, not the edit, for when the user comes back.
            vm.BeginCompanionEdit(question);
            await vm.LoadChatAsync(other);
            await vm.LoadChatAsync(chat);
            Assert.False(vm.IsCompanionEditing);
            Assert.Equal("and the bakery?", vm.PromptText);
        }, CancellationToken.None);
    }

    private static (DataStore Store, Chat Chat) EnabledMyLumi()
    {
        var store = new DataStore(new AppData());
        var chat = new Chat { Id = Guid.NewGuid(), IsCompanion = true, Title = "Nova" };
        store.Data.Chats.Add(chat);
        store.Data.Settings.MyLumi.Enabled = true;
        store.Data.Settings.MyLumi.ChatId = chat.Id;
        return (store, chat);
    }

    private static T Field<T>(object target, string name)
        => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static TranscriptBuilder CompanionBuilder(DataStore? store = null)
        => new(store ?? new DataStore(new AppData()), _ => { }, (_, _) => { }, _ => { },
            (_, _) => Task.CompletedTask, () => null,
            companionActions: new CompanionBubbleActions((_, _) => { }, (_, _, _) => { }, _ => { }, _ => { }))
        { IsCompanionChat = true };

    private static ChatMessageViewModel Vm(string role, string content, string? author = null, string? toolName = null,
        bool? isProgress = null, string? status = null, DateTimeOffset? at = null)
    {
        var message = Message(role, content, author, toolName, isProgress);
        if (status is not null)
            message.ToolStatus = status;
        if (at is { } timestamp)
            message.Timestamp = timestamp;
        return new(message);
    }

    private static ChatMessage SharedFile(string name) =>
        Message("tool", JsonSerializer.Serialize(new { filePath = Path.Combine(TestProfile.Root, name) }), toolName: "announce_file");

    private static ChatMessage Message(string role, string content, string? author = null, string? toolName = null,
        bool? isProgress = null)
        => new()
        {
            Id = Guid.NewGuid(),
            Role = role,
            Content = content,
            Author = author ?? (role == "user" ? "You" : "Lumi"),
            ToolName = toolName,
            ToolCallId = toolName is null ? null : Guid.NewGuid().ToString("N"),
            ToolStatus = toolName is null ? null : "Completed",
            IsProgress = isProgress ?? (role == "assistant" ? false : null),
            Timestamp = DateTimeOffset.Now
        };
}
