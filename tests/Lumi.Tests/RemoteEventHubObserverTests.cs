using System.Runtime.ExceptionServices;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.Services.Storage;
using Lumi.ViewModels;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;
using Xunit;
using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class RemoteEventHubObserverTests
{
    [Fact]
    public async Task PhoneFiltersCountAndPageTheWholeHistoryWithoutChangingTheDesktop()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var project = new Project { Name = "Work" };
            var review = new ChatTag { Name = "Review", Color = "#35C2A8" };
            var bug = new ChatTag { Name = "Bug" };
            var parent = new Chat { ProjectId = project.Id, UpdatedAt = DateTimeOffset.UnixEpoch };
            var child = new Chat { ProjectId = project.Id, ParentChatId = parent.Id, TagId = bug.Id,
                IsAwaitingApproval = true, UpdatedAt = DateTimeOffset.UnixEpoch };
            var paused = new Chat { ProjectId = project.Id, TagId = review.Id, IsPaused = true };
            var hidden = new Chat { TagId = bug.Id, HasUnreadMessages = true };
            var store = new DataStore(new AppData
            {
                Projects = [project], ChatTags = [review, bug],
                Chats = [parent, child, paused, hidden, .. Enumerable.Range(1, 1700)
                    .Select(_ => new Chat { ProjectId = project.Id })]
            });
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            main.SetChatFilter(new(Status: ChatFilterStatus.Unread));
            var options = RemoteProjector.BuildChatFilterOptions(store, project.Id);
            Assert.Equal(1701, options.Statuses[ChatFilterStatus.Read]);
            Assert.Equal(1, options.Tags.Single(t => t.Tag.Id == bug.Id).Counts[ChatFilterStatus.NeedsYou]);
            var filter = new ChatListFilter([review.Id, bug.Id]);
            var first = RemoteProjector.BuildChatPage(store, main, 0, 1, null, project.Id, filter, true);
            Assert.Equal(3, first.TotalCount);
            Assert.True(first.HasMore);
            Assert.Equal(ChatFilterStatus.NeedsYou, Assert.Single(first.Groups).Status);
            Assert.Equal([parent.Id, child.Id], first.Groups[0].Chats.Select(c => c.Id));
            var next = RemoteProjector.BuildChatPage(store, main, 2, 1, null, project.Id, filter, true);
            Assert.False(next.HasMore);
            Assert.Equal(ChatFilterStatus.Working, Assert.Single(next.Groups).Status);
            var row = Assert.Single(next.Groups[0].Chats);
            Assert.True(row.IsPaused);
            Assert.Equal(review.Color, row.Tag?.Color);
            var search = RemoteProjector.BuildChatPage(store, main, 0, 5, "bug", project.Id, filter);
            Assert.Equal(child.Id, Assert.Single(Assert.Single(search.Groups).Chats).Id);
            Assert.Same(hidden, Assert.Single(main.ChatGroups.SelectMany(g => g.Chats)));

            child.IsAwaitingApproval = false;
            var changed = RemoteProjector.BuildChatPage(store, main, 0, 1, null, null);
            Assert.NotEqual(first.FilterVersion, changed.FilterVersion);
            child.UpdatedAt = DateTimeOffset.Now;
            Assert.Equal(changed.FilterVersion, RemoteProjector.BuildChatPage(store, main, 0, 1, null, null).FilterVersion);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TurningMyLumiOffPublishesItsAbsenceWithoutDeletingItOrChangingProjectPaging()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var companion = new Chat { Title = "Mika", IsCompanion = true };
            var project = new Project { Name = "Travel" };
            var trip = new Chat { Title = "Travel plans", ProjectId = project.Id };
            var data = new AppData { Chats = [companion, trip], Projects = [project] };
            data.Settings.MyLumi.Enabled = true;
            data.Settings.MyLumi.ChatId = companion.Id;
            var store = new DataStore(data);
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
                initializeCopilotOnStartup: false);
            main.ChatVM.CurrentChat = trip;
            using var hub = new RemoteEventHub(store, main, () => []);
            Dispatcher.UIThread.RunJobs();
            var stream = new RecordingStream();
            using var client = hub.AddClient(stream, "companion-fixture", subscription: new RemoteEventSubscription
            {
                IsForeground = true, ScopedPayloads = true, ChatRowPatches = true
            });
            using var cancellation = new CancellationTokenSource();
            var writer = client.RunAsync(cancellation.Token);
            try
            {
                // Prime the existing all-chats feed, just as a phone opening the drawer in a project does.
                await hub.UpdateSubscriptionAsync(client.DeviceId, new RemoteEventSubscription
                {
                    Generation = 1, IsForeground = true, ScopedPayloads = true, ChatRowPatches = true,
                    IncludeChatList = true, LoadUnfilteredChatList = true
                });
                WriteBarrierAndWait(hub, stream);
                var page = ReadPage(stream.Text);
                Assert.Contains(page.Groups.SelectMany(group => group.Chats), chat => chat.Id == companion.Id);
                var baseline = stream.Text.Length;

                var projectPage = RemoteProjector.BuildChatPage(store, main, 0, 1, null, project.Id);
                Assert.Equal(1, projectPage.TotalCount);
                Assert.False(projectPage.HasMore);
                Assert.Equal(trip.Id, Assert.Single(projectPage.Groups.SelectMany(group => group.Chats)).Id);

                await main.MyLumi.TurnOffCommand.ExecuteAsync(null);
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var hidden = ReadPage(stream.Text[baseline..]);
                Assert.False(hidden.IsPatch);
                Assert.Empty(hidden.RemovedChatIds);
                Assert.Equal(trip.Id, Assert.Single(hidden.Groups.SelectMany(group => group.Chats)).Id);
                Assert.Contains(companion, store.Data.Chats);
            }
            finally
            {
                cancellation.Cancel();
                Pump(writer);
            }
        }, CancellationToken.None);

        static RemoteChatPage ReadPage(string wire)
        {
            var frame = Assert.Single(wire.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
                .Where(eventFrame => eventFrame.StartsWith($"event: {RemoteProtocol.Events.Chats}\n", StringComparison.Ordinal)));
            return JsonSerializer.Deserialize(
                frame.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..],
                RemoteJsonContext.Default.RemoteChatPage)!;
        }
    }

    /// <summary>A phone from before cards lists an agent's steps, so it hears of each. One with cards shows none of them.</summary>
    [Fact]
    public async Task AnAgentsStepsAreToldToThePhonesThatListThem()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var chat = Chat("Races");
            var store = new DataStore(new AppData { Chats = [chat], Settings = new() { AutoSaveChats = false } });
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
            main.ChatVM.CurrentChat = chat;
            using var hub = new RemoteEventHub(store, main, () => []);
            Dispatcher.UIThread.RunJobs();
            var streams = new[] { new RecordingStream(), new RecordingStream() };
            using var cancellation = new CancellationTokenSource();
            var clients = streams.Select((stream, index) => hub.AddClient(stream, $"phone{index}", subscription: new RemoteEventSubscription
            {
                Generation = 1, IsForeground = true, ChatId = chat.Id, CompactTranscript = true, OpenWork = index == 0 ? null : []
            })).ToArray();
            var writers = clients.Select(client => client.RunAsync(cancellation.Token)).ToArray();
            try
            {
                Add(new ChatMessage { Role = "tool", ToolName = "task", ToolCallId = "agent", ToolStatus = "InProgress", Content = """{"description":"Look for races"}""" });
                Step("first");
                Assert.All(Told(), static told => Assert.True(told > 0));
                var before = Told();
                Step("second");
                // A notice that isn't written out yet merges with the next.
                Told();
                Step("third");
                Assert.Equal([before[0] + 2, before[1]], Told());
            }
            finally
            {
                cancellation.Cancel();
                foreach (var writer in writers)
                    Pump(writer);
                foreach (var client in clients)
                    client.Dispose();
            }

            void Step(string id)
            {
                Add(new ChatMessage { Role = "tool", ToolName = "view", ToolCallId = id, ParentToolCallId = "agent", ToolStatus = "InProgress", Content = """{"path":"App.cs"}""" });
                Flush(hub);
            }

            void Add(ChatMessage message)
            {
                chat.Messages.Add(message);
                main.ChatVM.Messages.Add(new ChatMessageViewModel(message));
            }

            int[] Told()
            {
                foreach (var stream in streams)
                    WriteBarrierAndWait(hub, stream);
                return [.. streams.Select(static stream => stream.Text.Split($"event: {RemoteProtocol.Events.TranscriptInvalidated}\n").Length - 1)];
            }
        }, CancellationToken.None);
    }

    /// <summary>An archived chat leaves a list that is on screen, but isn't deleted there: its drafts and stored messages stay.</summary>
    [Fact]
    public async Task ArchivingAChatSendsTheListAnewWithoutIt()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Chat[] chats = [Chat("Kept"), Chat("Done with")];
            var store = new DataStore(new AppData { Chats = [.. chats], Settings = new() { AutoSaveChats = false } });
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
            using var hub = new RemoteEventHub(store, main, () => []);
            Dispatcher.UIThread.RunJobs();
            var stream = new RecordingStream();
            using var client = hub.AddClient(stream, "phone", subscription: new RemoteEventSubscription
            {
                Generation = 1, IsForeground = true, IncludeChatList = true, ChatRowPatches = true
            });
            using var cancellation = new CancellationTokenSource();
            var writer = client.RunAsync(cancellation.Token);
            try
            {
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var baseline = stream.Text.Length;

                await main.ToggleChatArchiveCommand.ExecuteAsync(chats[1]);
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var page = Page(stream.Text[baseline..]);
                Assert.True(page.ReplaceFirstPage);
                Assert.Empty(page.RemovedChatIds);
                Assert.Equal(chats[0].Id, Assert.Single(page.Groups.SelectMany(group => group.Chats)).Id);
            }
            finally
            {
                cancellation.Cancel();
                Pump(writer);
            }
        }, CancellationToken.None);

        static RemoteChatPage Page(string wire) => JsonSerializer.Deserialize(
            wire.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
                .Last(static frame => frame.StartsWith($"event: {RemoteProtocol.Events.Chats}\n", StringComparison.Ordinal))
                .Split('\n').Single(static line => line.StartsWith("data: ", StringComparison.Ordinal))[6..],
            RemoteJsonContext.Default.RemoteChatPage)!;
    }

    [Theory]
    [InlineData("ask_question", false)]
    [InlineData("ask_question", true)]
    [InlineData("ask_input", true)]
    public async Task OpenPhoneReceivesQuestionAndResolutionAfterReadingSdkStart(string toolName, bool cancel)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var chat = Chat("Theme");
            var store = new DataStore(new AppData
            {
                Chats = [chat], Settings = new() { AutoSaveChats = false, NotificationsEnabled = false }
            });
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
                initializeCopilotOnStartup: false);
            main.ChatVM.CurrentChat = chat;
            using var hub = new RemoteEventHub(store, main, () => []);
            var stream = new RecordingStream();
            using var client = hub.AddClient(stream, "question-fixture", subscription: new RemoteEventSubscription
            {
                ChatId = chat.Id, IsForeground = true, CompactTranscript = true
            });
            using var cancellation = new CancellationTokenSource();
            var writer = client.RunAsync(cancellation.Token);
            using var request = new CancellationTokenSource();
            try
            {
                // The phone has already refreshed for the tool start, before Lumi supplies the card.
                var isForm = toolName == "ask_input";
                const string form = """{"id":"theme","title":"Which theme?","fields":[{"id":"color","label":"Color"}]}""";
                var arguments = isForm
                    ? new AIFunctionArguments { ["kind"] = "form", ["definition"] = form }
                    : new AIFunctionArguments
                    {
                        ["question"] = "Which theme?", ["options"] = new[] { "Light", "Dark" },
                        ["allowFreeText"] = true, ["allowMultiSelect"] = false
                    };
                var sdk = new ChatMessage
                {
                    Role = "tool", ToolName = toolName, ToolCallId = "theme", ToolStatus = "InProgress",
                    Content = JsonSerializer.Serialize(arguments)
                };
                chat.Messages.Add(sdk);
                main.ChatVM.Messages.Add(new ChatMessageViewModel(sdk));
                var start = Snapshot();
                Assert.Empty(start.Questions);

                var tool = (AIFunction)typeof(ChatViewModel).GetMethod(isForm ? "BuildAskInputTool" : "BuildAskQuestionTool",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main.ChatVM, [chat.Id])!;
                var presented = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                main.ChatEvents.AttentionRaised += attention => presented.TrySetResult(attention.RequestId!);
                arguments.Context = new Dictionary<object, object?>
                {
                    [typeof(ToolInvocation)] = new ToolInvocation { ToolCallId = "theme", ToolName = toolName, SessionId = "session" }
                };
                var invocation = tool.InvokeAsync(arguments, request.Token).AsTask();
                var questionId = await presented.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var pending = Snapshot();
                if (cancel)
                {
                    request.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invocation.WaitAsync(TimeSpan.FromSeconds(5)));
                }
                else
                {
                    main.ChatVM.SubmitQuestionAnswer(questionId, "Dark");
                    await invocation.WaitAsync(TimeSpan.FromSeconds(5));
                }
                var settled = Snapshot();

                var card = Assert.Single(pending.Questions);
                var receipt = Assert.Single(settled.Questions);
                Assert.True(pending.Updates > start.Updates, "The phone never received the live card.");
                Assert.True(settled.Updates > pending.Updates, "The phone never received the resolved card.");
                if (isForm)
                {
                    Assert.Equal("Waiting", card.InputRequest!.Status);
                    Assert.Equal(form, card.InputRequest.Definition);
                    Assert.Equal("Expired", receipt.InputRequest!.Status);
                    return;
                }
                Assert.Equal(questionId, card.Question!.QuestionId);
                Assert.Equal("Which theme?", card.Question.Text);
                Assert.Equal(["Light", "Dark"], card.Question.Options);
                Assert.False(card.Question.IsAnswered);
                Assert.Null(card.Status);
                Assert.Equal(cancel ? "Expired" : null, receipt.Status);
                Assert.Equal(cancel ? null : "User answered: Dark", receipt.Question!.Answer);
            }
            finally
            {
                request.Cancel();
                cancellation.Cancel();
                Pump(writer);
            }

            (int Updates, RemoteTranscriptItem[] Questions) Snapshot()
            {
                Dispatcher.UIThread.RunJobs();
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var transcript = RemoteProjector.BuildTranscript(chat, chat.Messages, new RemoteChatStatus { ChatId = chat.Id },
                    true, true, hub.Revision, compact: true);
                return (CountEvent(stream.Text, RemoteProtocol.Events.TranscriptInvalidated),
                    transcript.Turns.SelectMany(turn => turn.Items)
                        .Where(item => item.Question is not null || item.InputRequest is not null).ToArray());
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task QueueChangesReachThePhoneWithoutTouchingTheTranscript()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var chat = Chat("Queued messages");
            var store = new DataStore(new AppData { Chats = [chat] });
            using var main = new MainViewModel(
                store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
            main.ChatVM.CurrentChat = chat;
            using var hub = new RemoteEventHub(store, main, () => []);
            Dispatcher.UIThread.RunJobs();
            var stream = new RecordingStream();
            using var client = hub.AddClient(stream, "queue-fixture",
                subscription: new RemoteEventSubscription { ChatId = chat.Id, IsForeground = true });
            using var cancellation = new CancellationTokenSource();
            var writer = client.RunAsync(cancellation.Token);
            try
            {
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var baseline = stream.Text.Length;

                Assert.True(main.ChatVM.QueueExternalMessage(chat, "first", "Lumi Mobile"));
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var first = Assert.Single(LastStatus(stream.Text[baseline..]).QueuedMessages!);
                Assert.Equal("first", first.Text);
                Assert.NotNull(main.ChatVM.FindWaitingSend(chat.Id, first.Id));

                baseline = stream.Text.Length;
                Assert.True(main.ChatVM.QueueExternalMessage(chat, "second", "Lumi Mobile"));
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                Assert.Equal(["first", "second"],
                    LastStatus(stream.Text[baseline..]).QueuedMessages!.Select(message => message.Text));

                baseline = stream.Text.Length;
                Assert.True(main.ChatVM.RemoveWaitingSendById(chat.Id, first.Id));
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                Assert.Equal("second", Assert.Single(LastStatus(stream.Text[baseline..]).QueuedMessages!).Text);
                Assert.DoesNotContain($"event: {RemoteProtocol.Events.TranscriptInvalidated}", stream.Text[baseline..]);
                Assert.DoesNotContain(chat.Messages, message => message.Id == first.Id);
            }
            finally
            {
                cancellation.Cancel();
                Pump(writer);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SteerNowReachesThePhoneOnlyWhileTheWindowHoldingTheQueueShowsItsChat()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var chat = Chat("Queued messages");
            var other = Chat("Another chat");
            var store = new DataStore(new AppData { Chats = [chat, other] });
            using var main = new MainViewModel(
                store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
            main.ChatVM.CurrentChat = chat;
            using var hub = new RemoteEventHub(store, main, () => []);
            Dispatcher.UIThread.RunJobs();
            var stream = new RecordingStream();
            using var client = hub.AddClient(stream, "queue-fixture",
                subscription: new RemoteEventSubscription { ChatId = chat.Id, IsForeground = true });
            using var cancellation = new CancellationTokenSource();
            var writer = client.RunAsync(cancellation.Token);
            try
            {
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var baseline = stream.Text.Length;

                Assert.True(main.ChatVM.QueueExternalMessage(chat, "steer me in", "Lumi Mobile"));
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                Assert.True(Assert.Single(StatusOf(chat, stream.Text[baseline..]).QueuedMessages!).CanSteerNow);

                // The window moves to another chat. The message is still queued, but the PC no longer
                // steers it from there, and the phone hears so without having to ask.
                baseline = stream.Text.Length;
                main.ChatVM.CurrentChat = other;
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var away = Assert.Single(StatusOf(chat, stream.Text[baseline..]).QueuedMessages!);
                Assert.Equal("steer me in", away.Text);
                Assert.False(away.CanSteerNow);

                baseline = stream.Text.Length;
                main.ChatVM.CurrentChat = chat;
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                Assert.True(Assert.Single(StatusOf(chat, stream.Text[baseline..]).QueuedMessages!).CanSteerNow);
            }
            finally
            {
                cancellation.Cancel();
                Pump(writer);
            }
        }, CancellationToken.None);

        static RemoteChatStatus StatusOf(Chat chat, string wire) => wire
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Where(frame => frame.StartsWith($"event: {RemoteProtocol.Events.ChatStatus}\n", StringComparison.Ordinal))
            .Select(frame => JsonSerializer.Deserialize(
                frame.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..],
                RemoteJsonContext.Default.RemoteChatStatus)!)
            .Last(status => status.ChatId == chat.Id);
    }

    [Fact]
    public async Task SuggestionsGeneratedForAnInactiveChatReachItsPhoneWithoutReloadingTheTranscript()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var chat = Chat("Phone chat");
            var answer = new ChatMessage { Role = "assistant", Content = "The change is ready." };
            chat.Messages.Add(answer);
            var desktopChat = Chat("Desktop chat");
            var dataStore = new DataStore(new AppData { Chats = [chat, desktopChat] });
            using var main = new MainViewModel(
                dataStore, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
            main.ChatVM.CurrentChat = desktopChat;
            using var hub = new RemoteEventHub(dataStore, main, () => []);
            Dispatcher.UIThread.RunJobs();
            var stream = new RecordingStream();
            using var client = hub.AddClient(stream, "suggestions-fixture",
                subscription: new RemoteEventSubscription { ChatId = chat.Id, IsForeground = true });
            using var cancellation = new CancellationTokenSource();
            var writer = client.RunAsync(cancellation.Token);
            try
            {
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var baseline = stream.Text.Length;
                chat.FollowUpSuggestionAssistantMessageId = answer.Id;
                chat.FollowUpSuggestions = ["Show the diff", "Run the tests"];
                main.ChatEvents.PublishSuggestions(chat.Id, chat.FollowUpSuggestions);
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var wire = stream.Text[baseline..];
                Assert.Contains($"event: {RemoteProtocol.Events.ChatStatus}", wire);
                var frame = wire.Split("\n\n").Single(part =>
                    part.StartsWith($"event: {RemoteProtocol.Events.ChatStatus}\n", StringComparison.Ordinal));
                var json = frame.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
                var status = JsonSerializer.Deserialize(json, RemoteJsonContext.Default.RemoteChatStatus)!;
                Assert.Equal(chat.FollowUpSuggestions, status.Suggestions);
                Assert.DoesNotContain($"event: {RemoteProtocol.Events.TranscriptInvalidated}", wire);
                Assert.Same(desktopChat, main.ChatVM.CurrentChat);
            }
            finally
            {
                cancellation.Cancel();
                Pump(writer);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CopilotUsageChangesReachOnlyTheSubscribedChatWithoutReloadingHistory()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var chat = Chat("Phone chat");
            chat.CopilotSessionId = "copilot-session";
            chat.HasUnreadMessages = true;
            var desktopChat = Chat("Desktop chat");
            desktopChat.CopilotSessionId = "own-account-session";
            desktopChat.LastModelUsed = "byok:own-account";
            var store = new DataStore(new AppData
            {
                Chats = [chat, desktopChat],
                Settings = new UserSettings { AutoSaveChats = false },
            });
            using var main = new MainViewModel(
                store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
            main.ChatVM.CurrentChat = desktopChat;
            Assert.Null(RemoteProjector.BuildStatus(store, main.ChatVM, desktopChat).CopilotUsage);
            Assert.Equal(new RemoteCopilotUsage(), RemoteProjector.BuildStatus(store, main.ChatVM, chat).CopilotUsage);

            chat.CopilotCreditUsage = new("copilot-session", SessionNanoAiu: 1_234_000_000);
            using var hub = new RemoteEventHub(store, main, () => []);
            Dispatcher.UIThread.RunJobs();
            var phone = new RecordingStream();
            var list = new RecordingStream();
            using var phoneClient = hub.AddClient(phone, "credits-fixture", subscription: new RemoteEventSubscription
            {
                ChatId = chat.Id, CompactStatus = true, ScopedPayloads = true,
            });
            using var listClient = hub.AddClient(list, "list-fixture", subscription: new RemoteEventSubscription
            {
                IncludeChatList = true, LoadUnfilteredChatList = true, ScopedPayloads = true,
            });
            using var cancellation = new CancellationTokenSource();
            var phoneWriter = phoneClient.RunAsync(cancellation.Token);
            var listWriter = listClient.RunAsync(cancellation.Token);
            try
            {
                Flush(hub);
                WriteBarrierAndWait(hub, phone);
                WriteBarrierAndWait(hub, list);
                var phoneBaseline = phone.Text.Length;
                var listBaseline = list.Text.Length;

                var runtime = new ChatRuntimeState();
                main.ChatVM.MarkChatCopilotUsagePending(chat, "copilot-session", runtime);
                main.ChatVM.MarkChatCopilotUsagePending(chat, "copilot-session", runtime);
                Flush(hub);
                WriteBarrierAndWait(hub, phone);
                WriteBarrierAndWait(hub, list);

                var wire = phone.Text[phoneBaseline..];
                var frame = wire.Split("\n\n").Single(part =>
                    part.StartsWith($"event: {RemoteProtocol.Events.ChatCopilotUsage}\n", StringComparison.Ordinal));
                var json = frame.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
                var update = JsonSerializer.Deserialize(json, RemoteJsonContext.Default.RemoteChatCopilotUsage)!;
                Assert.Equal(chat.Id, update.ChatId);
                Assert.Equal(new RemoteCopilotUsage(1.234, IsPartial: true), update.Usage);
                Assert.Equal(0, CountEvent(wire, RemoteProtocol.Events.ChatStatus));
                Assert.Equal(0, CountEvent(wire, RemoteProtocol.Events.TranscriptInvalidated));
                Assert.Equal(0, CountEvent(list.Text[listBaseline..], RemoteProtocol.Events.ChatCopilotUsage));
                Assert.Same(desktopChat, main.ChatVM.CurrentChat);
                Assert.InRange(Encoding.UTF8.GetByteCount(frame), 1, 160);

                chat.LastModelUsed = "byok:own-account";
                Assert.Equal(update.Usage, RemoteProjector.BuildStatus(store, main.ChatVM, chat).CopilotUsage);
                Assert.DoesNotContain("copilotUsage", JsonSerializer.Serialize(
                    RemoteProjector.BuildStatus(store, main.ChatVM, desktopChat), RemoteJsonContext.Default.RemoteChatStatus));
            }
            finally
            {
                cancellation.Cancel();
                Pump(phoneWriter);
                Pump(listWriter);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DesktopReadAndActivityTransitionsReachPagedListSubscribersWithoutOpeningAChat()
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(() =>
        {
            try
            {
                var chat = Chat("Older unread");
                chat.UpdatedAt = DateTimeOffset.UtcNow.AddYears(-1);
                chat.HasUnreadMessages = true;
                var newer = Enumerable.Range(0, RemoteProtocol.ChatPageSize + 1)
                    .Select(index => Chat($"Newer {index}")).ToList();
                var dataStore = new DataStore(new AppData { Chats = [.. newer, chat] });
                using var main = new MainViewModel(
                    dataStore, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
                main.ChatVM.CurrentChat = chat;
                using var hub = new RemoteEventHub(dataStore, main, () => []);
                Dispatcher.UIThread.RunJobs();
                var stream = new RecordingStream();
                using var client = hub.AddClient(stream, "read-state-fixture",
                    subscription: new RemoteEventSubscription { IncludeChatList = true, IsForeground = true });
                using var cancellation = new CancellationTokenSource();
                var writer = client.RunAsync(cancellation.Token);
                try
                {
                    Flush(hub);
                    WriteBarrierAndWait(hub, stream);
                    var baseline = stream.Text.Length;
                    var revision = hub.Revision;

                    // This is the actual desktop display path: no save or chat-list rebuild.
                    main.ChatVM.AddDisplayHost();
                    Flush(hub);
                    WriteBarrierAndWait(hub, stream);
                    var readStatus = LastStatus(stream.Text[baseline..]);
                    Assert.Equal(chat.Id, readStatus.ChatId);
                    Assert.False(readStatus.HasUnreadMessages);
                    Assert.False(chat.HasUnreadMessages);
                    Assert.Equal(revision, hub.Revision);
                    Assert.DoesNotContain($"event: {RemoteProtocol.Events.TranscriptInvalidated}", stream.Text[baseline..]);

                    var page = RemoteProjector.BuildChatPage(dataStore, main, 0,
                        RemoteProtocol.ChatPageSize, null, null);
                    Assert.DoesNotContain(page.Groups.SelectMany(group => group.Chats), row => row.Id == chat.Id);
                    Assert.False(RemoteProjector.BuildChat(dataStore, chat, main).HasUnreadMessages);

                    main.ChatVM.RemoveDisplayHost();
                    main.ChatVM.IsBusy = true;
                    chat.HasUnreadMessages = true;
                    Flush(hub);
                    WriteBarrierAndWait(hub, stream);
                    var unreadStatus = LastStatus(stream.Text);
                    Assert.True(unreadStatus.HasUnreadMessages);
                    Assert.True(unreadStatus.IsBusy);

                    main.ChatVM.IsBusy = false;
                    chat.IsSessionActive = false;
                    Flush(hub);
                    WriteBarrierAndWait(hub, stream);
                    foreach (var active in new[] { true, false })
                    {
                        baseline = stream.Text.Length;
                        chat.IsSessionActive = active;
                        Assert.Equal(active, main.ChatVM.IsSessionActive);
                        Flush(hub);
                        WriteBarrierAndWait(hub, stream);

                        var backgroundStatus = LastStatus(stream.Text[baseline..]);
                        Assert.Equal(chat.Id, backgroundStatus.ChatId);
                        Assert.Equal(active, backgroundStatus.IsSessionActive);
                        Assert.False(backgroundStatus.IsBusy);
                        Assert.True(backgroundStatus.HasUnreadMessages);
                        Assert.DoesNotContain(RemoteProjector.BuildChatPage(dataStore, main, 0,
                            RemoteProtocol.ChatPageSize, null, null).Groups.SelectMany(group => group.Chats),
                            row => row.Id == chat.Id);
                    }

                    // What the chat waits on the user for reaches the list too, without opening the chat.
                    baseline = stream.Text.Length;
                    chat.IsAwaitingInput = true;
                    Flush(hub);
                    WriteBarrierAndWait(hub, stream);
                    Assert.True(LastStatus(stream.Text[baseline..]).IsAwaitingInput);
                    Assert.True(RemoteProjector.BuildChat(dataStore, chat, main).IsAwaitingInput);
                    baseline = stream.Text.Length;
                    chat.IsAwaitingInput = false;
                    chat.ReplyAwaitsInput = true;
                    Flush(hub);
                    WriteBarrierAndWait(hub, stream);
                    var replyStatus = LastStatus(stream.Text[baseline..]);
                    Assert.False(replyStatus.IsAwaitingInput);
                    Assert.True(replyStatus.ReplyAwaitsInput);
                    Assert.True(RemoteProjector.BuildChat(dataStore, chat, main).ReplyAwaitsInput);

                    baseline = stream.Text.Length;
                    Flush(hub);
                    WriteBarrierAndWait(hub, stream);
                    Assert.DoesNotContain($"event: {RemoteProtocol.Events.ChatStatus}", stream.Text[baseline..]);
                }
                finally
                {
                    cancellation.Cancel();
                    Pump(writer);
                }
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        }, CancellationToken.None);
        failure?.Throw();

    }

    [Fact]
    public async Task RemovedReplacedAndResetMessages_StopInvalidatingRemoteState()
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;

        await session.Dispatch(() =>
        {
            try
            {
                var chat = Chat("Observed");
                var dataStore = new DataStore(new AppData { Chats = [chat] });
                using var main = new MainViewModel(
                    dataStore,
                    TestCopilot.Shared,
                    new UpdateService(),
                    initializeCopilotOnStartup: false);
                using var hub = new RemoteEventHub(dataStore, main, () => []);
                Dispatcher.UIThread.RunJobs();

                var viewModel = main.ChatVM;
                viewModel.CurrentChat = chat;
                using var client = hub.AddClient(
                    Stream.Null,
                    "test-device",
                    subscription: new RemoteEventSubscription
                    {
                        ChatId = chat.Id,
                        IsForeground = true
                    });
                Dispatcher.UIThread.RunJobs();

                var removed = Message("removed");
                viewModel.Messages.Add(removed);
                var revisionBeforeLiveChange = hub.Revision;
                removed.Content = "live";
                Assert.Equal(revisionBeforeLiveChange + 1, hub.Revision);

                viewModel.Messages.Remove(removed);
                var revisionAfterRemoval = hub.Revision;
                removed.Content = "stale after removal";
                Assert.Equal(revisionAfterRemoval, hub.Revision);

                var replaced = Message("replaced");
                viewModel.Messages.Add(replaced);
                var replacement = Message("replacement");
                viewModel.Messages[^1] = replacement;
                var revisionAfterReplacement = hub.Revision;

                replaced.Content = "stale after replacement";
                Assert.Equal(revisionAfterReplacement, hub.Revision);

                replacement.Content = "live replacement";
                Assert.Equal(revisionAfterReplacement + 1, hub.Revision);

                viewModel.Messages.Clear();
                var revisionAfterReset = hub.Revision;
                replacement.Content = "stale after reset";
                Assert.Equal(revisionAfterReset, hub.Revision);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    [Fact]
    public async Task DetachedSurfaceStreamsStatusDeltasAndTranscriptInvalidation()
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;

        await session.Dispatch(() =>
        {
            DetachedChatWindowRequest? request = null;
            CancellationTokenSource? streamCancellation = null;
            Task? streamTask = null;
            MainViewModel? main = null;
            try
            {
                var mainChat = Chat("Main");
                var detachedChat = Chat("Detached");
                var dataStore = new DataStore(new AppData { Chats = [mainChat, detachedChat] });
                main = new MainViewModel(
                    dataStore,
                    TestCopilot.Shared,
                    new UpdateService(),
                    initializeCopilotOnStartup: false);
                main.ChatVM.CurrentChat = mainChat;
                main.OpenChatWindowRequested += detachedRequest => request = detachedRequest;
                var detach = main.OpenChatInNewWindowCommand.ExecuteAsync(detachedChat);
                Pump(detach);

                Assert.NotNull(request);
                var detached = request.WindowVM.ChatVM;
                using var hub = new RemoteEventHub(
                    dataStore,
                    main,
                    () => [],
                    revisionEpoch: "server-generation-a");
                Dispatcher.UIThread.RunJobs();

                var stream = new RecordingStream();
                var client = hub.AddClient(
                    stream,
                    "test-device",
                    subscription: new RemoteEventSubscription
                    {
                        ChatId = detachedChat.Id,
                        IsForeground = true
                    });
                streamCancellation = new CancellationTokenSource();
                streamTask = client.RunAsync(streamCancellation.Token);

                detached.IsBusy = true;
                detached.IsStreaming = true;
                detached.StatusText = "Detached working";
                var streaming = Message("starting");
                streaming.IsStreaming = true;
                detached.Messages.Add(streaming);
                streaming.Content = "detached delta";

                typeof(RemoteEventHub)
                    .GetMethod("FlushPending", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(hub, null);
                Assert.True(
                    SpinWait.SpinUntil(
                        () => stream.Text.Contains(RemoteProtocol.Events.TranscriptInvalidated, StringComparison.Ordinal),
                        TimeSpan.FromSeconds(2)),
                    stream.Text);

                var wire = stream.Text;
                var chatId = detachedChat.Id.ToString();
                Assert.Contains($"event: {RemoteProtocol.Events.StreamDelta}", wire, StringComparison.Ordinal);
                Assert.Contains($"event: {RemoteProtocol.Events.ChatStatus}", wire, StringComparison.Ordinal);
                Assert.Contains($"event: {RemoteProtocol.Events.TranscriptInvalidated}", wire, StringComparison.Ordinal);
                Assert.Contains(
                    "\"revisionEpoch\":\"server-generation-a\"",
                    wire,
                    StringComparison.Ordinal);
                Assert.Contains(chatId, wire, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("Detached working", wire, StringComparison.Ordinal);
                Assert.Contains("detached delta", wire, StringComparison.Ordinal);
                Assert.Same(mainChat, main.ChatVM.CurrentChat);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                streamCancellation?.Cancel();
                if (streamTask is not null)
                    Pump(streamTask);
                streamCancellation?.Dispose();
                request?.WindowVM.Dispose();
                request?.ReleaseSurface();
                main?.Dispose();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    [Fact]
    public async Task ScopedClientsReceiveOnlyTheirVisibleChatAndVisibleCollections()
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;

        await session.Dispatch(() =>
        {
            DetachedChatWindowRequest? request = null;
            MainViewModel? main = null;
            CancellationTokenSource? cancellation = null;
            Task? mainWriter = null;
            Task? detachedWriter = null;
            try
            {
                var mainChat = Chat("Main");
                var detachedChat = Chat("Detached");
                // Regrouping a running row can send a list update. Keep this activity change
                // in the same date group regardless of the runner's time zone.
                detachedChat.UpdatedAt = new DateTimeOffset(2020, 1, 2, 12, 0, 0, TimeSpan.Zero);
                var dataStore = new DataStore(new AppData { Chats = [mainChat, detachedChat] });
                main = new MainViewModel(
                    dataStore,
                    TestCopilot.Shared,
                    new UpdateService(),
                    initializeCopilotOnStartup: false);
                main.ChatVM.CurrentChat = mainChat;
                main.OpenChatWindowRequested += detachedRequest => request = detachedRequest;
                Pump(main.OpenChatInNewWindowCommand.ExecuteAsync(detachedChat));
                Assert.NotNull(request);
                var detached = request.WindowVM.ChatVM;

                using var hub = new RemoteEventHub(dataStore, main, () => []);
                Dispatcher.UIThread.RunJobs();
                var mainStream = new RecordingStream();
                var detachedStream = new RecordingStream();
                var mainClient = hub.AddClient(
                    mainStream,
                    "main-device",
                    subscription: new RemoteEventSubscription
                    {
                        Generation = 1,
                        ChatId = mainChat.Id,
                        IsForeground = true
                    });
                var detachedClient = hub.AddClient(
                    detachedStream,
                    "detached-device",
                    subscription: new RemoteEventSubscription
                    {
                        Generation = 1,
                        ChatId = detachedChat.Id,
                        IsForeground = true
                    });
                cancellation = new CancellationTokenSource();
                mainWriter = mainClient.RunAsync(cancellation.Token);
                detachedWriter = detachedClient.RunAsync(cancellation.Token);

                detached.IsBusy = true;
                detached.IsStreaming = true;
                var streaming = Message("starting");
                streaming.IsStreaming = true;
                detached.Messages.Add(streaming);
                streaming.Content = "only detached sees this";
                Flush(hub);

                Assert.True(
                    SpinWait.SpinUntil(
                        () => detachedStream.Text.Contains(
                            RemoteProtocol.Events.StreamDelta,
                            StringComparison.Ordinal),
                        TimeSpan.FromSeconds(2)),
                    detachedStream.Text);
                Assert.DoesNotContain(
                    RemoteProtocol.Events.StreamDelta,
                    mainStream.Text,
                    StringComparison.Ordinal);
                Assert.DoesNotContain(
                    RemoteProtocol.Events.TranscriptInvalidated,
                    mainStream.Text,
                    StringComparison.Ordinal);
                Assert.DoesNotContain(
                    $"event: {RemoteProtocol.Events.Chats}",
                    detachedStream.Text,
                    StringComparison.Ordinal);

                var transcriptFramesBeforeDrawer = CountEvent(
                    mainStream.Text,
                    RemoteProtocol.Events.TranscriptInvalidated);
                Pump(hub.UpdateSubscriptionAsync(
                    "main-device",
                    new RemoteEventSubscription
                    {
                        Generation = 2,
                        ChatId = mainChat.Id,
                        IncludeChatList = true,
                        IsForeground = true
                    }));
                WriteBarrierAndWait(hub, mainStream);
                Assert.Equal(
                    transcriptFramesBeforeDrawer,
                    CountEvent(mainStream.Text, RemoteProtocol.Events.TranscriptInvalidated));
                Assert.Equal(0, CountEvent(mainStream.Text, RemoteProtocol.Events.Chats));

                main.ChatVM.IsBusy = true;
                Flush(hub);

                WriteBarrierAndWait(hub, mainStream);
                Assert.Equal(1, CountEvent(mainStream.Text, RemoteProtocol.Events.Chats));
                Assert.DoesNotContain(
                    $"event: {RemoteProtocol.Events.Chats}",
                    detachedStream.Text,
                    StringComparison.Ordinal);

                // A running chat's agent steps move its activity time and preview, but they do not
                // wake a phone that shows the list...
                var chatFramesBeforeHiddenContent = CountEvent(
                    mainStream.Text,
                    RemoteProtocol.Events.Chats);
                detachedChat.UpdatedAt = detachedChat.UpdatedAt.AddMinutes(1);
                detachedChat.Preview = "streamed item changed";
                typeof(RemoteEventHub)
                    .GetMethod("OnChatContentChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(hub, [new ChatContentChange(detachedChat.Id)]);
                Flush(hub);
                WriteBarrierAndWait(hub, mainStream);
                Assert.Equal(
                    chatFramesBeforeHiddenContent,
                    CountEvent(mainStream.Text, RemoteProtocol.Events.Chats));

                // ...its finish does, once...
                detached.IsBusy = false;
                detached.IsStreaming = false;
                Flush(hub);
                WriteBarrierAndWait(hub, mainStream);
                Assert.Equal(
                    chatFramesBeforeHiddenContent + 1,
                    CountEvent(mainStream.Text, RemoteProtocol.Events.Chats));

                // ...and a preview-only change of an idle chat is not a list change either.
                detachedChat.Preview = "another streaming preview";
                typeof(RemoteEventHub)
                    .GetMethod("OnChatContentChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(hub, [new ChatContentChange(detachedChat.Id)]);
                Flush(hub);
                WriteBarrierAndWait(hub, mainStream);
                Assert.Equal(chatFramesBeforeHiddenContent + 1,
                    CountEvent(mainStream.Text, RemoteProtocol.Events.Chats));
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                cancellation?.Cancel();
                if (mainWriter is not null)
                    Pump(mainWriter);
                if (detachedWriter is not null)
                    Pump(detachedWriter);
                cancellation?.Dispose();
                request?.WindowVM.Dispose();
                request?.ReleaseSurface();
                main?.Dispose();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    [Fact]
    public async Task LibraryDedupResetsWhenChangesOccurWithoutSubscribers()
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;

        await session.Dispatch(() =>
        {
            CancellationTokenSource? cancellation = null;
            Task? writer = null;
            MainViewModel? main = null;
            try
            {
                var project = new Project { Name = "Initial" };
                var dataStore = new DataStore(new AppData { Projects = [project] });
                main = new MainViewModel(
                    dataStore,
                    TestCopilot.Shared,
                    new UpdateService(),
                    initializeCopilotOnStartup: false);
                using var hub = new RemoteEventHub(dataStore, main, () => []);
                Dispatcher.UIThread.RunJobs();

                var stream = new RecordingStream();
                var client = hub.AddClient(
                    stream,
                    "test-device",
                    subscription: new RemoteEventSubscription
                    {
                        Generation = 1,
                        IncludeLibrary = true,
                        IsForeground = true
                    });
                cancellation = new CancellationTokenSource();
                writer = client.RunAsync(cancellation.Token);

                project.Name = "Broadcast state";
                MarkLibraryDirtyAndFlush(hub);
                WriteBarrierAndWait(hub, stream);
                Assert.Equal(1, CountEvent(stream.Text, RemoteProtocol.Events.Library));

                Pump(hub.UpdateSubscriptionAsync(
                    "test-device",
                    new RemoteEventSubscription
                    {
                        Generation = 2,
                        IsForeground = true
                    }));
                project.Name = "Fetched while hidden";
                MarkLibraryDirtyAndFlush(hub);

                Pump(hub.UpdateSubscriptionAsync(
                    "test-device",
                    new RemoteEventSubscription
                    {
                        Generation = 3,
                        IncludeLibrary = true,
                        IsForeground = true
                    }));
                project.Name = "Broadcast state";
                MarkLibraryDirtyAndFlush(hub);
                WriteBarrierAndWait(hub, stream);

                Assert.Equal(2, CountEvent(stream.Text, RemoteProtocol.Events.Library));
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                cancellation?.Cancel();
                if (writer is not null)
                    Pump(writer);
                cancellation?.Dispose();
                main?.Dispose();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    [Fact]
    public async Task CompactSubscribersHearOnlyWhenAThoughtsFirstLineIsWhole()
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;

        await session.Dispatch(() =>
        {
            MainViewModel? main = null;
            try
            {
                var chat = Chat("Reasoning");
                var dataStore = new DataStore(new AppData { Chats = [chat] });
                main = new MainViewModel(
                    dataStore,
                    TestCopilot.Shared,
                    new UpdateService(),
                    initializeCopilotOnStartup: false);
                main.ChatVM.CurrentChat = chat;
                using var hub = new RemoteEventHub(dataStore, main, () => []);
                Dispatcher.UIThread.RunJobs();

                using var detailed = hub.AddClient(
                    Stream.Null,
                    "detailed",
                    subscription: new RemoteEventSubscription
                    {
                        ChatId = chat.Id,
                        IsForeground = true
                    });
                using var compact = hub.AddClient(
                    Stream.Null,
                    "compact",
                    subscription: new RemoteEventSubscription
                    {
                        ChatId = chat.Id,
                        CompactTranscript = true,
                        IsForeground = true
                    });
                Dispatcher.UIThread.RunJobs();

                var reasoning = new ChatMessageViewModel(new ChatMessage
                {
                    Role = "reasoning",
                    Content = "",
                    IsStreaming = true
                });
                main.ChatVM.Messages.Add(reasoning);
                var detailedBefore = detailed.QueuedFrames;
                var compactBefore = compact.QueuedFrames;

                reasoning.Content = "private reasoning chunk";

                Assert.Equal(detailedBefore + 1, detailed.QueuedFrames);
                Assert.Equal(compactBefore, compact.QueuedFrames);

                // The card is named by that line, so the phone reads the chat again once, not for every word.
                reasoning.Content += ", all of its first line\n";
                Assert.Equal(compactBefore + 1, compact.QueuedFrames);
                reasoning.Content += "and more\nand more";
                Assert.Equal(compactBefore + 1, compact.QueuedFrames);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                main?.Dispose();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    /// <summary>
    /// A phone can read a chat between a change and its notice. The notice also covers what changed silently after that
    /// read, so the window the phone has must not pass as current.
    /// </summary>
    [Fact]
    public async Task WhatWasReadBeforeANoticeIsOutdatedByIt()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var chat = Chat("At work");
            var store = new DataStore(new AppData { Chats = [chat], Settings = new() { AutoSaveChats = false } });
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
            main.ChatVM.CurrentChat = chat;
            using var hub = new RemoteEventHub(store, main, () => []);
            using var client = hub.AddClient(Stream.Null, "phone", subscription: new RemoteEventSubscription { ChatId = chat.Id, IsForeground = true });
            Dispatcher.UIThread.RunJobs();

            main.ChatVM.Messages.Add(new ChatMessageViewModel(new ChatMessage { Role = "tool", ToolName = "sql", ToolStatus = "Completed" }));
            var read = hub.GetChatVersion(chat.Id);
            Flush(hub);
            Assert.NotEqual(read, hub.GetChatVersion(chat.Id));
        }, CancellationToken.None);
    }

    /// <summary>
    /// Lumi's last words are the turn's answer once it is done, which only its state says. It stops for a moment between
    /// steps too, which is no end.
    /// </summary>
    [Fact]
    public async Task APhoneIsToldOnceLumiIsDone()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var chat = Chat("At work");
            var store = new DataStore(new AppData { Chats = [chat], Settings = new() { AutoSaveChats = false } });
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
            main.ChatVM.CurrentChat = chat;
            main.ChatVM.IsBusy = true;
            using var hub = new RemoteEventHub(store, main, () => []);
            Dispatcher.UIThread.RunJobs();
            var stream = new RecordingStream();
            using var cancellation = new CancellationTokenSource();
            // It connects with the chat already open.
            using var client = hub.AddClient(stream, "phone", subscription: new RemoteEventSubscription
            {
                Generation = 1, IsForeground = true, ChatId = chat.Id, CompactTranscript = true, OpenWork = []
            });
            var writer = client.RunAsync(cancellation.Token);
            try
            {
                Flush(hub);
                var before = Told();
                main.ChatVM.IsBusy = false;
                main.ChatVM.IsBusy = true;
                Flush(hub);
                Assert.Equal(before, Told());
                main.ChatVM.IsBusy = false;
                Flush(hub);
                Assert.Equal(before + 1, Told());
                main.ChatVM.StatusText = "";
                main.ChatVM.StatusText = "Ready";
                Flush(hub);
                Assert.Equal(before + 1, Told());
            }
            finally
            {
                cancellation.Cancel();
                Pump(writer);
            }

            int Told()
            {
                WriteBarrierAndWait(hub, stream);
                return CountEvent(stream.Text, RemoteProtocol.Events.TranscriptInvalidated);
            }
        }, CancellationToken.None);
    }

    /// <summary>A phone told of a thought reads it with its name. Only a name that wasn't whole yet is worth another look.</summary>
    [Theory]
    [InlineData("**Looking around**\n", 1)]
    [InlineData("**Looking", 2)]
    public async Task AThoughtIsToldOfAgainOnlyForANameItLacked(string first, int told)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var chat = Chat("Reasoning");
            var store = new DataStore(new AppData { Chats = [chat], Settings = new() { AutoSaveChats = false } });
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
            main.ChatVM.CurrentChat = chat;
            using var hub = new RemoteEventHub(store, main, () => []);
            Dispatcher.UIThread.RunJobs();
            var stream = new RecordingStream();
            using var cancellation = new CancellationTokenSource();
            using var client = hub.AddClient(stream, "phone", subscription: new RemoteEventSubscription
            {
                Generation = 1, IsForeground = true, ChatId = chat.Id, CompactTranscript = true, OpenWork = []
            });
            var writer = client.RunAsync(cancellation.Token);
            try
            {
                var before = Told();
                var thought = new ChatMessageViewModel(new ChatMessage { Role = "reasoning", Content = first, IsStreaming = true });
                main.ChatVM.Messages.Add(thought);
                Flush(hub);
                Assert.Equal(before + 1, Told());
                thought.Content = "**Looking around**\nThe parser comes first.";
                Assert.Equal(before + told, Told());
            }
            finally
            {
                cancellation.Cancel();
                Pump(writer);
            }

            int Told()
            {
                WriteBarrierAndWait(hub, stream);
                return CountEvent(stream.Text, RemoteProtocol.Events.TranscriptInvalidated);
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// The first words of a command make it something to open. Whatever it prints after them refreshes only a phone
    /// without cards, which has no other way to hear of it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunningCommandWakesAPhoneWithCardsOnlyWithItsFirstWords(bool hasCards)
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;

        await session.Dispatch(() =>
        {
            CancellationTokenSource? cancellation = null;
            Task? writer = null;
            MainViewModel? main = null;
            try
            {
                var chat = Chat("Terminal");
                var toolMessage = new ChatMessage
                {
                    Role = "tool",
                    ToolName = "powershell",
                    ToolCallId = "terminal-1",
                    ToolStatus = "InProgress",
                    Content = """{"command":"dotnet test"}"""
                };
                chat.Messages.Add(toolMessage);
                chat.MessageCount = chat.Messages.Count;
                var dataStore = new DataStore(new AppData { Chats = [chat] });
                main = new MainViewModel(
                    dataStore,
                    TestCopilot.Shared,
                    new UpdateService(),
                    initializeCopilotOnStartup: false);
                main.ChatVM.CurrentChat = chat;
                main.ChatVM.Messages.Add(new ChatMessageViewModel(toolMessage));
                using var hub = new RemoteEventHub(dataStore, main, () => []);
                Dispatcher.UIThread.RunJobs();

                var stream = new RecordingStream();
                var client = hub.AddClient(
                    stream,
                    "compact",
                    subscription: new RemoteEventSubscription
                    {
                        ChatId = chat.Id,
                        CompactTranscript = true,
                        IsForeground = true,
                        OpenWork = hasCards ? [] : null
                    });
                cancellation = new CancellationTokenSource();
                writer = client.RunAsync(cancellation.Token);
                // A phone that needs every update must not make its neighbour read the whole chat on every line.
                using var older = hasCards ? hub.AddClient(Stream.Null, "older", subscription: new RemoteEventSubscription
                {
                    ChatId = chat.Id, CompactTranscript = true, IsForeground = true
                }) : null;
                typeof(RemoteEventHub)
                    .GetMethod(
                        "ReconcileMessageObservers",
                        BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(hub, null);
                var invalidationsBefore = CountEvent(
                    stream.Text,
                    RemoteProtocol.Events.TranscriptInvalidated);

                Print("partial output");
                Assert.Equal("partial output", toolMessage.ToolOutput);
                Assert.Equal(
                    invalidationsBefore + 1,
                    CountEvent(stream.Text, RemoteProtocol.Events.TranscriptInvalidated));
                Print("partial output, and more");
                Assert.Equal(
                    invalidationsBefore + (hasCards ? 1 : 2),
                    CountEvent(stream.Text, RemoteProtocol.Events.TranscriptInvalidated));
                Assert.Equal(0, CountEvent(stream.Text, RemoteProtocol.Events.StreamDelta));
                if (hasCards)
                {
                    // One that opens the console gets what it says by now, and one that was away what it missed.
                    Show(RemoteTranscriptInterest.Latest);
                    Assert.Equal([(-1, "partial output, and more")], Streamed(stream));
                    Show(RemoteTranscriptInterest.Covered);
                    Print("partial output, and more, meanwhile");
                    Assert.Single(Streamed(stream));
                    Show(RemoteTranscriptInterest.Latest);
                    Assert.Equal((24, ", meanwhile"), Streamed(stream)[^1]);
                    // Coming back to nothing new brings nothing.
                    Show(RemoteTranscriptInterest.Covered);
                    Show(RemoteTranscriptInterest.Latest);
                    Assert.Equal(2, Streamed(stream).Count);

                    // One that connects with it open has it at once.
                    var reconnected = new RecordingStream();
                    var again = hub.AddClient(reconnected, "again", subscription: Watching(RemoteTranscriptInterest.Latest));
                    Dispatcher.UIThread.RunJobs();
                    var anotherWriter = again.RunAsync(cancellation.Token);
                    WriteBarrierAndWait(hub, reconnected);
                    Assert.Equal([(-1, "partial output, and more, meanwhile")], Streamed(reconnected));
                    hub.RemoveClient(again);
                    Pump(anotherWriter);
                }

                // Its call ends, and it goes on in the background, where what it prints is no news either.
                toolMessage.ToolStatus = "Completed";
                var runtime = new ChatRuntimeState { Chat = chat };
                ((Dictionary<Guid, ChatRuntimeState>)typeof(ChatViewModel)
                    .GetField("_runtimeStates", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main.ChatVM)!)[chat.Id] = runtime;
                runtime.RunningBackgroundShells["terminal-1"] = DateTimeOffset.Now;
                Print("In the background");
                var beforeTheEnd = CountEvent(stream.Text, RemoteProtocol.Events.TranscriptInvalidated);
                Assert.Equal(invalidationsBefore + (hasCards ? 1 : 3), beforeTheEnd);
                // Its end is news to every phone, whatever it said since that nobody announced.
                toolMessage.ToolOutput = "Done";
                runtime.RunningBackgroundShells.Clear();
                main.ChatVM.Messages[^1].NotifyToolDetailsChanged();
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                Assert.Equal(beforeTheEnd + 1, CountEvent(stream.Text, RemoteProtocol.Events.TranscriptInvalidated));

                RemoteEventSubscription Watching(RemoteTranscriptInterest interest) => new()
                {
                    ChatId = chat.Id,
                    CompactTranscript = true,
                    IsForeground = true,
                    TranscriptInterest = interest,
                    OpenWork = ["terminal:terminal-1"]
                };

                void Show(RemoteTranscriptInterest interest)
                {
                    Pump(hub.UpdateSubscriptionAsync("compact", Watching(interest)));
                    WriteBarrierAndWait(hub, stream);
                }

                static List<(int Offset, string Text)> Streamed(RecordingStream to) => to.Text.Split("event: " + RemoteProtocol.Events.StreamDelta)[1..]
                    .Select(frame => JsonSerializer.Deserialize(
                        frame.Split("data: ")[1].Split('\n')[0], RemoteJsonContext.Default.RemoteStreamDelta)!)
                    .Select(delta => (delta.Offset, delta.Text)).ToList();

                void Print(string output)
                {
                    typeof(ChatViewModel)
                        .GetMethod(
                            "ApplyTerminalOutputAndNotify",
                            BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(main.ChatVM, [chat, "terminal-1", output, true]);
                    Flush(hub);
                    WriteBarrierAndWait(hub, stream);
                }
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                cancellation?.Cancel();
                if (writer is not null)
                    Pump(writer);
                cancellation?.Dispose();
                main?.Dispose();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    [Fact]
    public async Task SessionOnlyChangesPublishReadyStatusAndChatListUpdates()
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;

        await session.Dispatch(() =>
        {
            CancellationTokenSource? cancellation = null;
            Task? writer = null;
            MainViewModel? main = null;
            try
            {
                var chat = Chat("Ready background session");
                var dataStore = new DataStore(new AppData { Chats = [chat] });
                main = new MainViewModel(
                    dataStore,
                    TestCopilot.Shared,
                    new UpdateService(),
                    initializeCopilotOnStartup: false);
                main.ChatVM.CurrentChat = chat;
                using var hub = new RemoteEventHub(dataStore, main, () => []);
                Dispatcher.UIThread.RunJobs();

                var stream = new RecordingStream();
                var client = hub.AddClient(
                    stream,
                    "session-observer",
                    subscription: new RemoteEventSubscription
                    {
                        ChatId = chat.Id,
                        IncludeChatList = true,
                        IsForeground = true
                    });
                cancellation = new CancellationTokenSource();
                writer = client.RunAsync(cancellation.Token);
                Flush(hub);
                WriteBarrierAndWait(hub, stream);

                foreach (var active in new[] { true, false })
                {
                    var before = stream.Text.Length;
                    main.ChatVM.IsSessionActive = active;
                    Assert.False(main.ChatVM.IsBusy);
                    Flush(hub);
                    WriteBarrierAndWait(hub, stream);

                    var update = stream.Text[before..];
                    Assert.Equal(1, CountEvent(update, RemoteProtocol.Events.ChatStatus));
                    Assert.Equal(1, CountEvent(update, RemoteProtocol.Events.Chats));
                    Assert.Contains($"\"isSessionActive\":{(active ? "true" : "false")}", update);
                    Assert.Contains("\"isBusy\":false", update);
                    Assert.Contains("\"isRunning\":false", update);
                }
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                cancellation?.Cancel();
                if (writer is not null)
                    Pump(writer);
                cancellation?.Dispose();
                main?.Dispose();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    [Fact]
    public async Task BackgroundSubscriptionStaysQuietAndForegroundReturnPings()
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(() =>
        {
            CancellationTokenSource? cancellation = null;
            Task? writer = null;
            MainViewModel? main = null;
            try
            {
                var chat = Chat("Resume on the same stream");
                var dataStore = new DataStore(new AppData { Chats = [chat] });
                main = new MainViewModel(
                    dataStore,
                    TestCopilot.Shared,
                    new UpdateService(),
                    initializeCopilotOnStartup: false);
                main.ChatVM.CurrentChat = chat;
                using var hub = new RemoteEventHub(dataStore, main, () => []);
                Dispatcher.UIThread.RunJobs();

                var stream = new RecordingStream();
                var client = hub.AddClient(
                    stream,
                    "phone",
                    subscription: new RemoteEventSubscription
                    {
                        Generation = 1,
                        ChatId = chat.Id,
                        IsForeground = true
                    });
                cancellation = new CancellationTokenSource();
                writer = client.RunAsync(cancellation.Token);
                Flush(hub);
                WriteBarrierAndWait(hub, stream);

                Pump(hub.UpdateSubscriptionAsync("phone", new RemoteEventSubscription
                {
                    Generation = 2,
                    ChatId = chat.Id,
                    IsForeground = false
                }));
                var background = stream.Text.Length;
                main.ChatVM.StatusText = "Working while the phone is away";
                main.ChatVM.IsBusy = true;
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var quiet = stream.Text[background..];
                Assert.Equal(0, CountEvent(quiet, RemoteProtocol.Events.ChatStatus));
                Assert.Equal(0, CountEvent(quiet, RemoteProtocol.Events.Ping));

                var returned = stream.Text.Length;
                Pump(hub.UpdateSubscriptionAsync("phone", new RemoteEventSubscription
                {
                    Generation = 3,
                    ChatId = chat.Id,
                    IsForeground = true
                }));
                WriteBarrierAndWait(hub, stream);
                var resumed = stream.Text[returned..];
                Assert.Equal(1, CountEvent(resumed, RemoteProtocol.Events.Ping));
                Assert.Equal(1, CountEvent(resumed, RemoteProtocol.Events.ChatStatus));
                Assert.Contains("Working while the phone is away", resumed);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                cancellation?.Cancel();
                if (writer is not null)
                    Pump(writer);
                cancellation?.Dispose();
                main?.Dispose();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    [Fact]
    public async Task APhoneReturningOnItsKeptStreamCatchesUpOnWhatItMissed()
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(() =>
        {
            CancellationTokenSource? cancellation = null;
            Task? writer = null;
            MainViewModel? main = null;
            try
            {
                var chat = Chat("Away and back");
                var dataStore = new DataStore(new AppData { Chats = [chat] });
                main = new MainViewModel(
                    dataStore,
                    TestCopilot.Shared,
                    new UpdateService(),
                    initializeCopilotOnStartup: false);
                main.ChatVM.CurrentChat = chat;
                using var hub = new RemoteEventHub(dataStore, main, () => []);
                Dispatcher.UIThread.RunJobs();

                var stream = new RecordingStream();
                var phone = hub.AddClient(stream, "phone", subscription: new RemoteEventSubscription
                {
                    Generation = 1,
                    ChatId = chat.Id,
                    IsForeground = true
                });
                // Another phone on the new-chat screen keeps catalog pushes flowing.
                hub.AddClient(new RecordingStream(), "other-phone", subscription: new RemoteEventSubscription
                {
                    Generation = 1,
                    IsForeground = true
                });
                cancellation = new CancellationTokenSource();
                writer = phone.RunAsync(cancellation.Token);
                Flush(hub);
                WriteBarrierAndWait(hub, stream);

                Pump(hub.UpdateSubscriptionAsync("phone", new RemoteEventSubscription
                {
                    Generation = 2,
                    ChatId = chat.Id,
                    IsForeground = false
                }));
                var away = stream.Text.Length;
                main.ConnectionStatus = "Copilot is ready";
                hub.MarkLibraryDirty();
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var quiet = stream.Text[away..];
                Assert.Equal(0, CountEvent(quiet, RemoteProtocol.Events.Connection));
                Assert.Equal(0, CountEvent(quiet, RemoteProtocol.Events.Snapshot));

                var back = stream.Text.Length;
                Pump(hub.UpdateSubscriptionAsync("phone", new RemoteEventSubscription
                {
                    Generation = 3,
                    ChatId = chat.Id,
                    IsForeground = true
                }));
                WriteBarrierAndWait(hub, stream);
                var resumed = stream.Text[back..];
                Assert.Equal(1, CountEvent(resumed, RemoteProtocol.Events.Connection));
                Assert.Contains("Copilot is ready", resumed);
                Assert.Equal(1, CountEvent(resumed, RemoteProtocol.Events.Snapshot));

                // A return with nothing missed costs only the tiny connection state.
                Pump(hub.UpdateSubscriptionAsync("phone", new RemoteEventSubscription
                {
                    Generation = 4,
                    ChatId = chat.Id,
                    IsForeground = false
                }));
                var again = stream.Text.Length;
                Pump(hub.UpdateSubscriptionAsync("phone", new RemoteEventSubscription
                {
                    Generation = 5,
                    ChatId = chat.Id,
                    IsForeground = true
                }));
                WriteBarrierAndWait(hub, stream);
                var quickReturn = stream.Text[again..];
                Assert.Equal(1, CountEvent(quickReturn, RemoteProtocol.Events.Connection));
                Assert.Equal(0, CountEvent(quickReturn, RemoteProtocol.Events.Snapshot));
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                cancellation?.Cancel();
                if (writer is not null)
                    Pump(writer);
                cancellation?.Dispose();
                main?.Dispose();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    [Fact]
    public async Task ALibraryChangeWhileEveryPhoneIsAwayIsCaughtUpOnReturn()
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(() =>
        {
            CancellationTokenSource? cancellation = null;
            Task? writer = null;
            MainViewModel? main = null;
            try
            {
                // The desktop has a chat open; that is independent of the phone's screen.
                var chat = Chat("Open on the desktop");
                var dataStore = new DataStore(new AppData { Chats = [chat] });
                main = new MainViewModel(
                    dataStore,
                    TestCopilot.Shared,
                    new UpdateService(),
                    initializeCopilotOnStartup: false);
                main.ChatVM.CurrentChat = chat;
                using var hub = new RemoteEventHub(dataStore, main, () => []);
                Dispatcher.UIThread.RunJobs();

                // The only phone sits on the new-chat screen, whose setups come from the library.
                var stream = new RecordingStream();
                var phone = hub.AddClient(stream, "phone", subscription: new RemoteEventSubscription
                {
                    Generation = 1,
                    IsForeground = true
                });
                cancellation = new CancellationTokenSource();
                writer = phone.RunAsync(cancellation.Token);
                Pump(hub.UpdateSubscriptionAsync("phone", new RemoteEventSubscription
                {
                    Generation = 2,
                    IsForeground = false
                }));

                hub.MarkLibraryDirty();
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var back = stream.Text.Length;
                Pump(hub.UpdateSubscriptionAsync("phone", new RemoteEventSubscription
                {
                    Generation = 3,
                    IsForeground = true
                }));
                WriteBarrierAndWait(hub, stream);

                Assert.Equal(1, CountEvent(stream.Text[back..], RemoteProtocol.Events.Snapshot));
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                cancellation?.Cancel();
                if (writer is not null)
                    Pump(writer);
                cancellation?.Dispose();
                main?.Dispose();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    /// <summary>
    /// A pin changes every phone's picker, so it reaches a phone with a chat open too, which the
    /// new-chat setups never reach; a save that leaves the pins alone sends that phone nothing.
    /// </summary>
    [Fact]
    public async Task APinChangeReachesAPhoneWithAChatOpen()
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(() =>
        {
            CancellationTokenSource? cancellation = null;
            Task? writer = null;
            MainViewModel? main = null;
            try
            {
                var chat = Chat("Open on the phone");
                var dataStore = new DataStore(new AppData { Chats = [chat] });
                main = new MainViewModel(
                    dataStore,
                    TestCopilot.Shared,
                    new UpdateService(),
                    initializeCopilotOnStartup: false);
                using var hub = new RemoteEventHub(dataStore, main, () => ["gpt-5.4", "claude-opus-5"]);
                Dispatcher.UIThread.RunJobs();

                var stream = new RecordingStream();
                var phone = hub.AddClient(stream, "phone", subscription: new RemoteEventSubscription
                {
                    Generation = 1,
                    ChatId = chat.Id,
                    IsForeground = true
                });
                cancellation = new CancellationTokenSource();
                writer = phone.RunAsync(cancellation.Token);
                Flush(hub);
                WriteBarrierAndWait(hub, stream);

                var unchanged = stream.Text.Length;
                Pump(dataStore.SaveAsync());
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                Assert.Equal(0, CountEvent(stream.Text[unchanged..], RemoteProtocol.Events.Snapshot));

                var pinned = stream.Text.Length;
                dataStore.Data.Settings.FavoriteModelIds.Add("claude-opus-5");
                Pump(dataStore.SaveAsync());
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var pushed = stream.Text[pinned..];
                Assert.Equal(1, CountEvent(pushed, RemoteProtocol.Events.Snapshot));
                Assert.Contains("\"model\":\"claude-opus-5\"", pushed);
                Assert.Contains("\"isPinned\":true", pushed);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                cancellation?.Cancel();
                if (writer is not null)
                    Pump(writer);
                cancellation?.Dispose();
                main?.Dispose();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    /// <summary>
    /// The new chat lists the chats that need the user. A question asked or answered changes that list without saving
    /// the chat index, so the phone on the new chat hears it again; a moment that leaves the list alone sends nothing.
    /// </summary>
    [Fact]
    public async Task AQuestionAskedOrAnsweredReachesThePhoneOnTheNewChat()
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(() =>
        {
            CancellationTokenSource? cancellation = null;
            Task? writer = null;
            MainViewModel? main = null;
            try
            {
                var chat = Chat("Crash triage");
                var dataStore = new DataStore(new AppData { Chats = [chat] });
                main = new MainViewModel(
                    dataStore,
                    TestCopilot.Shared,
                    new UpdateService(),
                    initializeCopilotOnStartup: false);
                using var hub = new RemoteEventHub(dataStore, main, () => []);
                Dispatcher.UIThread.RunJobs();

                var stream = new RecordingStream();
                var phone = hub.AddClient(stream, "phone", subscription: new RemoteEventSubscription
                {
                    Generation = 1,
                    IsForeground = true
                });
                cancellation = new CancellationTokenSource();
                writer = phone.RunAsync(cancellation.Token);
                Flush(hub);
                WriteBarrierAndWait(hub, stream);

                var unchanged = stream.Text.Length;
                main.ChatEvents.PublishAttention(new ChatAttention(chat.Id, ChatAttentionKind.Reply, "Done."));
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                Assert.Equal(0, CountEvent(stream.Text[unchanged..], RemoteProtocol.Events.Snapshot));

                var asked = stream.Text.Length;
                chat.IsAwaitingInput = true;
                main.ChatEvents.PublishAttention(new ChatAttention(chat.Id, ChatAttentionKind.Question, "Which build?", "q1"));
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var waiting = stream.Text[asked..];
                Assert.Equal(1, CountEvent(waiting, RemoteProtocol.Events.Snapshot));
                Assert.Contains("\"needsYouCount\":1", waiting);
                Assert.Contains("Crash triage", waiting);

                var answered = stream.Text.Length;
                chat.IsAwaitingInput = false;
                main.ChatEvents.ResolveAttention(chat.Id, "q1");
                Flush(hub);
                WriteBarrierAndWait(hub, stream);
                var settled = stream.Text[answered..];
                Assert.Equal(1, CountEvent(settled, RemoteProtocol.Events.Snapshot));
                Assert.Contains("\"needsYouCount\":0", settled);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                cancellation?.Cancel();
                if (writer is not null)
                    Pump(writer);
                cancellation?.Dispose();
                main?.Dispose();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    [Fact]
    public async Task KeepAliveClosesBackgroundStreamsThePhoneAbandoned()
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(() =>
        {
            MainViewModel? main = null;
            try
            {
                var time = new ManualTimeProvider();
                var dataStore = new DataStore(new AppData());
                main = new MainViewModel(
                    dataStore,
                    TestCopilot.Shared,
                    new UpdateService(),
                    initializeCopilotOnStartup: false);
                using var hub = new RemoteEventHub(dataStore, main, () => [], time: time);
                Dispatcher.UIThread.RunJobs();

                var live = hub.AddClient(new RecordingStream(), "phone", subscription: new RemoteEventSubscription
                {
                    Generation = 1,
                    IsForeground = true
                });
                hub.AddClient(new RecordingStream(), "killed-phone", subscription: new RemoteEventSubscription
                {
                    Generation = 1,
                    IsForeground = true
                });
                // The app went to the background, then was killed before it closed its stream. The
                // desktop writes nothing to background streams, so no failed write will ever reveal it.
                Pump(hub.UpdateSubscriptionAsync("killed-phone", new RemoteEventSubscription
                {
                    Generation = 2,
                    IsForeground = false
                }));

                time.Advance(TimeSpan.FromMinutes(1));
                Assert.Equal(2, hub.ClientCount);
                Assert.Equal(1, live.QueuedFrames);

                time.Advance(TimeSpan.FromMinutes(1));
                Assert.Equal(1, hub.ClientCount);
                Assert.Equal(1, live.QueuedFrames);
                Dispatcher.UIThread.RunJobs();
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                main?.Dispose();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    [Fact]
    public async Task ARunningChatsAgentStepsDoNotWakeAPhoneThatShowsTheList()
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(() =>
        {
            CancellationTokenSource? cancellation = null;
            var writers = new List<Task>();
            MainViewModel? main = null;
            try
            {
                var open = Chat("Open on the PC");
                var background = Chat("Agent working in the background");
                var dataStore = new DataStore(new AppData { Chats = [open, background] });
                main = new MainViewModel(
                    dataStore,
                    TestCopilot.Shared,
                    new UpdateService(),
                    initializeCopilotOnStartup: false);
                main.ChatVM.CurrentChat = open;
                using var hub = new RemoteEventHub(dataStore, main, () => []);
                Dispatcher.UIThread.RunJobs();

                var phoneStream = new RecordingStream();
                var olderStream = new RecordingStream();
                var phone = hub.AddClient(phoneStream, "phone", subscription: new RemoteEventSubscription
                {
                    Generation = 1,
                    IncludeChatList = true,
                    IsForeground = true,
                    ChatRowPatches = true,
                    CompactStatus = true
                });
                var older = hub.AddClient(olderStream, "older-phone", subscription: new RemoteEventSubscription
                {
                    Generation = 1,
                    IncludeChatList = true,
                    IsForeground = true
                });
                cancellation = new CancellationTokenSource();
                writers.Add(phone.RunAsync(cancellation.Token));
                writers.Add(older.RunAsync(cancellation.Token));
                Flush(hub);
                WriteBarrierAndWait(hub, phoneStream);
                WriteBarrierAndWait(hub, olderStream);

                (string Phone, string Older) Since((int Phone, int Older) mark)
                {
                    Flush(hub);
                    WriteBarrierAndWait(hub, phoneStream);
                    WriteBarrierAndWait(hub, olderStream);
                    return (phoneStream.Text[mark.Phone..], olderStream.Text[mark.Older..]);
                }

                // The run starts: both phones hear about it once.
                var mark = (phoneStream.Text.Length, olderStream.Text.Length);
                background.UpdatedAt = DateTimeOffset.Now;
                background.IsRunning = true;
                var started = Since(mark);
                Assert.Equal(1, CountEvent(started.Phone, RemoteProtocol.Events.Chats));
                Assert.Equal(1, CountEvent(started.Phone, RemoteProtocol.Events.ChatStatus));
                Assert.Equal(1, CountEvent(started.Older, RemoteProtocol.Events.Chats));

                // Every agent step drops and restores the running flag and saves the chat, which
                // moves its activity time, preview and message count. None of it reaches a phone.
                for (var step = 1; step <= 3; step++)
                {
                    mark = (phoneStream.Text.Length, olderStream.Text.Length);
                    background.IsRunning = false;
                    background.IsRunning = true;
                    background.Messages.Add(new ChatMessage { Role = "assistant", Content = $"Step {step} done" });
                    background.UpdatedAt = DateTimeOffset.Now.AddSeconds(step);
                    typeof(RemoteEventHub)
                        .GetMethod("OnChatContentChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(hub, [new ChatContentChange(background.Id)]);
                    var quiet = Since(mark);
                    Assert.Equal(0, CountEvent(quiet.Phone, RemoteProtocol.Events.Chats));
                    Assert.Equal(0, CountEvent(quiet.Phone, RemoteProtocol.Events.ChatStatus));
                    Assert.Equal(0, CountEvent(quiet.Older, RemoteProtocol.Events.Chats));
                    Assert.Equal(0, CountEvent(quiet.Older, RemoteProtocol.Events.ChatStatus));
                }

                // The run finishes with an unread reply: one update each, showing where it ended.
                mark = (phoneStream.Text.Length, olderStream.Text.Length);
                background.IsRunning = false;
                background.HasUnreadMessages = true;
                var finished = Since(mark);
                Assert.Equal(1, CountEvent(finished.Phone, RemoteProtocol.Events.Chats));
                Assert.Equal(1, CountEvent(finished.Phone, RemoteProtocol.Events.ChatStatus));
                Assert.Contains("Step 3 done", finished.Phone);
                Assert.Equal(1, CountEvent(finished.Older, RemoteProtocol.Events.Chats));
                Assert.Contains("Step 3 done", finished.Older);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                cancellation?.Cancel();
                foreach (var writer in writers)
                    Pump(writer);
                cancellation?.Dispose();
                main?.Dispose();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    [Fact]
    public async Task CompactStatusPhonesStopReceivingAnUnchangedPlan()
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(() =>
        {
            CancellationTokenSource? cancellation = null;
            var writers = new List<Task>();
            MainViewModel? main = null;
            try
            {
                var chat = Chat("Plan heavy chat");
                var dataStore = new DataStore(new AppData { Chats = [chat] });
                main = new MainViewModel(
                    dataStore,
                    TestCopilot.Shared,
                    new UpdateService(),
                    initializeCopilotOnStartup: false);
                main.ChatVM.CurrentChat = chat;
                main.ChatVM.PlanContent = "1. Read the code\n2. Fix the race\n3. Prove it";
                using var hub = new RemoteEventHub(dataStore, main, () => []);
                Dispatcher.UIThread.RunJobs();

                var compactStream = new RecordingStream();
                var legacyStream = new RecordingStream();
                cancellation = new CancellationTokenSource();
                writers.Add(hub.AddClient(compactStream, "new-phone", subscription: new RemoteEventSubscription
                {
                    Generation = 1,
                    ChatId = chat.Id,
                    IsForeground = true,
                    CompactStatus = true
                }).RunAsync(cancellation.Token));
                writers.Add(hub.AddClient(legacyStream, "old-phone", subscription: new RemoteEventSubscription
                {
                    Generation = 1,
                    ChatId = chat.Id,
                    IsForeground = true
                }).RunAsync(cancellation.Token));
                Flush(hub);
                WriteBarrierAndWait(hub, compactStream);

                RemoteChatStatus LastStatus(RecordingStream stream)
                {
                    WriteBarrierAndWait(hub, stream);
                    var json = stream.Text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
                        .Last(frame => frame.StartsWith($"event: {RemoteProtocol.Events.ChatStatus}\n", StringComparison.Ordinal))
                        .Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
                    return JsonSerializer.Deserialize(json, RemoteJsonContext.Default.RemoteChatStatus)!;
                }

                main.ChatVM.StatusText = "First";
                Flush(hub);
                var first = LastStatus(compactStream);
                Assert.Contains("Fix the race", first.PlanContent);
                Assert.False(first.IsPlanOmitted);

                main.ChatVM.StatusText = "Second";
                Flush(hub);
                var second = LastStatus(compactStream);
                Assert.Equal("Second", second.StatusText);
                Assert.Null(second.PlanContent);
                Assert.True(second.IsPlanOmitted);
                Assert.False(second.HasComposerCatalogs);
                var legacy = LastStatus(legacyStream);
                Assert.Equal("Second", legacy.StatusText);
                Assert.Contains("Fix the race", legacy.PlanContent);

                main.ChatVM.PlanContent = "1. Ship it";
                Flush(hub);
                var changed = LastStatus(compactStream);
                Assert.Equal("1. Ship it", changed.PlanContent);
                Assert.False(changed.IsPlanOmitted);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                cancellation?.Cancel();
                foreach (var writer in writers)
                    Pump(writer);
                cancellation?.Dispose();
                main?.Dispose();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    private static void Flush(RemoteEventHub hub) =>
        typeof(RemoteEventHub)
            .GetMethod("FlushPending", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(hub, null);

    private static RemoteChatStatus LastStatus(string wire)
    {
        var statusFrame = wire.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Last(frame => frame.StartsWith($"event: {RemoteProtocol.Events.ChatStatus}\n", StringComparison.Ordinal));
        var json = statusFrame.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
        return JsonSerializer.Deserialize(json, RemoteJsonContext.Default.RemoteChatStatus)!;
    }

    private static void MarkLibraryDirtyAndFlush(RemoteEventHub hub)
    {
        typeof(RemoteEventHub)
            .GetField("_libraryDirty", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(hub, true);
        Flush(hub);
    }

    private static void WriteBarrierAndWait(RemoteEventHub hub, RecordingStream stream)
    {
        var eventName = $"test-barrier-{Guid.NewGuid():N}";
        hub.Broadcast(new RemoteEventFrame(eventName, "{}"));
        Assert.True(
            SpinWait.SpinUntil(
                () => stream.Text.Contains($"event: {eventName}", StringComparison.Ordinal),
                TimeSpan.FromSeconds(2)),
            stream.Text);
    }

    private static int CountEvent(string wire, string eventName) =>
        wire.Split($"event: {eventName}", StringSplitOptions.None).Length - 1;

    private static ChatMessageViewModel Message(string content) =>
        new(new ChatMessage
        {
            Role = "assistant",
            Content = content,
            Timestamp = DateTimeOffset.UtcNow
        });

    private static Chat Chat(string title)
    {
        var chat = new Chat { Title = title };
        chat.Messages.Add(new ChatMessage { Role = "user", Content = title });
        chat.MessageCount = 1;
        return chat;
    }

    private static void Pump(Task task)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!task.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The headless UI operation did not complete.");
            Thread.Sleep(1);
        }

        task.GetAwaiter().GetResult();
    }

    private sealed class RecordingStream : Stream
    {
        private readonly object _gate = new();
        private readonly StringBuilder _text = new();

        public string Text
        {
            get
            {
                lock (_gate)
                    return _text.ToString();
            }
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_gate)
                _text.Append(Encoding.UTF8.GetString(buffer, offset, count));
        }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            lock (_gate)
                _text.Append(Encoding.UTF8.GetString(buffer.Span));
            return ValueTask.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
