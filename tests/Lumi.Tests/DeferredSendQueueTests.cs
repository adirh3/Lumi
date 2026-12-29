using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.Services.Storage;
using Lumi.ViewModels;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using StreamJsonRpc;
using Xunit;

using ChatMessage = Lumi.Models.ChatMessage;
using JsonRpc = StreamJsonRpc.JsonRpc;

#pragma warning disable GHCP001 // Exercise the SDK's typed abort contract.

namespace Lumi.Tests;

/// <summary>
/// Regression tests for the deferred-send queue ("I sent a message while the chat was running and
/// nothing happened; clicking Stop sent it"). A send that arrives while the chat is busy but has no
/// steerable live turn is deferred instead of delivered. That queue used to be drained ONLY by the
/// Stop button, could silently overwrite an earlier deferred message, clobbered the chat's draft when
/// it was handed back — and, worst of all, showed the user nothing at all while the message waited.
/// These tests pin the queue's contract: the message is visible the instant it is sent, FIFO, never
/// lossy, re-deferred while the chat is still running, delivered exactly once, and clearly flagged as
/// undelivered when it can no longer be sent.
/// </summary>
[Collection("Headless UI")]
public sealed partial class DeferredSendQueueTests
{
    [Fact]
    public void ByokSteeringSignature_MatchesCapabilitiesAndRejectsChanges()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        var endpoint = new ByokEndpoint
        {
            Id = "endpoint",
            Name = "Test endpoint",
            BaseUrl = "http://localhost:11434/v1",
            ProviderType = "openai",
            ApiKeyMode = ByokApiKeyMode.None
        };
        var model = new ByokModel
        {
            Id = "model",
            EndpointId = endpoint.Id,
            ModelId = "wire-model",
            DisplayName = "Test model",
            SupportsReasoningEffort = true,
            SupportedReasoningEfforts = ["low", "high"],
            DefaultContextWindowTokens = 256_000,
            LongContextWindowTokens = 640_000
        };
        host.DataStore.Data.Settings.ByokEndpoints.Add(endpoint);
        host.DataStore.Data.Settings.ByokModels.Add(model);
        host.Chat.LastModelUsed = ByokConfigHelper.BuildModelToken(model);
        host.AttachSession(rpc);
        host.RecordCatalogState();

        Assert.True(host.IsSessionReadyForUse());

        model.LongContextWindowTokens = 800_000;
        host.ViewModel.OnByokConfigurationChanged();
        Assert.False(host.IsSessionReadyForUse());
    }

    [Fact]
    public void QueueBusySendPrompt_ShowsTheMessageImmediately_AsQueued()
    {
        using var host = DeferredSendHost.Create();

        host.QueuePrompt("sent while busy");

        // The reported bug: this used to be invisible until the user hit Stop.
        var message = Assert.Single(host.Chat.Messages);
        Assert.Equal("sent while busy", message.Content);
        Assert.Equal("user", message.Role);

        var bubble = Assert.Single(host.ViewModel.Messages);
        Assert.Equal(MessageSteerState.Queued, bubble.SteerState);
        Assert.True(bubble.HasSteerBadge);
        Assert.True(bubble.IsSteerInProgress);
    }

    [Fact]
    public void QueueBusySendPrompt_PreservesRemoteAuthor()
    {
        using var host = DeferredSendHost.Create();

        host.QueuePrompt("sent from the phone", authorOverride: "Lumi Mobile");

        Assert.Equal("Lumi Mobile", Assert.Single(host.Chat.Messages).Author);
    }

    [Fact]
    public void QueueBusySendPrompt_KeepsEveryPrompt_InOrder()
    {
        using var host = DeferredSendHost.Create();

        host.QueuePrompt("first");
        host.QueuePrompt("second");

        // The old single-slot dictionary dropped "first" on the floor.
        Assert.Equal(["first", "second"], host.QueuedPrompts());
        Assert.Equal(["first", "second"], host.Chat.Messages.Select(m => m.Content));
    }

    [Fact]
    public void QueueBusySendPrompt_IgnoresBlankPrompts()
    {
        using var host = DeferredSendHost.Create();

        host.QueuePrompt("   ");

        Assert.Empty(host.QueuedPrompts());
        Assert.Empty(host.Chat.Messages);
    }

    [Fact]
    public void QueuedAttachmentPaths_BuildTheSdkMessageOptionsPayload()
    {
        var oldAttachment = Path.Combine("C:\\attachments", "old.txt");
        var options = new MessageOptions { Prompt = "queued" };
        var attachments = ChatViewModel.BuildUserMessageAttachments([oldAttachment]);

        ChatViewModel.ApplyMessageAttachments(options, attachments);

        var attachment = Assert.IsType<AttachmentFile>(Assert.Single(options.Attachments!));
        Assert.Equal(oldAttachment, attachment.Path);
        Assert.Equal("old.txt", attachment.DisplayName);
    }

    [Fact]
    public void QueuedSend_UsesItsOwnAttachment_AndPreservesANewerComposerAttachment()
    {
        using var host = DeferredSendHost.Create();
        var oldAttachment = Path.Combine("C:\\attachments", "old.txt");
        var newAttachment = Path.Combine("C:\\attachments", "new.txt");

        host.ViewModel.AddAttachment(oldAttachment);
        host.QueuePrompt("queued");
        host.ViewModel.AddAttachment(newAttachment);

        var queuedMessage = Assert.Single(host.Chat.Messages);
        var options = host.BuildQueuedSendOptions(queuedMessage);
        var attachment = Assert.IsType<AttachmentFile>(Assert.Single(options.Attachments!));

        Assert.Equal(oldAttachment, queuedMessage.Attachments.Single());
        Assert.Equal(oldAttachment, attachment.Path);
        Assert.Equal([newAttachment], host.ViewModel.PendingAttachments);
        Assert.Single(host.ViewModel.PendingAttachmentItems);
    }

    private static BackgroundJob FollowDelegatedChat(Chat companion, Chat source) => new()
    {
        ChatId = companion.Id, SourceChatId = source.Id, Name = "Report back",
        TriggerType = BackgroundJobTriggerTypes.ChatEvent, ChatEventTypes = [ChatLifecycleEventTypes.Idle],
        Prompt = Services.MyLumi.MyLumiPrompt.BuildReportBackCue(source.Title, source.Id),
        IsTemporary = true
    };

    [Fact]
    public async Task BackgroundInbox_MyLumiAcceptsChatInputsBehindTheUserWithoutSteering()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            Loc.Load("en");
            await using var connection = new TestCopilot.SimulatedConnection();
            var chat = new Chat { Title = "Pixel", IsCompanion = true };
            var source = new Chat { Title = "Calendar" };
            var other = new Chat { Title = "Dinner" };
            var store = DeferredSendHost.CreateStore(chat);
            store.Data.Chats.AddRange([source, other]);
            store.Data.Settings.MyLumi.Enabled = true;
            store.Data.Settings.MyLumi.ChatId = chat.Id;
            store.Data.Settings.SuggestFollowUps = false;
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry, static (vm, target) =>
            {
                vm.CurrentChat = target;
                return Task.CompletedTask;
            });
            var vm = await sessions.AcquireChatAsync(chat);
            using var jobs = new BackgroundJobService(store, registry, sessions);
            using var rpc = new AbortRpc();
            var host = new DeferredSendHost(vm, chat);
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            vm.PromptText = "My draft";
            Task<string> Tell(string action, Chat sender, string text) =>
                sessions.OrchestrationService.ManageChatsAsync(action, chat.Id.ToString(), message: text, sourceChatId: sender.Id);

            Assert.Contains("Queued", await Tell("send", source, "Free after seven"));
            Assert.True(vm.QueueExternalMessage(chat, "Keep it local", "Lumi Mobile"));
            Assert.Contains("Queued", await Tell("steer", other, "Two tables available"));
            Assert.Contains("Queued", await Tell("queue", other, "One is outside"));
            var follow = FollowDelegatedChat(chat, source);
            store.AddBackgroundJob(follow);
            var finished = new ChatLifecycleEvent(source.Id, source.Title, ChatLifecycleEventTypes.Idle, DateTimeOffset.Now);
            var delivery = jobs.DispatchChatEventAsync(finished);
            await WaitUntilAsync(() => follow.LastRunStatus == BackgroundJobRunStatuses.Waiting);
            Assert.Empty(rpc.SentMessages);
            Assert.Equal("Keep it local", Assert.Single(vm.GetWaitingSends(chat.Id)).Content);
            Assert.Equal("My draft", vm.PromptText);
            host.MarkRuntimeTerminal();
            await host.DrainAsync();
            Assert.Contains("Keep it local", Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString());
            rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = "Keep it local" } });
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "user" } });
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            await rpc.SecondSendReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var report = rpc.SentMessages[1].GetProperty("prompt").GetString()!;
            Assert.Contains("Calendar", report);
            Assert.Contains("Dinner", report);
            Assert.Contains("Free after seven", report);
            Assert.Contains("Two tables available", report);
            Assert.Contains("One is outside", report);
            Assert.DoesNotContain(follow.Prompt, report);
            var wake = Assert.Single(chat.Messages, message => message.Activity is not null);
            Assert.Equal([other.Id, other.Id], wake.Activity!.AdditionalInputs!.Select(m => m.SenderChatId));

            // The subscription gets its own validated send, but all four updates still share one row.
            rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = report } });
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "batch" } });
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            await delivery.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(3, rpc.SendCount);
            Assert.Contains(follow.Prompt, rpc.SentMessages[2].GetProperty("prompt").GetString());
            var row = Assert.Single(ChatRunVisibility.Rows(ChatRunVisibility.Entries(chat.Messages), companion: true));
            Assert.Equal(wake.Id, row.Value.FirstWakeId);
            Assert.Equal(4, row.Value.RunCount);
            var details = await RemoteProjector.BuildGroupedActivityAsync(store, chat.Id, $"{row.Value.FirstWakeId:N}-{row.Key:N}");
            Assert.Equal(4, details!.Tools.Count);
            Assert.Contains("Calendar", details.Tools[^1].DisplayName);
            Assert.DoesNotContain("Job instructions", details.Tools[^1].DisplayName);
            Assert.Empty(chat.WaitingSends);
            Assert.Equal("My draft", vm.PromptText);
            sessions.Release(vm);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BackgroundInbox_OnlyResumeTakesSavedUpdatesAndAnOrdinaryReminderStaysAJob()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            var path = Path.Combine(TestProfile.Root, $"chat-inbox-{Guid.NewGuid():N}.db");
            var source = new Chat { Title = "Calendar" };
            using (var storage = new ChatStore(path))
            using (var host = DeferredSendHost.Create(new Chat { IsCompanion = true }, storage))
            {
                host.DataStore.Data.Settings.AutoSaveChats = true;
                host.DataStore.Data.Settings.MyLumi = new() { Enabled = true, ChatId = host.Chat.Id };
                host.Chat.Messages.Add(new() { Role = "user", Content = "Check tomorrow" });
                Assert.True(host.ViewModel.QueueExternalMessage(host.Chat, "Free at seven",
                    RemoteChatSender.AuthorFor(source.Title), senderChatId: source.Id));
                await host.DataStore.SaveChatAsync(host.Chat);
            }

            using var reopened = new ChatStore(path);
            var chat = Assert.Single(reopened.LoadChats()).Chat;
            Assert.Equal(source.Id, Assert.Single(chat.WaitingSends).SenderChatId);
            using var live = DeferredSendHost.Create(chat, reopened);
            live.DataStore.Data.Settings.AutoSaveChats = true;
            live.DataStore.Data.Settings.MyLumi = new() { Enabled = true, ChatId = chat.Id };
            var vm = live.ViewModel;
            await vm.LoadChatAsync(chat);
            using var rpc = new AbortRpc();
            live.AttachSession(rpc, subscribe: true);
            Assert.True(vm.ShowContinuationStatus);
            Assert.Empty(vm.QueuedSends);
            Assert.Empty(rpc.SentMessages);
            await vm.ResumeChatCommand.ExecuteAsync(null);
            await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("Free at seven", Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString());
            Assert.Empty(chat.WaitingSends);
            Assert.False(vm.ShowContinuationStatus);
            rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = "Free at seven" } });
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "report" } });
            rpc.Emit(new AssistantMessageEvent { Data = new AssistantMessageData
                { MessageId = "quiet", Content = "NO_REPLY", Phase = "final_answer" } });
            rpc.Emit(new AssistantTurnEndEvent { Data = new AssistantTurnEndData { TurnId = "report" } });
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();
            Assert.False(chat.HasUnreadMessages);
            Assert.Equal(JobRunOutcomes.Quiet, Assert.Single(chat.Messages, m => m.Activity is not null).Activity!.Outcome);

            await vm.SendBackgroundJobMessageAsync(new BackgroundJob { ChatId = chat.Id, Name = "Lunch", Prompt = "Lunch time" },
                BackgroundJobService.ScheduledRunContextPrefix + "noon");
            await rpc.SecondSendReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(chat.Messages[^1].Activity);
            Assert.True(RemoteJobWake.IsJobWake(chat.Messages[^1].Author, chat.Messages[^1].Content));
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("cancel task")]
    [InlineData("delete job")]
    [InlineData("delete during account switch")]
    [InlineData("pause and resume job")]
    public async Task BackgroundInbox_OnlyALiveSubscriptionDeliversTheDelegatedResult(string action)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            var chat = new Chat { Title = "Pixel", IsCompanion = true };
            var source = new Chat { Title = "Calendar" };
            using var host = DeferredSendHost.Create(chat);
            var store = host.DataStore;
            store.Data.Settings.MyLumi = new() { Enabled = true, ChatId = chat.Id };
            store.Data.Chats.Add(source);
            var follow = FollowDelegatedChat(chat, source);
            store.AddBackgroundJob(follow);
            using var jobs = new BackgroundJobService(store, host.ViewModel);
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            if (action == "cancel task")
                host.ViewModel.SetChatPaused(chat, true);
            else
                host.MarkRuntimeBusy();
            if (action == "delete during account switch")
            {
                // The assistant is ready, but its still-running session belongs to the previous account.
                host.Runtime.ActiveModelId = "gpt-6-luna";
                host.Runtime.HasPendingBackgroundWork = true;
                chat.LastModelUsed = AddOwnAccount(host);
                rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
                Dispatcher.UIThread.RunJobs();
                Assert.True(host.HasConfigurationConflict());
            }

            var finished = new ChatLifecycleEvent(source.Id, source.Title, ChatLifecycleEventTypes.Idle, DateTimeOffset.Now);
            var delivery = jobs.DispatchChatEventAsync(finished);
            await WaitUntilAsync(() => follow.LastRunStatus == BackgroundJobRunStatuses.Waiting || delivery.IsCompleted);
            Assert.Empty(rpc.SentMessages);
            if (action == "cancel task")
            {
                Assert.True(follow.IsEnabled);
                Assert.Equal(0, follow.RunCount);
                Assert.Null(await host.StopGenerationAsync());
                await delivery.WaitAsync(TimeSpan.FromSeconds(5));
                await jobs.DispatchChatEventAsync(finished);
                Assert.Contains(follow.Prompt, Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString());
                Assert.Equal(source.Id, Assert.Single(chat.Messages, message => message.Activity is not null).SenderChatId);
                Assert.Equal(BackgroundJobRunStatuses.Completed, follow.LastRunStatus);
                Assert.False(follow.IsEnabled);
                Assert.Equal(1, follow.RunCount);
            }
            else
            {
                if (action is "delete job" or "delete during account switch")
                    Assert.True(store.RemoveBackgroundJob(follow));
                else
                {
                    var manager = new LumiFeatureManager(store);
                    Assert.True(manager.ManageJobs("pause", identifier: follow.Name).DataChanged);
                    Assert.True(manager.ManageJobs("resume", identifier: follow.Name).DataChanged);
                }
                host.MarkRuntimeTerminal();
                await host.DrainAsync();
                await delivery.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Empty(rpc.SentMessages);
                Assert.Empty(chat.Messages);
                Assert.Equal(BackgroundJobRunStatuses.Skipped, follow.LastRunStatus);
            }
            Assert.Empty(chat.WaitingSends);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BackgroundInbox_WaitingForResumeDoesNotHoldUpAScheduledReminder()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            var chat = new Chat { IsCompanion = true, Title = "Pixel" };
            var source = new Chat { Title = "Calendar" };
            using var host = DeferredSendHost.Create(chat);
            var store = host.DataStore;
            store.Data.Settings.MyLumi = new() { Enabled = true, ChatId = chat.Id };
            store.Data.Chats.Add(source);
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            Assert.True(host.ViewModel.QueueExternalMessage(chat, "Earlier report", RemoteChatSender.AuthorFor(source.Title),
                senderChatId: source.Id));
            Assert.True(host.ViewModel.ShowContinuationStatus);
            using var jobs = new BackgroundJobService(store, host.ViewModel);
            var follow = FollowDelegatedChat(chat, source);
            store.AddBackgroundJob(follow);
            var delivery = jobs.DispatchChatEventAsync(new(source.Id, source.Title, ChatLifecycleEventTypes.Idle, DateTimeOffset.Now));
            try
            {
                await WaitUntilAsync(() => follow.LastRunStatus == BackgroundJobRunStatuses.Waiting);
                var reminder = new BackgroundJob
                {
                    ChatId = chat.Id, Name = "Lunch", Prompt = "Time for lunch", IsTemporary = true,
                    ScheduleType = BackgroundJobScheduleTypes.Once, RunAt = DateTimeOffset.Now.AddMinutes(-1)
                };
                store.AddBackgroundJob(reminder);
                await jobs.RunDueJobsNowAsync();
                await WaitUntilAsync(() => reminder.RunCount == 1 && !reminder.IsRunning);
                Assert.Contains(reminder.Prompt, Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString());
                Assert.False(delivery.IsCompleted);
                Assert.Equal("Earlier report", Assert.Single(chat.WaitingSends).Content);
            }
            finally
            {
                store.RemoveBackgroundJob(follow);
                await delivery.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BackgroundInbox_FailingANewSendDoesNotRestoreACancelledUpdate()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            var chat = new Chat { IsCompanion = true, Title = "Pixel" };
            using var host = DeferredSendHost.Create(chat);
            host.DataStore.Data.Settings.MyLumi = new() { Enabled = true, ChatId = chat.Id };
            var preparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var rpc = new AbortRpc
            {
                RunPreparation = preparation.Task,
                FirstSendReply = Task.FromException(new InvalidOperationException("Could not submit the next message"))
            };
            host.AttachSession(rpc, subscribe: true);
            host.MarkRuntimeBusy();
            Assert.True(host.ViewModel.QueueExternalMessage(chat, "Old update", RemoteChatSender.AuthorFor("Calendar"),
                senderChatId: Guid.NewGuid()));
            host.MarkRuntimeTerminal();
            host.Runtime.NeedsInteractiveModeRestore = true;
            var sending = host.DrainAsync();
            try
            {
                await rpc.RunPreparationReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Null(await host.ViewModel.TrySetChatPausedAsync(chat, true));
            }
            finally
            {
                preparation.TrySetResult();
            }
            await WaitUntilAsync(() => host.Runtime.PauseGate.IsWaiting);
            Assert.Null(await host.StopGenerationAsync());
            await sending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(rpc.SentMessages);

            await host.SendCoreAsync("New question");
            Assert.Contains("New question", Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString());
            Assert.Contains("Could not submit", Assert.Single(chat.Messages, m => m.Role == "error").Content);
            Assert.Empty(chat.WaitingSends);
            Assert.Null(chat.PendingInputId);
        }, CancellationToken.None);
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackgroundInbox_OnlyAVisibleFollowUpDisplacesTheFailedAcpPrompt(bool inbox)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var chat = new Chat { IsCompanion = true, Title = "Pixel", LastModelUsed = "agent:local:flash" };
            var store = DeferredSendHost.CreateStore(chat);
            store.Data.Settings.MyLumi = new() { Enabled = true, ChatId = chat.Id };
            var agent = new AgentRuntime("local", "Local", AcpPeer.Service("reject-open"));
            using var vm = new ChatViewModel(new VoiceInputService(), store, TestCopilot.Shared,
                agentRuntimes: new AgentRuntimeRegistry(TestCopilot.Shared, agent));
            await vm.LoadChatAsync(chat);
            vm.PromptText = "Original question";
            var sending = vm.SendMessageCommand.ExecuteAsync(null);
            Assert.True(vm.IsBusy);
            Assert.True(vm.QueueExternalMessage(chat, "Later", inbox ? RemoteChatSender.AuthorFor("Calendar") : "Phone",
                senderChatId: inbox ? Guid.NewGuid() : null));
            await sending;

            var error = Assert.Single(chat.Messages, m => m.Role == "error");
            Assert.Contains("sign in again", error.Content);
            Assert.Equal(inbox, Assert.Single(vm.TranscriptTurns.SelectMany(turn => turn.Items).OfType<ErrorMessageItem>()).ShowRetryButton);
            var persisted = agent.RequireService().ClassifyPersistedSendFailure(error.FailureDisposition, error.Content);
            var messages = chat.Messages.Select(m => ChatStorageJson.DeserializeMessage(ChatStorageJson.SerializeMessage(m))).ToList();
            Assert.Equal(inbox, ChatViewModel.TryGetRetryPrompt(messages, persisted, out var retry));
            if (inbox)
                Assert.Equal("Original question", retry!.Content);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BackgroundInbox_AnUpdateWithoutAModelUsesTheAccountAllowedAtDispatch()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            var chat = new Chat { IsCompanion = true, Title = "Pixel", LastModelUsed = "gpt-6-luna" };
            using var host = DeferredSendHost.Create(chat);
            var vm = host.ViewModel;
            var settings = host.DataStore.Data.Settings;
            settings.MyLumi = new() { Enabled = true, ChatId = chat.Id };
            vm.ApplyCompanionModel(chat);
            host.MarkRuntimeBusy();
            Assert.True(vm.QueueExternalMessage(chat, "New times", RemoteChatSender.AuthorFor("Calendar"),
                senderChatId: Guid.NewGuid()));

            var model = AddOwnAccount(host);
            chat.LastModelUsed = model;
            vm.ApplyCompanionModel(chat);
            settings.UseBYOKOnly = true;
            vm.OnUseByokOnlyChanged();
            host.MarkRuntimeTerminal();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.RecordCatalogState();
            await host.DrainAsync();

            Assert.Contains("New times", Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString());
            Assert.Equal(ByokConfigHelper.GetSessionModelId(Assert.Single(settings.ByokModels)), rpc.ModelAtSend);
            Assert.Equal(model, Assert.Single(chat.Messages, m => m.Activity is not null).Model);
            Assert.Empty(chat.WaitingSends);
        }, CancellationToken.None);
    }

    [SkippableFact]
    public async Task BackgroundInbox_RetryResendsTheCompleteBatchWithBothSenders()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var chat = new Chat { IsCompanion = true, Title = "Pixel", LastModelUsed = "agent:local:flash" };
            var store = DeferredSendHost.CreateStore(chat);
            store.Data.Settings.MyLumi = new() { Enabled = true, ChatId = chat.Id };
            var agent = new AgentRuntime("local", "Local", AcpPeer.Service());
            using var vm = new ChatViewModel(new VoiceInputService(), store, TestCopilot.Shared,
                agentRuntimes: new AgentRuntimeRegistry(TestCopilot.Shared, agent));
            await vm.LoadChatAsync(chat);
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            Assert.True(vm.QueueExternalMessage(chat, "Free at seven", RemoteChatSender.AuthorFor("Calendar"), senderChatId: first));
            // Only the second input tells the scripted agent to fail once and then acknowledge the retry.
            Assert.True(vm.QueueExternalMessage(chat,
                "js{if(setup.method==='session/new') throw Error('Try later'); say('Both received.')}js",
                RemoteChatSender.AuthorFor("Dinner"), senderChatId: second));
            await vm.ResumeChatCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => !vm.IsBusy && chat.Messages.LastOrDefault()?.Role == "error");
            var error = Assert.Single(vm.TranscriptTurns.SelectMany(turn => turn.Items).OfType<ErrorMessageItem>());
            Assert.True(error.ShowRetryButton);
            // Capture the committed shape at the moment Retry replaces the failed exchange, before session setup.
            Chat? interrupted = null;
            vm.ChatUpdated += () =>
            {
                if (interrupted is null && chat.Messages is [{ Activity: not null } replacement])
                {
                    interrupted = ChatStorageJson.DeserializeChat(ChatStorageJson.SerializeChat(chat));
                    interrupted.Messages.Add(ChatStorageJson.DeserializeMessage(ChatStorageJson.SerializeMessage(replacement)));
                }
            };
            error.RetryCommand!.Execute(null);

            await WaitUntilAsync(() => !vm.IsBusy && chat.Messages.LastOrDefault()?.Role == "assistant");
            Assert.Equal("Both received.", chat.Messages[^1].Content);
            var wake = Assert.Single(chat.Messages, m => m.Role == "user");
            Assert.Equal(first, wake.SenderChatId);
            Assert.Equal(second, Assert.Single(wake.Activity!.AdditionalInputs!).SenderChatId);
            Assert.Empty(chat.WaitingSends);
            Assert.Null(chat.PendingInputId);

            var saved = Assert.IsType<Chat>(interrupted);
            var reopened = DeferredSendHost.CreateStore(saved);
            reopened.Data.Settings.MyLumi = store.Data.Settings.MyLumi;
            using var restored = new ChatViewModel(new VoiceInputService(), reopened, TestCopilot.Shared,
                agentRuntimes: new AgentRuntimeRegistry(TestCopilot.Shared, agent));
            await restored.LoadChatAsync(saved);
            Assert.True(restored.ShowContinuationStatus);
            Assert.Equal([first, second], saved.WaitingSends.Select(m => m.SenderChatId));
            Assert.Empty(saved.Messages);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BackgroundInbox_MyLumiShowsAMessageWhileItWorksAndAnnouncesItOnlyOnce()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            var chat = new Chat { IsCompanion = true, Title = "Pixel" };
            using var host = DeferredSendHost.Create(chat);
            host.DataStore.Data.Settings.MyLumi = new() { Enabled = true, ChatId = chat.Id };
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            var vm = host.ViewModel;
            var replies = new List<string>();
            host.ChatEvents.AttentionRaised += attention =>
            {
                if (attention.Kind == ChatAttentionKind.Reply)
                    replies.Add(attention.Text);
            };
            var before = chat.UpdatedAt;
            await vm.SendExternalMessageAsync(chat, "Arrived", RemoteChatSender.AuthorFor("Parcel"), senderChatId: Guid.NewGuid());
            rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = "Arrived" } });
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "delivery" } });
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsJobRunQuiet(chat));
            Assert.Equal(before, chat.UpdatedAt);
            Assert.False(chat.HasUnreadMessages);

            rpc.Emit(new ToolExecutionStartEvent { Data = new ToolExecutionStartData
            {
                ToolCallId = "tell", ToolName = "send_message", Arguments = JsonSerializer.SerializeToElement(new { message = "It's here!" })
            } });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("It's here!", Assert.Single(vm.TranscriptTurns.SelectMany(t => t.Items).OfType<CompanionBubbleItem>()).Text);
            rpc.Emit(new ToolExecutionCompleteEvent { Data = new ToolExecutionCompleteData { ToolCallId = "tell", Success = true } });
            rpc.Emit(new AssistantMessageEvent { Data = new AssistantMessageData
                { MessageId = "silent", Content = "NO_REPLY", Phase = "final_answer" } });
            rpc.Emit(new AssistantTurnEndEvent { Data = new AssistantTurnEndData { TurnId = "delivery" } });
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(["It's here!"], replies);
            Assert.True(chat.HasUnreadMessages);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Drain_AnUnavailableActivityStaysSavedWithoutHoldingUpOrdinaryMessages()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            var input = new ChatMessage { Role = "user", Content = "Private input", Activity = new() { Kind = "uninstalled" } };
            var chat = new Chat { WaitingSends = [input] };
            using var host = DeferredSendHost.Create(ChatStorageJson.DeserializeChat(ChatStorageJson.SerializeChat(chat)));
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);

            await host.DrainAsync();
            Assert.Empty(host.Chat.Messages);
            Assert.False(host.ViewModel.OwnsLiveChat(host.Chat.Id));
            Assert.False(host.ViewModel.CanQueueExternalMessage(host.Chat));
            Assert.Empty(host.ViewModel.QueuedSends);

            Assert.True(host.ViewModel.QueueExternalMessage(host.Chat, "Keep going", "Phone"));
            await host.DrainAsync();
            Assert.Equal("Keep going", Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString());
            Assert.Equal(input.Id, Assert.Single(host.Chat.WaitingSends).Id);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Drain_WhileChatStillRunning_KeepsPromptQueuedInOrder()
    {
        using var host = DeferredSendHost.Create();
        host.QueuePrompt("first");
        host.QueuePrompt("second");
        host.MarkRuntimeBusy();

        await host.DrainAsync();

        // Still running: nothing is sent and the oldest prompt keeps its place at the head.
        Assert.Equal(["first", "second"], host.QueuedPrompts());
    }

    [Fact]
    public async Task Drain_WhileAbortOperationIsPending_KeepsPromptQueued()
    {
        using var host = DeferredSendHost.Create();
        host.QueuePrompt("wait for abort");
        host.Runtime.AbortOperation = new TaskCompletionSource<bool>().Task;

        await host.DrainAsync();

        Assert.Equal(["wait for abort"], host.QueuedPrompts());
        Assert.True(host.IsChatRuntimeActive());
    }

    [Fact]
    public async Task Drain_WhileFirstWorktreeIsPending_KeepsPromptQueued()
    {
        using var host = DeferredSendHost.Create();
        host.QueuePrompt("wait for the worktree");
        host.MarkWorktreeCreationPending();

        await host.DrainAsync();

        Assert.Equal(["wait for the worktree"], host.QueuedPrompts());
    }

    [Fact]
    public async Task Drain_WhenChatIsNoLongerCurrent_FlagsTheVisibleMessagesAsUndelivered()
    {
        using var host = DeferredSendHost.Create();
        host.QueuePrompt("first");
        host.QueuePrompt("second");
        var chatId = host.Chat.Id;
        var bubbles = host.ViewModel.Messages.ToList();
        host.ViewModel.CurrentChat = null;

        await host.DrainAsync(chatId);

        // A send can only be dispatched for the chat on screen. The messages stay in the transcript
        // where the user typed them, flagged so it is obvious they never reached the agent.
        Assert.Empty(host.QueuedPrompts(chatId));
        Assert.All(bubbles, b => Assert.Equal(MessageSteerState.Failed, b.SteerState));
        Assert.Equal(["first", "second"], host.Chat.Messages.Select(m => m.Content));
        Assert.Null(host.Draft(chatId));
    }

    /// <summary>An agent that has to be reached first, which takes until the test says so.</summary>
    private sealed class FarAgent(Task reached) : AcpAgentTests.Recorder(AgentCapabilities.Unavailable), IAgentService
    {
        bool IAgentService.IsConnected => false;
        Task IAgentService.ConnectAsync(CancellationToken ct) => reached;
    }

    [Fact]
    public async Task Drain_WhenTheChatIsLeftWhileItsAgentIsReached_FlagsTheMessageAsUndelivered()
    {
        var reached = new TaskCompletionSource();
        var chat = new Chat { Title = "deferred", LastModelUsed = "agent:far", AgentRuntimeId = "far" };
        using var host = new DeferredSendHost(new ChatViewModel(new VoiceInputService(), DeferredSendHost.CreateStore(chat), TestCopilot.Shared,
            agentRuntimes: new AgentRuntimeRegistry(TestCopilot.Shared, new AgentRuntime("far", "Far", new FarAgent(reached.Task)))) { CurrentChat = chat }, chat);
        host.QueuePrompt("sent while busy");

        var draining = host.DrainAsync();
        Assert.False(draining.IsCompleted);
        host.ViewModel.CurrentChat = null;
        reached.SetResult();
        await draining;

        Assert.Equal(MessageSteerState.Failed, Assert.Single(chat.Messages).SteerDelivery);
        Assert.Null(host.ViewModel.CurrentChat);
    }

    [Fact]
    public void QueueBusySendPrompt_ForAChatThatIsNotOnScreen_StillRecordsTheMessage()
    {
        using var host = DeferredSendHost.Create();
        var chatId = host.Chat.Id;
        // Deferred while the user was looking at another chat: the message still goes into that chat so
        // it is waiting there when they switch back, it just has no view model yet.
        host.ViewModel.CurrentChat = null;
        host.QueuePrompt("deferred", chatId);

        var message = Assert.Single(host.Chat.Messages);
        Assert.Equal("deferred", message.Content);
        Assert.Equal(MessageSteerState.Queued, message.SteerDelivery);
        Assert.Empty(host.ViewModel.Messages);
        Assert.Equal(["deferred"], host.QueuedPrompts(chatId));
    }

    [Fact]
    public void FailQueued_ForAChatThatIsNotOnScreen_FlagsTheMessageOnTheModel()
    {
        using var host = DeferredSendHost.Create();
        var chatId = host.Chat.Id;
        host.ViewModel.CurrentChat = null;
        host.QueuePrompt("deferred", chatId);

        host.FailQueued();

        Assert.Equal(MessageSteerState.Failed, Assert.Single(host.Chat.Messages).SteerDelivery);
        Assert.Empty(host.QueuedPrompts(chatId));
    }

    /// <summary>
    /// Switching away from a busy chat and back rebuilds every transcript view model from the model, so
    /// the queue must never hold on to the old instance — flagging a stale one would leave the bubble
    /// the user is actually looking at stuck on "Queued…" with a live "Send now" button.
    /// </summary>
    [Fact]
    public void QueuedMessage_SurvivesATranscriptRebuild_AndResolvesToTheVisibleBubble()
    {
        using var host = DeferredSendHost.Create();
        host.QueuePrompt("deferred");
        var originalBubble = Assert.Single(host.ViewModel.Messages);

        host.RebuildTranscript();

        var rebuiltBubble = Assert.Single(host.ViewModel.Messages);
        Assert.NotSame(originalBubble, rebuiltBubble);
        Assert.Equal(MessageSteerState.Queued, rebuiltBubble.SteerState);

        host.FailQueued();

        Assert.Equal(MessageSteerState.Failed, rebuiltBubble.SteerState);
    }

    [Fact]
    public void QueuedSendNowAvailability_SurvivesATranscriptRebuild()
    {
        using var host = DeferredSendHost.Create();
        host.MarkRuntimeBusy();
        host.Runtime.PendingSessionUserMessageCount = 1;
        host.QueuePrompt("interruptible");

        Assert.True(Assert.Single(host.ViewModel.Messages).CanSendNow);

        host.RebuildTranscript();

        Assert.True(Assert.Single(host.ViewModel.Messages).CanSendNow);
    }

    [Fact]
    public void FailQueued_ForAVisibleMessage_LeavesTheComposerAlone()
    {
        using var host = DeferredSendHost.Create();
        host.QueuePrompt("deferred");
        host.ViewModel.PromptText = "typed later";

        host.FailQueued();

        // The deferred message is already in the transcript — re-injecting it into the composer would
        // duplicate it. It is flagged in place instead.
        Assert.Equal("typed later", host.ViewModel.PromptText);
        Assert.Equal(MessageSteerState.Failed, Assert.Single(host.ViewModel.Messages).SteerState);
        Assert.Empty(host.QueuedPrompts());
    }

    [Fact]
    public void FailQueued_WithNothingQueued_LeavesTheDraftAlone()
    {
        using var host = DeferredSendHost.Create();
        host.ViewModel.PromptText = "untouched";

        host.FailQueued();

        Assert.Equal("untouched", host.ViewModel.PromptText);
    }

    [Fact]
    public async Task FlushAsSteer_IsSkipped_WhenTheTurnIsNotSteerable()
    {
        using var host = DeferredSendHost.Create();
        host.QueuePrompt("deferred");
        // Busy draining background work: no live turn to inject into.
        host.MarkRuntimeBusy(turnInProgress: false);

        await host.TryFlushAsSteer();

        Assert.Equal(["deferred"], host.QueuedPrompts());
    }

    [Fact]
    public async Task SendWhileSubagentRuns_SteersTheParentSession()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.MarkRuntimeBusy(turnInProgress: true);
        host.Runtime.ActiveSubagentExecutionDepth = 1;

        await host.SendCoreAsync("tell the parent instead");

        Assert.Empty(host.QueuedPrompts());
        Assert.Equal(1, rpc.SendCount);
        Assert.Equal("immediate", rpc.LastSendMode);
        var message = Assert.Single(host.ViewModel.Messages);
        Assert.Equal(MessageSteerState.Steering, message.SteerState);
        Assert.True(message.CanSendNow);
    }

    [Fact]
    public async Task ManageChats_SteersThenStopsTheLiveTargetWithoutSwitchingTheDisplayedChat()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            using var registry = new ChatSurfaceRegistry();
            using var store = new ChatSessionStore(host.DataStore, TestCopilot.Shared, registry);
            var other = new Chat { Title = "Manager" };
            host.DataStore.Data.Chats.Add(other);
            registry.Attach(host.ViewModel);
            host.AttachSession(rpc);
            host.MarkRuntimeBusy();
            host.Runtime.ActiveSubagentExecutionDepth = 1;
            host.ViewModel.CurrentChat = other;
            var tool = store.OrchestrationService;

            var steered = await tool.ManageChatsAsync("steer", host.Chat.Id.ToString(),
                message: "Review only the changed files", sourceChatId: other.Id);

            Assert.Contains("Submitted steering", steered);
            Assert.Equal("immediate", rpc.LastSendMode);
            Assert.Equal(0, rpc.AbortCount);
            var sent = Assert.Single(host.Chat.Messages);
            Assert.Equal("Lumi Manager · Manager", sent.Author);
            Assert.Equal(other.Id, sent.SenderChatId);
            Assert.Empty(other.Messages);

            var stopped = await tool.ManageChatsAsync("stop", host.Chat.Id.ToString(), sourceChatId: other.Id);

            Assert.Contains("Stopped the running work", stopped);
            Assert.Equal(1, rpc.AbortCount);
            Assert.Same(other, host.ViewModel.CurrentChat);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ManageChats_TurnEndingBeforeAnOffscreenSteerIsSubmittedDoesNotConfirmIt()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            using var registry = new ChatSurfaceRegistry();
            using var store = new ChatSessionStore(host.DataStore, TestCopilot.Shared, registry);
            var manager = new Chat { Title = "Manager" };
            host.DataStore.Data.Chats.Add(manager);
            registry.Attach(host.ViewModel);
            host.AttachSession(rpc);
            host.MarkRuntimeBusy();
            host.Runtime.AssistantTurnStarted = true;
            host.ViewModel.CurrentChat = manager;
            host.ViewModel.ChatUpdated += host.FinishTurnBeforeSteerSubmission;

            var result = await store.OrchestrationService.ManageChatsAsync("steer", host.Chat.Id.ToString(),
                message: "Change direction", sourceChatId: manager.Id);

            Assert.Contains("Steering failed", result);
            Assert.Equal(0, rpc.SendCount);
            Assert.Equal(MessageSteerState.Failed, Assert.Single(host.Chat.Messages).SteerDelivery);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ManageChats_RejectsProjectMoveDuringStrategyPreparationButAllowsItAfterSubmission()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            var releasePreparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var rpc = new AbortRpc { RunPreparation = releasePreparation.Task };
            using var registry = new ChatSurfaceRegistry();
            using var store = new ChatSessionStore(host.DataStore, TestCopilot.Shared, registry);
            var destination = new Project { Name = "Destination" };
            host.DataStore.Data.Projects.Add(destination);
            registry.Attach(host.ViewModel);
            host.AttachSession(rpc);
            var tool = store.OrchestrationService;
            var target = host.Chat.Id.ToString();

            try
            {
                var send = await tool.ManageChatsAsync("send", target,
                    message: "Compare the sources", strategy: ["Research"]);
                Assert.Contains("Started delivery", send);
                await rpc.RunPreparationReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(host.ViewModel.IsExternalSendReserved(host.Chat.Id));

                var earlyMove = await tool.ManageChatsAsync("edit", target, project: destination.Name);
                Assert.Contains("preparing a message", earlyMove);
                Assert.Null(host.Chat.ProjectId);
            }
            finally
            {
                releasePreparation.TrySetResult();
                await tool.WaitForRunsAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            Assert.Single(rpc.SentMessages);
            var laterMove = await tool.ManageChatsAsync("edit", target, project: destination.Name);
            Assert.Contains("Updated chat", laterMove);
            Assert.Equal(destination.Id, host.Chat.ProjectId);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ManageChats_StatusAndAnswerUseTheLiveQuestionAndAttributeTheAnswer()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var registry = new ChatSurfaceRegistry();
            using var store = new ChatSessionStore(host.DataStore, TestCopilot.Shared, registry);
            var other = new Chat { Title = "Manager" };
            host.DataStore.Data.Chats.Add(other);
            registry.Attach(host.ViewModel);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var presented = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.ViewModel.QuestionAsked += (id, _, _, _) => presented.SetResult(id);
            var question = host.BuildQuestionTool().InvokeAsync(new AIFunctionArguments
            {
                ["question"] = "Which formats?",
                ["options"] = new[] { "Text", "JSON" },
                ["allowFreeText"] = false,
                ["allowMultiSelect"] = true
            }, cancellation.Token).AsTask();
            var id = await presented.Task.WaitAsync(cancellation.Token);
            var target = host.Chat.Id.ToString();
            var tool = store.OrchestrationService;

            var status = await tool.ManageChatsAsync("status", target);
            Assert.Contains($"questionId: {id}", status);
            Assert.Contains("Choices: \"Text\", \"JSON\"", status);
            Assert.Contains("Multiple choices allowed", status);
            Assert.Contains("No live question", await tool.ManageChatsAsync("answer", other.Id.ToString(),
                questionId: id, choices: ["JSON"]));
            Assert.Contains("does not allow free text", await tool.ManageChatsAsync("answer", target,
                questionId: id, answer: "XML", sourceChatId: other.Id));
            Assert.False(question.IsCompleted);

            Assert.Contains("Answered question", await tool.ManageChatsAsync("answer", target,
                questionId: id, choices: ["Text", "JSON"], sourceChatId: other.Id));
            const string receipt = "Lumi Manager · Manager answered: Text, JSON";
            Assert.Equal(receipt, (await question)?.ToString());
            Assert.Equal(receipt, Assert.Single(host.Chat.Messages).ToolOutput);
            Assert.Contains("No live question", await tool.ManageChatsAsync("answer", target,
                questionId: id, choices: ["JSON"], sourceChatId: other.Id));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FlushAsSteer_ResumesWhenTheParentSessionIsAvailable()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.QueuePrompt("keep this for the parent");
        host.MarkRuntimeBusy(turnInProgress: true);
        host.Runtime.PendingSessionUserMessageCount = 1;

        await host.TryFlushAsSteer();

        Assert.Empty(host.QueuedPrompts());
        Assert.Equal(1, rpc.SendCount);
        Assert.Equal(MessageSteerState.Steering, Assert.Single(host.ViewModel.Messages).SteerState);
    }

    [Fact]
    public async Task FlushAsSteer_IsSkipped_WhileSetupTimeSendNowWaitsForTurnStart()
    {
        using var host = DeferredSendHost.Create();
        host.QueuePrompt("send me first");
        host.MarkRuntimeBusy(turnInProgress: true);
        host.Runtime.PendingSessionUserMessageCount = 1;
        host.Runtime.SendQueuedNowWhenTurnStarts = true;

        await host.TryFlushAsSteer();

        Assert.Equal(["send me first"], host.QueuedPrompts());
    }

    [Fact]
    public void PreparingAFreshUserTurn_ResetsTheAssistantStartAcknowledgement()
    {
        using var host = DeferredSendHost.Create();
        host.Runtime.AssistantTurnStarted = true;

        host.PrepareFreshTurn();

        Assert.Equal(1, host.Runtime.PendingSessionUserMessageCount);
        Assert.False(host.Runtime.AssistantTurnStarted);
    }

    [Fact]
    public async Task FlushAsSteer_IsSkipped_WhileAManualStopIsPending()
    {
        using var host = DeferredSendHost.Create();
        // Stop & send queues the draft precisely so it starts a FRESH turn after the abort — it must
        // never be injected into the turn that is being torn down.
        host.QueuePrompt("stop and send");
        host.MarkRuntimeBusy(turnInProgress: true);
        host.Runtime.ManualStopRequested = true;

        await host.TryFlushAsSteer();

        Assert.Equal(["stop and send"], host.QueuedPrompts());
    }

    /// <summary>
    /// The flush path dequeues the head before trying to deliver it. If delivery doesn't happen the head
    /// must go back to the FRONT — appending it instead reordered the user's messages.
    /// </summary>
    /// <remarks>
    /// This pins the re-defer ORDER only. The sibling guard that lets the dequeued head bypass the
    /// "queue behind anything already deferred" check is not observable here: the test host has no
    /// session, so <c>SteerActiveTurnAsync</c> always takes the same branch via <c>session is null</c>.
    /// </remarks>
    [Fact]
    public async Task FlushAsSteer_WithSeveralQueuedSends_KeepsThemInOrder()
    {
        using var host = DeferredSendHost.Create();
        host.QueuePrompt("first");
        host.QueuePrompt("second");
        host.MarkRuntimeBusy(turnInProgress: true);

        await host.TryFlushAsSteer();

        Assert.Equal(["first", "second"], host.QueuedPrompts());
        Assert.Equal(["first", "second"], host.Chat.Messages.Select(message => message.Content));
    }

    [Fact]
    public async Task SendWhileAPromptIsAlreadyDeferred_QueuesBehindIt_InsteadOfOvertakingIt()
    {
        using var host = DeferredSendHost.Create();
        // First message got deferred (busy, but no steerable turn yet).
        host.QueuePrompt("first");

        // A second send must land behind it rather than overtaking it.
        host.MarkRuntimeBusy(turnInProgress: true);
        await host.SendCoreAsync("second");

        Assert.Equal(["first", "second"], host.QueuedPrompts());
        // Both are visible, in the order they were typed.
        Assert.Equal(["first", "second"], host.Chat.Messages.Select(m => m.Content));
    }

    [Fact]
    public void ReleasingAnInactiveChat_FlagsQueuedMessages_InsteadOfDroppingThem()
    {
        using var host = DeferredSendHost.Create();
        host.QueuePrompt("deferred");
        var bubble = Assert.Single(host.ViewModel.Messages);
        var chatId = host.Chat.Id;
        // Released while the user is looking at another chat. This path used to Remove() the queue
        // outright and lose the message.
        host.ViewModel.CurrentChat = null;

        host.ReleaseInactiveChat();

        Assert.Empty(host.QueuedPrompts(chatId));
        Assert.Equal(MessageSteerState.Failed, bubble.SteerState);
        Assert.Equal("deferred", Assert.Single(host.Chat.Messages).Content);
    }

    /// <summary>
    /// Rebuilding the session mid-send (an MCP/skill change the agent made during the turn, or a live
    /// agent switch) routes through the same release path as a real teardown. It must not flag the rest
    /// of the queue "not delivered" — the send is succeeding, just on a freshly built session.
    /// </summary>
    [Fact]
    public void RebuildingTheSessionMidSend_LeavesTheQueueIntact()
    {
        using var host = DeferredSendHost.Create();
        host.QueuePrompt("still waiting");
        var bubble = Assert.Single(host.ViewModel.Messages);

        host.ReleaseSessionResources();

        Assert.Equal(["still waiting"], host.QueuedPrompts());
        Assert.Equal(MessageSteerState.Queued, bubble.SteerState);
    }

    [Fact]
    public void UnexpectedAbort_FlagsQueuedMessages()
    {
        using var host = DeferredSendHost.Create();
        host.QueuePrompt("deferred");
        var bubble = Assert.Single(host.ViewModel.Messages);
        var chatId = host.Chat.Id;
        host.MarkRuntimeBusy();

        // A failed send / lost connection emits no session.idle, so nothing would ever drain the queue.
        host.ApplyUnexpectedAbort();

        Assert.Empty(host.QueuedPrompts(chatId));
        Assert.Equal(MessageSteerState.Failed, bubble.SteerState);
    }

    /// <summary>
    /// The exact scenario from the bug report, end-to-end through the real send path: the assistant
    /// turn has ended but background work is still draining, so the chat still shows as running with a
    /// Stop button and there is no live turn to steer into. Before the fix this window swallowed the
    /// message entirely — no bubble, no transcript entry, composer cleared — and only the Stop button
    /// ever released it. It must now be visible the instant it is sent.
    /// </summary>
    [Fact]
    public async Task SendWhileRunningWithBackgroundWorkPending_IsVisibleImmediately()
    {
        using var host = DeferredSendHost.Create();
        host.MarkTurnEndedWithBackgroundWorkPending();

        // The chat looks busy (Stop is shown) but has no steerable live turn — the defer window.
        Assert.True(host.IsChatRuntimeActive());

        host.ViewModel.PromptText = "also check the logs please";
        await host.SendCoreAsync("also check the logs please", consumeComposerPrompt: true);

        var bubble = Assert.Single(host.ViewModel.Messages);
        Assert.Equal("also check the logs please", bubble.Message.Content);
        Assert.Equal(MessageSteerState.Queued, bubble.SteerState);
        Assert.True(bubble.IsSteerInProgress);
        Assert.Single(host.Chat.Messages);
        Assert.Equal("", host.ViewModel.PromptText);

        // And it is genuinely queued for delivery, not just painted on screen.
        Assert.Equal(["also check the logs please"], host.QueuedPrompts());
    }

    /// <summary>
    /// Stop &amp; Send fires mid-stream, and the assistant's partial answer lives only in
    /// <c>_inProgressMessages</c> until the abort finalizes it into <c>chat.Messages</c>. Rendering the
    /// follow-up before the abort would therefore persist it AHEAD of the answer it is replying to —
    /// the live transcript looks right, then silently scrambles on the next reload.
    /// </summary>
    [Fact]
    public async Task StopAndSend_KeepsTheFollowUpBehindTheAbortedAnswer()
    {
        using var host = DeferredSendHost.Create();
        host.Chat.Messages.Add(new ChatMessage { Role = "user", Content = "do X" });
        host.MarkRuntimeBusy(turnInProgress: true);

        // The assistant is mid-stream: its message is NOT in chat.Messages yet.
        var streaming = host.BeginStreamingAssistantMessage("partial answer to X");
        Assert.DoesNotContain(streaming, host.Chat.Messages);

        host.ViewModel.PromptText = "actually do Y";
        await host.StopAndSendAsync();

        Assert.True(host.Runtime.SendQueuedNowWhenTurnStarts);
        Assert.True(host.Runtime.IsBusy);

        // The abort finalizes the partial answer; it must land before the follow-up.
        host.FinalizeStreamingAssistantMessage();

        Assert.Equal(
            ["do X", "partial answer to X", "actually do Y"],
            host.Chat.Messages.Select(message => message.Content));
    }

    [Fact]
    public async Task CompletingAStreamingReplyAfterQueuingAFollowUpDoesNotRecordItTwice()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            rpc.Emit(new AssistantMessageDeltaEvent
            {
                Data = new AssistantMessageDeltaData { MessageId = "reply", DeltaContent = "Partial answer" }
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(host.Chat.Messages);
            Assert.True(Assert.Single(host.ViewModel.Messages).IsStreaming);

            host.QueuePrompt("Follow-up");
            Assert.Equal(["Partial answer", "Follow-up"], host.Chat.Messages.Select(message => message.Content));

            rpc.Emit(new AssistantMessageEvent
            {
                Data = new AssistantMessageData { MessageId = "reply", Content = "Complete answer" }
            });
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(["Complete answer", "Follow-up"], host.Chat.Messages.Select(message => message.Content));
            Assert.False(host.Chat.Messages[0].IsStreaming);
        }, CancellationToken.None);
    }

    /// <summary>
    /// Agents call the model every few seconds, each with a context of its own. That is no news of the chat, which phones
    /// would read again, nor of how full its context is.
    /// </summary>
    [Fact]
    public async Task AnAgentsModelCallsAreNoNewsOfTheChat()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            rpc.Emit(new SessionUsageInfoEvent { Data = new SessionUsageInfoData { CurrentTokens = 43_000, TokenLimit = 272_000, MessagesLength = 9 } });
            Dispatcher.UIThread.RunJobs();
            var news = new List<string?>();
            host.ViewModel.PropertyChanged += (_, args) => news.Add(args.PropertyName);

            rpc.Emit(new AssistantUsageEvent { AgentId = "agent", Data = new AssistantUsageData { Model = "gpt-6-luna", InputTokens = 5_000, OutputTokens = 34 } });
            rpc.Emit(new SessionUsageInfoEvent { AgentId = "agent", Data = new SessionUsageInfoData { CurrentTokens = 5_000, TokenLimit = 272_000, MessagesLength = 4 } });
            Dispatcher.UIThread.RunJobs();

            Assert.Equal((5_000, 34), (host.ViewModel.TotalInputTokens, host.Chat.TotalOutputTokens));
            Assert.Equal((43_000, 43_000), (host.ViewModel.ContextCurrentTokens, host.Chat.ContextCurrentTokens));
            Assert.DoesNotContain(news, static name => name is nameof(ChatViewModel.CurrentChat) or nameof(ChatViewModel.ContextCurrentTokens));
        }, CancellationToken.None);
    }

    /// <summary>The plan is read back after the query that changed it, and phones show it, so it is news of its own.</summary>
    [Fact]
    public async Task APlanReadBackIsNewsOfItsQuery()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            rpc.Emit(new ToolExecutionStartEvent { Data = new ToolExecutionStartData { ToolCallId = "query", ToolName = "sql" } });
            Dispatcher.UIThread.RunJobs();
            var query = Assert.Single(host.ViewModel.Messages);
            var news = new List<string?>();
            query.PropertyChanged += (_, args) => news.Add(args.PropertyName);

            rpc.Emit(new SessionTodosChangedEvent { Data = new SessionTodosChangedData() });
            await WaitUntilAsync(() => query.Message.PlanSnapshot is not null);

            Assert.Contains("Fix the race", query.Message.PlanSnapshot, StringComparison.Ordinal);
            Assert.Contains(nameof(ChatMessage.PlanSnapshot), news);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task StopDuringManualCompaction_WaitsForCompactionTermination()
    {
        using var host = DeferredSendHost.Create();
        host.MarkManualCompactionActive();

        var stopTask = host.StopGenerationAsync();

        Assert.True(host.ManualCompactionCancellationRequested);
        Assert.True(host.Runtime.IsBusy);
        Assert.False(stopTask.IsCompleted);

        host.ConfirmManualCompactionEnded();
        await stopTask;

        Assert.False(host.Runtime.IsBusy);
        Assert.Equal("", host.Runtime.StatusText);
        Assert.False(host.ViewModel.IsContextCompacting);
    }

    [Fact]
    public async Task StopDuringManualCompaction_RedrainsQueuedMessagesAfterChatSwitch()
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                using var host = DeferredSendHost.Create();
                host.MarkManualCompactionActive();
                host.QueuePrompt("sent during compaction");
                var queuedMessage = Assert.Single(host.ViewModel.Messages);
                var stopTask = host.StopGenerationAsync();

                host.ConfirmManualCompactionEnded(beforeCompletion: () =>
                {
                    // The compaction lifecycle's first drain runs before Stop has finished.
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(stopTask.IsCompleted);
                    Assert.Single(host.QueuedPrompts());

                    // Off-screen delivery must fail visibly, not stay queued indefinitely.
                    host.ViewModel.CurrentChat = null;
                });

                Assert.Null(await stopTask.WaitAsync(TimeSpan.FromSeconds(5)));
                Dispatcher.UIThread.RunJobs();
                Assert.False(host.IsChatRuntimeActive());
                Assert.Empty(host.QueuedPrompts());
                Assert.Equal(MessageSteerState.Failed, queuedMessage.SteerState);
            }, CancellationToken.None);
        }
        finally
        {
            // Headless completions can resume on their dispatch thread; disposal must run elsewhere.
            await Task.Run(ui.Dispose);
        }
    }

    [Fact]
    public async Task AutomaticCompaction_DoesNotInterceptTheTurnStopPath()
    {
        using var host = DeferredSendHost.Create();
        host.MarkAutomaticCompactionActive();

        Assert.False(await host.TryStopManualCompactionAsync());
    }

    /// <summary>
    /// Deleting a chat is terminal, so its deferred sends must not outlive it in the queue.
    /// </summary>
    [Fact]
    public void DeletingAChat_DropsItsQueuedSends()
    {
        using var host = DeferredSendHost.Create();
        host.QueuePrompt("never sent");
        var chatId = host.Chat.Id;
        host.MarkRuntimeBusy(turnInProgress: true);

        host.CleanupSession();

        Assert.Empty(host.QueuedPrompts(chatId));
    }

    /// <summary>
    /// "Send now" delivers by interrupting the running work, because the SDK only injects a steer at the
    /// running turn's next step boundary and a long tool call does not reach one. The message the user
    /// clicked must therefore be reclaimed into Lumi's queue first — aborting while the SDK still held it
    /// destroyed it, leaving the bubble badged "Steering…" with nothing ever delivered.
    /// </summary>
    [Fact]
    public async Task SendNow_OnSteeringMessage_ReclaimsItBeforeStoppingTheTurn()
    {
        using var host = DeferredSendHost.Create();
        host.MarkRuntimeBusy();
        var message = host.AddTranscriptMessage("answer me now", MessageSteerState.Steering);

        Assert.True(host.IsChatRuntimeActive());

        await host.SendNowAsync(message);

        // Reclaimed, not destroyed: it is back in the queue the post-stop drain reads from.
        Assert.Equal(MessageSteerState.Queued, message.SteerState);
        Assert.Contains("answer me now", host.QueuedPrompts());
    }

    /// <summary>
    /// A setup-time queued message cannot abort immediately because the first prompt has not reached the
    /// SDK yet. The request must wait for AssistantTurnStart, preserving session/MCP setup, and only then
    /// interrupt the first turn so the selected queued message can run through the ready session.
    /// </summary>
    [Fact]
    public async Task SendNow_OnSetupTimeQueuedMessage_WaitsForTurnStartWithoutCancellingSetup()
    {
        using var host = DeferredSendHost.Create();
        host.MarkRuntimeBusy();
        host.QueuePrompt("answer me now");
        var message = host.ViewModel.Messages.Single(item => item.Content == "answer me now");
        message.SteerState = MessageSteerState.Queued;

        Assert.True(message.CanSendNow);

        await host.SendNowAsync(message);

        Assert.True(host.Runtime.IsBusy);
        Assert.False(host.Runtime.ManualStopRequested);
        Assert.True(host.Runtime.SendQueuedNowWhenTurnStarts);
        Assert.False(message.CanSendNow);
        Assert.Equal(MessageSteerState.Queued, message.SteerState);
        Assert.Contains("answer me now", host.QueuedPrompts());

        host.Runtime.PendingSessionUserMessageCount = 1;
        host.Runtime.AssistantTurnStarted = true;
        await host.SendQueuedNowAfterTurnStartAsync();

        Assert.False(host.Runtime.IsBusy);
        Assert.False(host.Runtime.SendQueuedNowWhenTurnStarts);
        Assert.Contains("answer me now", host.QueuedPrompts());
    }

    [Fact]
    public async Task SendNow_OnQueuedMessageWithSubmittedTurn_InterruptsTheTurn()
    {
        using var host = DeferredSendHost.Create();
        host.MarkRuntimeBusy();
        host.Runtime.PendingSessionUserMessageCount = 1;
        host.Runtime.AssistantTurnStarted = true;
        host.QueuePrompt("answer me now");
        var message = host.ViewModel.Messages.Single(item => item.Content == "answer me now");

        Assert.True(message.CanSendNow);

        await host.SendNowAsync(message);

        Assert.False(host.Runtime.IsBusy);
        Assert.Equal(MessageSteerState.Queued, message.SteerState);
        Assert.Contains("answer me now", host.QueuedPrompts());
    }

    [Fact]
    public async Task BackgroundActivityRefresh_ListsConcreteTasksWithoutMakingTheAssistantBusy()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        rpc.RunningShells.Add("preview");
        host.AttachSession(rpc);
        host.MarkTurnEndedWithBackgroundWorkPending();

        await host.ViewModel.RefreshBackgroundActivityAsync();

        var item = Assert.Single(host.ViewModel.RunningSessionActivities);
        Assert.Equal("preview", item.Id);
        Assert.Equal("Debug process", item.Title);
        Assert.Equal("Start-Sleep -Seconds 300", item.Detail);
        Assert.False(host.ViewModel.IsBusy);
        Assert.Equal(0, rpc.AbortCount);

        rpc.RunningShells.Clear();
        await host.ViewModel.RefreshBackgroundActivityAsync();
        Assert.Empty(host.ViewModel.RunningSessionActivities);
        Assert.True(host.ViewModel.HasBackgroundActivityNotice);
    }

    [Fact]
    public async Task BackgroundActivityRefresh_ShowsWhatACommandIsDoingFromItsLiveOutput()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        rpc.RunningShells.Add("preview");
        rpc.ShellOutputs["preview"] = "Building...\nNow listening on: http://localhost:5000\n";
        host.AttachSession(rpc);
        host.MarkTurnEndedWithBackgroundWorkPending();

        await host.ViewModel.RefreshBackgroundActivityAsync();

        var item = Assert.Single(host.ViewModel.RunningSessionActivities);
        Assert.Equal("Now listening on: http://localhost:5000", item.Activity);
        Assert.Equal("Building...\nNow listening on: http://localhost:5000", item.Output);
        Assert.True(item.CanExpand);

        // A later read that reports nothing keeps the row's last known output.
        rpc.ShellOutputs.Clear();
        await host.ViewModel.RefreshBackgroundActivityAsync();
        Assert.Same(item, Assert.Single(host.ViewModel.RunningSessionActivities));
        Assert.Equal("Now listening on: http://localhost:5000", item.Activity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackgroundActivityRefresh_IgnoresAResultAfterSessionEndsOrChatChanges(bool switchChat)
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                using var host = DeferredSendHost.Create();
                using var rpc = new AbortRpc
                {
                    TaskListReply = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously)
                };
                rpc.RunningShells.Add("preview");
                host.AttachSession(rpc);
                host.MarkTurnEndedWithBackgroundWorkPending();
                var refresh = host.ViewModel.RefreshBackgroundActivityAsync();
                await rpc.TaskListReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

                if (switchChat)
                    host.ViewModel.CurrentChat = new Chat { IsSessionActive = true };
                else
                    host.ViewModel.IsSessionActive = false;
                rpc.TaskListReply.SetResult(rpc.BuildTaskList());
                await refresh;

                Assert.Empty(host.ViewModel.RunningSessionActivities);
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    [Fact]
    public async Task BackgroundActivityRefresh_FailureKeepsLastKnownItemsAndReportsUnavailable()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        rpc.RunningShells.Add("preview");
        host.AttachSession(rpc);
        host.MarkTurnEndedWithBackgroundWorkPending();
        await host.ViewModel.RefreshBackgroundActivityAsync();
        var item = Assert.Single(host.ViewModel.RunningSessionActivities);

        rpc.Disconnect();
        await host.ViewModel.RefreshBackgroundActivityAsync();

        Assert.Same(item, Assert.Single(host.ViewModel.RunningSessionActivities));
        Assert.True(host.ViewModel.HasBackgroundActivityNotice);
        Assert.Equal(Lumi.Localization.Loc.Get("Chat_BackgroundActivityUnavailable"), host.ViewModel.BackgroundActivityNotice);
        Assert.True(host.ViewModel.IsSessionActive);
        Assert.False(host.ViewModel.IsBusy);
    }

    [Fact]
    public async Task ExternalSend_HardInvalidationDuringPersistence_QueuesWithoutReplacingTheSession()
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                await TestCopilot.Shared.ConnectAsync();
                using var host = DeferredSendHost.Create();
                using var rpc = new AbortRpc();
                using var lifetime = new CancellationTokenSource();
                using var sendCancellation = new CancellationTokenSource();
                host.AttachSession(rpc);
                host.MarkTurnEndedWithBackgroundWorkPending();
                host.MarkRuntimeTerminal();
                host.Runtime.IsSessionActive = true;
                host.Runtime.HasPendingBackgroundWork = true;
                host.SetTurnCancellation(lifetime);
                var sequence = host.Runtime.LifecycleTurnSequence;
                var sessionId = host.Chat.CopilotSessionId;
                const string deviceId = "phone-config-race";
                const string requestId = "message-config-race";
                host.Chat.DraftRunOptions = ChatRunOptions.Autopilot;
                var configurationChanged = false;
                host.DataStore.IndexSaved += () =>
                {
                    if (configurationChanged || host.Chat.LastRemoteRequestId != requestId)
                        return;
                    configurationChanged = true;
                    host.QueueSessionRefresh(sameSession: false);
                };

                var accepted = false;
                var turnStarted = false;
                try
                {
                    await host.ViewModel.SendExternalMessageAsync(
                        host.Chat, "Keep the server alive", "Lumi Mobile", sendCancellation.Token,
                        onAccepted: () =>
                        {
                            accepted = true;
                            // Bound the unfixed path before it can start a real replacement session.
                            sendCancellation.Cancel();
                        },
                        remoteDeviceId: deviceId,
                        remoteRequestId: requestId,
                        onTurnStarted: () => turnStarted = true);
                }
                catch (OperationCanceledException) when (sendCancellation.IsCancellationRequested)
                {
                }

                Assert.True(configurationChanged);
                Assert.True(accepted);
                // Queued behind work the chat is finishing, the message has no turn yet.
                Assert.False(turnStarted);
                Assert.Equal(sessionId, host.Chat.CopilotSessionId);
                Assert.Same(rpc.Agent, host.CachedSession);
                Assert.Equal(0, rpc.DestroyCount);
                Assert.Equal(0, rpc.SendCount);
                Assert.False(lifetime.IsCancellationRequested);
                Assert.False(host.ViewModel.IsBusy);
                Assert.True(host.IsChatRuntimeActive());
                Assert.Equal(sequence, host.Runtime.LifecycleTurnSequence);
                Assert.Equal(["Keep the server alive"], host.QueuedPrompts());
                var message = Assert.Single(host.Chat.Messages);
                Assert.Equal(ChatRunOptions.Autopilot, host.Chat.DraftRunOptions);
                Assert.Equal(ChatRunOptions.None, message.RunOptions);
                Assert.Equal(MessageSteerState.Queued, message.SteerDelivery);
                Assert.Equal(requestId, message.RemoteRequestId);
                Assert.Equal(deviceId, host.Chat.LastRemoteDeviceId);
                Assert.Equal(requestId, host.Chat.LastRemoteRequestId);

                using var main = new MainViewModel(
                    host.DataStore, TestCopilot.Shared, new UpdateService(),
                    initializeCopilotOnStartup: false);
                main.ChatSurfaceRegistry.Attach(host.ViewModel);
                var retry = await new RemoteCommandRouter(host.DataStore, main).ExecuteAsync(
                    new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    {
                        AuthenticatedDeviceId = deviceId, RequestId = requestId
                    }.With("chatId", host.Chat.Id.ToString()).With("message", message.Content),
                    CancellationToken.None);
                Assert.True(retry.Ok, retry.Error);
                Assert.Single(host.Chat.Messages);
                Assert.Single(host.QueuedPrompts());
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalSend_StartsTheTurnAndPublishesItsRecencyBeforeAcceptance(bool fromPhone)
    {
        // Whoever follows the turn hears it began before the sender is answered, and before the turn can end.
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                await TestCopilot.Shared.ConnectAsync();
                using var storage = fromPhone
                    ? new ChatStore(Path.Combine(TestProfile.Root, $"remote-send-{Guid.NewGuid():N}.db"))
                    : null;
                using var host = DeferredSendHost.Create(new Chat
                {
                    Title = "Continuing an older chat",
                    UpdatedAt = DateTimeOffset.Now.AddDays(-2),
                    Messages = [new() { Role = "user", Content = "Previous message" }],
                    MessageCount = 1
                }, storage);
                var recent = new Chat { Title = "Another chat", UpdatedAt = DateTimeOffset.Now.AddMinutes(-1) };
                host.DataStore.Data.Chats.Add(recent);
                using var main = new MainViewModel(
                    host.DataStore, TestCopilot.Shared, new UpdateService(),
                    initializeCopilotOnStartup: false);
                using var cancellation = new CancellationTokenSource();
                var turnStarted = false;
                var startedWhenTaken = false;
                RemoteChatPage? pageWhenTaken = null;
                DateTimeOffset? persistedActivityWhenTaken = null;
                try
                {
                    await host.ViewModel.SendExternalMessageAsync(
                        host.Chat, "Plan a weekend in Eilat", fromPhone ? "Lumi Mobile" : "Lumi Manager",
                        cancellation.Token,
                        onAccepted: () =>
                        {
                            startedWhenTaken = turnStarted;
                            pageWhenTaken = RemoteProjector.BuildChatPage(host.DataStore, main, 0, 2, null, null);
                            persistedActivityWhenTaken = storage?.LoadChats()
                                .Single(row => row.Chat.Id == host.Chat.Id).Chat.UpdatedAt;
                            // Stop at the acceptance boundary, before any model request.
                            cancellation.Cancel();
                        },
                        remoteDeviceId: fromPhone ? "phone" : null,
                        remoteRequestId: fromPhone ? "accepted-send" : null,
                        onTurnStarted: () => turnStarted = true);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                }

                Assert.True(startedWhenTaken);
                Assert.NotNull(pageWhenTaken);
                Assert.Equal(pageWhenTaken.TodayGroupLabel, pageWhenTaken.Groups[0].Label);
                Assert.Equal([host.Chat.Id, recent.Id],
                    pageWhenTaken.Groups.SelectMany(group => group.Chats).Select(chat => chat.Id));
                if (fromPhone)
                    Assert.Equal(pageWhenTaken.Groups[0].Chats[0].UpdatedAt, persistedActivityWhenTaken);
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    [Fact]
    public async Task RemoteStop_WhileSavingAReceipt_CancelsBothTheStartAndTheLiveSession()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            using var storage = new ChatStore(Path.Combine(TestProfile.Root, $"phone-stop-{Guid.NewGuid():N}.db"));
            using var host = DeferredSendHost.Create(storage: storage);
            using var rpc = new AbortRpc();
            rpc.RunningShells.Add("build");
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.Runtime.HasPendingBackgroundWork = true;
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();
            var chat = host.Chat;
            chat.Messages.Add(new() { Role = "user", Content = "Run the build" });
            await host.DataStore.SaveChatAsync(chat);
            using var main = new MainViewModel(host.DataStore, TestCopilot.Shared, new UpdateService(),
                initializeCopilotOnStartup: false, startBackgroundJobs: false);
            main.ChatSurfaceRegistry.Attach(host.ViewModel);
            var router = new RemoteCommandRouter(host.DataStore, main);

            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = storage.Writer.Enqueue(null, (_, _) => release.Task.Wait(TimeSpan.FromSeconds(10)));
            var send = host.ViewModel.StartExternalMessageAsync(chat, "Next step", "Lumi Mobile",
                remoteDeviceId: "phone", remoteRequestId: "cancelled");
            RemoteCommandResult stopped;
            try
            {
                Assert.Equal("cancelled", chat.LastRemoteRequestId);
                Assert.False(send.IsCompleted);
                stopped = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.StopGeneration)
                    .With("chatId", chat.Id.ToString()), CancellationToken.None);
            }
            finally
            {
                release.TrySetResult();
                await held;
            }

            Assert.False((await send).Accepted);
            Assert.Empty(rpc.SentMessages);
            Assert.Null(Assert.Single(storage.LoadChats()).Chat.LastRemoteRequestId);
            Assert.Equal("Run the build", Assert.Single(await storage.ReadAllAsync(chat.Id)).Content);
            Assert.True(stopped.Ok, stopped.Error);
            Assert.Equal(1, rpc.AbortCount);
            Assert.Equal(["build"], rpc.CancelledShells);
            Assert.False(chat.IsSessionActive);
            Assert.Equal(Loc.Remote_GenerationStopped, stopped.Message);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RemoteStop_RejectedTaskCancellation_ReturnsFailureWhileSessionRemainsActive()
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                using var host = DeferredSendHost.Create();
                using var rpc = new AbortRpc { RejectTaskCancellation = true };
                rpc.RunningShells.Add("preview");
                host.AttachSession(rpc);
                host.MarkTurnEndedWithBackgroundWorkPending();
                using var main = new MainViewModel(
                    host.DataStore, TestCopilot.Shared, new UpdateService(),
                    initializeCopilotOnStartup: false);
                main.ChatSurfaceRegistry.Attach(host.ViewModel);
                var router = new RemoteCommandRouter(host.DataStore, main);

                var result = await router.ExecuteAsync(
                    new RemoteCommand(RemoteProtocol.Actions.StopGeneration)
                        .With("chatId", host.Chat.Id.ToString()),
                    CancellationToken.None);

                Assert.False(result.Ok);
                Assert.Equal(host.Chat.Id, result.ChatId);
                Assert.NotNull(result.Error);
                Assert.True(host.ViewModel.IsSessionActive);
                Assert.True(host.ViewModel.HasBackgroundActivity);
                Assert.Contains("preview", rpc.RunningShells);
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    [Fact]
    public async Task RemoteStop_DetachedCommandCopilotKeeps_TriesEachTimeAndSaysItStillRuns()
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                using var host = DeferredSendHost.Create();
                using var rpc = new AbortRpc { ReportsDetachedShells = true, RejectTaskCancellation = true };
                rpc.RunningShells.Add("preview");
                host.AttachSession(rpc);
                host.MarkTurnEndedWithBackgroundWorkPending();
                using var main = new MainViewModel(
                    host.DataStore, TestCopilot.Shared, new UpdateService(),
                    initializeCopilotOnStartup: false);
                main.ChatSurfaceRegistry.Attach(host.ViewModel);
                var router = new RemoteCommandRouter(host.DataStore, main);

                for (var attempt = 1; attempt <= 2; attempt++)
                {
                    var result = await router.ExecuteAsync(
                        new RemoteCommand(RemoteProtocol.Actions.StopGeneration)
                            .With("chatId", host.Chat.Id.ToString()),
                        CancellationToken.None);

                    Assert.True(result.Ok);
                    Assert.Equal(Loc.Remote_GenerationStopped, result.Message);
                    Assert.Equal(Loc.Chat_BackgroundCommandsKept, result.Error);
                    Assert.Equal(attempt, rpc.AbortCount);
                }
                Assert.True(host.ViewModel.IsSessionActive);
                Assert.Contains("preview", rpc.RunningShells);
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    [Fact]
    public async Task StopPausedSession_ClearsPause_WithoutSendingAResumeMessage()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.MarkRuntimeBusy();
        host.ViewModel.SetChatPaused(host.Chat, true);

        Assert.Null(await host.StopGenerationAsync());

        Assert.False(host.Chat.IsPaused);
        Assert.False(host.Chat.IsPausePending);
        Assert.False(host.IsChatRuntimeActive());
        Assert.Equal(1, rpc.AbortCount);
        Assert.Equal(0, rpc.SendCount);
        Assert.Empty(host.Chat.Messages);
    }

    [Fact]
    public async Task PauseResume_InterruptsWork_SettlesCards_AndContinuesWithZeroMessagesTwice()
    {
        await TestCopilot.Shared.ConnectAsync();
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.MarkRuntimeBusy();
        host.PrepareFreshTurn();
        rpc.RunningShells.Add("owned-command");
        var command = new ChatMessage
        {
            Role = "tool", ToolName = "powershell", ToolStatus = "InProgress",
            Content = "waiting command", ToolCallId = "owned-command", ToolStartedAt = DateTimeOffset.UtcNow
        };
        host.Chat.Messages.Add(command);
        host.ViewModel.Messages.Add(new ChatMessageViewModel(command));

        Assert.Null(await host.ViewModel.TrySetChatPausedAsync(host.Chat, true));
        Assert.True(host.Chat.IsPaused);
        Assert.False(host.Chat.IsPausePending);
        Assert.True(host.Chat.PauseNeedsContinuation);
        Assert.False(host.Chat.IsSessionActive);
        Assert.False(host.IsChatRuntimeActive());
        Assert.Equal("Stopped", command.ToolStatus);
        Assert.NotNull(command.ToolDurationMs);
        Assert.Empty(rpc.RunningShells);
        Assert.True(rpc.DrainPaused);
        Assert.Equal(0, rpc.SendCount);

        Assert.Null(await host.ViewModel.TrySetChatPausedAsync(host.Chat, false));
        Assert.False(host.Chat.IsPaused);
        Assert.False(host.Chat.PauseNeedsContinuation);
        Assert.True(host.Runtime.IsContinuationTurn);
        Assert.Equal(1, rpc.EmptyBatchCount);
        Assert.Equal(0, rpc.BatchMessageCount);
        Assert.False(rpc.DrainPaused);
        Assert.Single(host.Chat.Messages);
        Assert.Same(rpc.Agent, host.CachedSession);

        Assert.Null(await host.ViewModel.TrySetChatPausedAsync(host.Chat, true));
        Assert.True(host.Chat.PauseNeedsContinuation);
        Assert.Equal(2, rpc.AbortCount);
        Assert.Null(await host.ViewModel.TrySetChatPausedAsync(host.Chat, false));
        Assert.Equal(2, rpc.EmptyBatchCount);
        Assert.Equal(0, rpc.SendCount);
        Assert.Equal(0, rpc.BatchMessageCount);
        Assert.Single(host.Chat.Messages);
    }

    [Fact]
    public async Task NativeContinuation_StepEndKeepsWorking_AndFinalIdleSettlesWithoutAUserEcho()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.MarkRuntimeBusy();
            host.PrepareFreshTurn();
            Assert.Null(await host.ViewModel.TrySetChatPausedAsync(host.Chat, true));
            Assert.Null(await host.ViewModel.TrySetChatPausedAsync(host.Chat, false));
            Assert.Equal(UnfinishedChatTurn.None, host.Chat.UnfinishedTurn);
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "native-continuation" } });
            rpc.Emit(new AssistantTurnEndEvent { Data = new AssistantTurnEndData { TurnId = "native-continuation" } });
            Dispatcher.UIThread.RunJobs();

            Assert.True(host.Runtime.IsContinuationTurn);
            Assert.True(host.ViewModel.IsBusy);
            Assert.True(host.Chat.IsSessionActive);
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();
            Assert.False(host.Runtime.IsContinuationTurn);
            Assert.False(host.ViewModel.IsBusy);
            Assert.False(host.Chat.IsRunning);
            Assert.False(host.Chat.IsSessionActive);
            Assert.Equal(0, rpc.BatchMessageCount);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopilotInitiatedReply_AfterSessionIdle_FinishesWithoutOfferingResume(bool assistantIdleFirst)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            host.DataStore.Data.Settings.SuggestFollowUps = false;
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "original" } });
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();
            Assert.False(host.IsChatRuntimeActive());

            // Copilot can report a background result without another send from Lumi.
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "report" } });
            rpc.Emit(new AssistantMessageEvent
            {
                Data = new AssistantMessageData { MessageId = "result", Content = "The build passed.", Phase = "final_answer" }
            });
            rpc.Emit(new AssistantTurnEndEvent { Data = new AssistantTurnEndData { TurnId = "report" } });
            Dispatcher.UIThread.RunJobs();
            Assert.True(host.ViewModel.IsBusy);
            Assert.False(host.ViewModel.ShowContinuationStatus);

            if (assistantIdleFirst)
            {
                rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
                Dispatcher.UIThread.RunJobs();
                Assert.False(host.ViewModel.IsBusy);
                Assert.Equal(UnfinishedChatTurn.None, host.Chat.UnfinishedTurn);
                Assert.True(host.Chat.IsSessionActive);
            }
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();

            Assert.False(host.ViewModel.ShowContinuationStatus);
            Assert.Equal(UnfinishedChatTurn.None, host.Chat.UnfinishedTurn);
            Assert.False(host.IsChatRuntimeActive());
            Assert.Equal("The build passed.", Assert.Single(host.Chat.Messages).Content);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(UnfinishedChatTurn.Interactive, false, false)]
    [InlineData(UnfinishedChatTurn.Interactive, true, true)]
    [InlineData(UnfinishedChatTurn.Autopilot, false, true)]
    public async Task RecoveryWithoutIdle_OnlyAFinishedInteractiveAnswerClearsResume(
        UnfinishedChatTurn turn, bool progress, bool expectResume)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            host.DataStore.Data.Settings.SuggestFollowUps = false;
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.Chat.UnfinishedTurn = turn;
            Assert.True(host.ViewModel.ShowContinuationStatus);

            await host.RecoverStepAsync(new RecoveredAssistantMessage("Build result", IsProgress: progress));
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(expectResume, host.ViewModel.ShowContinuationStatus);
            Assert.Equal(expectResume ? turn : UnfinishedChatTurn.None, host.Chat.UnfinishedTurn);
            Assert.Equal("Build result", Assert.Single(host.Chat.Messages).Content);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ReconnectWithEarlierReplies_RecoversOnlyTheMissingAnswerAndClearsResume()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            host.DataStore.Data.Settings.SuggestFollowUps = false;
            var history = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var rpc = new AbortRpc { EventsReply = history };
            host.AttachSession(rpc, subscribe: true);
            host.Chat.Messages.AddRange([
                new() { Role = "user", Content = "First question" },
                new() { Role = "assistant", Content = "First answer" },
                new() { Role = "user", Content = "Check the build" }
            ]);
            host.Chat.UnfinishedTurn = UnfinishedChatTurn.Interactive;

            static object Recorded(string type, object data)
                => new { id = Guid.NewGuid(), type, timestamp = DateTimeOffset.UtcNow, data };

            history.SetResult(new
            {
                events = new[]
                {
                    Recorded("user.message", new { content = "First question" }),
                    Recorded("assistant.message", new { messageId = "first", content = "First answer" }),
                    Recorded("user.message", new { content = "Check the build" }),
                    Recorded("assistant.message", new { messageId = "second", content = "Build passed.", phase = "final_answer" }),
                    Recorded("assistant.turn_end", new { turnId = "build" })
                }
            });
            var recovery = host.WaitForRecoveredTurnAsync(userCount: 2, previousAssistantCount: 1);
            rpc.Emit(new AssistantTurnEndEvent { Data = new AssistantTurnEndData { TurnId = "build" } });
            await recovery.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(["First question", "First answer", "Check the build", "Build passed."],
                host.Chat.Messages.Select(message => message.Content));
            Assert.False(host.ViewModel.ShowContinuationStatus);
            Assert.Equal(UnfinishedChatTurn.None, host.Chat.UnfinishedTurn);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RecoveryWithoutIdle_InterruptedStreamIsNotACompletedReply()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            host.DataStore.Data.Settings.SuggestFollowUps = false;
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.Chat.UnfinishedTurn = UnfinishedChatTurn.Interactive;
            host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Build", IsInterrupted = true });

            await host.RecoverStepAsync(new RecoveredAssistantMessage("Build result", IsProgress: false));
            Dispatcher.UIThread.RunJobs();

            Assert.True(host.ViewModel.ShowContinuationStatus);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task StoppedReply_OffersNativeContinuationUntilTheReplyFinishes()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.ViewModel.PromptText = "Unsent draft";
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "step" } });
            rpc.Emit(new AssistantTurnEndEvent { Data = new AssistantTurnEndData { TurnId = "step" } });
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(UnfinishedChatTurn.Interactive, host.Chat.UnfinishedTurn);
            Assert.False(host.ViewModel.ShowContinuationStatus);

            Assert.Null(await host.StopGenerationAsync());
            Dispatcher.UIThread.RunJobs();
            Assert.True(host.ViewModel.ShowContinuationStatus);
            Assert.False(host.Chat.IsPaused);
            Assert.Equal(0, rpc.EmptyBatchCount);

            await host.ViewModel.ResumeChatCommand.ExecuteAsync(null);
            Assert.Equal(1, rpc.EmptyBatchCount);
            Assert.Equal(0, rpc.BatchMessageCount);
            Assert.Equal(0, rpc.SendCount);
            Assert.Empty(host.Chat.Messages);
            Assert.Equal("Unsent draft", host.ViewModel.PromptText);
            Assert.False(host.ViewModel.ShowContinuationStatus);

            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "resumed" } });
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(UnfinishedChatTurn.None, host.Chat.UnfinishedTurn);
            Assert.True(host.Chat.IsSessionActive);

            Assert.Null(await host.StopGenerationAsync());
            Dispatcher.UIThread.RunJobs();
            Assert.False(host.ViewModel.ShowContinuationStatus);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task InterruptedReply_RestoresSavedQueueAndDrainsItInOrderAfterResume()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            var path = Path.Combine(TestProfile.Root, $"waiting-sends-{Guid.NewGuid():N}.db");
            var attachment = Path.Combine(TestProfile.Root, "follow-up.txt");
            Guid chatId;
            using (var store = new ChatStore(path))
            using (var original = DeferredSendHost.Create(storage: store))
            using (var rpc = new AbortRpc())
            {
                original.DataStore.Data.Settings.AutoSaveChats = true;
                original.AttachSession(rpc, subscribe: true);
                original.Chat.Messages.Add(new ChatMessage { Role = "user", Content = "Original request" });
                chatId = original.Chat.Id;
                original.PrepareFreshTurn();
                original.MarkRuntimeBusy();
                rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "interrupted" } });
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(UnfinishedChatTurn.Interactive, original.Chat.UnfinishedTurn);

                original.ViewModel.PromptText = "First follow-up";
                original.ViewModel.AddAttachment(attachment);
                await original.ViewModel.QueueMessageCommand.ExecuteAsync(null);
                original.ViewModel.PromptText = "Remove me";
                await original.ViewModel.QueueMessageCommand.ExecuteAsync(null);
                Assert.True(original.ViewModel.QueueExternalMessage(original.Chat, "Second follow-up", "Phone", "request-1"));
                original.ViewModel.QueuedSends[1].RemoveCommand.Execute(null);

                Assert.Equal("Original request", Assert.Single(await store.ReadAllAsync(chatId)).Content);
            }

            using var reopenedStore = new ChatStore(path);
            var chat = Assert.Single(reopenedStore.LoadChats()).Chat;
            using var reopened = DeferredSendHost.Create(chat, reopenedStore);
            var firstSendReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resumedRpc = new AbortRpc(sessionId: chat.CopilotSessionId) { FirstSendReply = firstSendReply.Task };
            reopened.DataStore.Data.Settings.AutoSaveChats = true;
            await reopened.ViewModel.LoadChatAsync(chat);
            Assert.True(reopened.ViewModel.ShowContinuationStatus);
            Assert.Equal(["First follow-up", "Second follow-up"], reopened.ViewModel.QueuedSends.Select(item => item.Text));
            Assert.Equal([attachment], chat.WaitingSends[0].Attachments);
            Assert.Equal("request-1", chat.WaitingSends[1].RemoteRequestId);
            Assert.Equal("Original request", Assert.Single(chat.Messages).Content);
            reopened.AttachSession(resumedRpc, subscribe: true);
            await reopened.DrainAsync();
            Assert.Equal(0, resumedRpc.SendCount);

            await reopened.ViewModel.ResumeChatCommand.ExecuteAsync(null);
            Assert.Equal(1, resumedRpc.EmptyBatchCount);
            Assert.Equal(0, resumedRpc.SendCount);
            Assert.Equal(2, reopened.ViewModel.QueuedSends.Count);

            resumedRpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "continued" } });
            resumedRpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            await resumedRpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Second follow-up", Assert.Single(reopened.ViewModel.QueuedSends).Text);

            try
            {
                resumedRpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = "First follow-up" } });
                resumedRpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "first-follow-up" } });
                resumedRpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, resumedRpc.SendCount);
                Assert.Equal("Second follow-up", Assert.Single(reopened.ViewModel.QueuedSends).Text);
            }
            finally
            {
                firstSendReply.TrySetResult();
            }
            await resumedRpc.SecondSendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Empty(reopened.ViewModel.QueuedSends);
            Assert.Equal(["First follow-up", "Second follow-up"],
                resumedRpc.SentMessages.Select(message => message.GetProperty("prompt").GetString()));
            Assert.Equal(attachment, resumedRpc.SentMessages[0].GetProperty("attachments")[0].GetProperty("path").GetString());
            Assert.Equal(["Original request", "First follow-up", "Second follow-up"],
                (await reopenedStore.ReadAllAsync(chatId)).Where(message => message.Role == "user").Select(message => message.Content));
            Assert.Empty(Assert.Single(reopenedStore.LoadChats()).Chat.WaitingSends);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task UnexpectedAbort_KeepsWaitingFollowUpAboveTheComposer()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "aborted" } });
            Dispatcher.UIThread.RunJobs();
            host.ViewModel.PromptText = "Wait for the reply";
            await host.ViewModel.QueueMessageCommand.ExecuteAsync(null);

            rpc.Emit(new AbortEvent { Data = new AbortData { Reason = new AbortReason("runtime_failure") } });
            Dispatcher.UIThread.RunJobs();
            await host.DrainAsync();

            Assert.True(host.ViewModel.ShowContinuationStatus);
            Assert.Equal("Wait for the reply", Assert.Single(host.ViewModel.QueuedSends).Text);
            Assert.DoesNotContain(host.Chat.Messages, message => message.Role == "user");
            Assert.False(host.ViewModel.OwnsLiveChat(host.Chat.Id));
            Assert.Equal(0, rpc.SendCount);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ExplicitStop_SendsTheWaitingFollowUpWithoutResumingTheStoppedReply()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "stopped" } });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(UnfinishedChatTurn.Interactive, host.Chat.UnfinishedTurn);
            host.ViewModel.PromptText = "Send after Stop";
            await host.ViewModel.QueueMessageCommand.ExecuteAsync(null);

            Assert.Null(await host.StopGenerationAsync());
            await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, rpc.AbortCount);
            Assert.Equal(0, rpc.EmptyBatchCount);
            Assert.Equal("Send after Stop", Assert.Single(host.Chat.Messages).Content);
            Assert.Empty(host.ViewModel.QueuedSends);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PausedReply_ThatFinishesBeforeResumeAcknowledgement_StillSendsItsFollowUp()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            using var host = DeferredSendHost.Create();
            var acknowledgement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var rpc = new AbortRpc { ContinuationReply = acknowledgement.Task };
            host.AttachSession(rpc, subscribe: true);
            host.MarkRuntimeBusy();
            host.PrepareFreshTurn();

            Assert.Null(await host.ViewModel.TrySetChatPausedAsync(host.Chat, true));
            host.ViewModel.PromptText = "Send after the resumed reply";
            await host.ViewModel.SendMessageCommand.ExecuteAsync(null);
            var resume = host.ViewModel.TrySetChatPausedAsync(host.Chat, false);
            try
            {
                await rpc.ContinuationReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "resumed-step" } });
                rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
                Dispatcher.UIThread.RunJobs();
                Assert.False(resume.IsCompleted);
                Assert.Equal(0, rpc.SendCount);
            }
            finally
            {
                acknowledgement.TrySetResult();
            }

            Assert.Null(await resume);
            await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Send after the resumed reply", Assert.Single(host.Chat.Messages).Content);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AutoSaveOff_SettingsSaveDoesNotPersistWaitingFollowUpInAnExistingChat()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var dataStore = new DataStore();
            var originalSetting = dataStore.Data.Settings.AutoSaveChats;
            var chat = new Chat { Messages = [new ChatMessage { Role = "user", Content = "Already saved" }] };
            dataStore.Data.Chats.Add(chat);
            try
            {
                await dataStore.SaveChatAsync(chat);
                dataStore.Data.Settings.AutoSaveChats = false;
                using var vm = new ChatViewModel(dataStore, TestCopilot.Shared) { CurrentChat = chat };
                Assert.True(vm.QueueExternalMessage(chat, "Keep in memory only", "Phone"));

                // An unrelated chat metadata change can still be saved with transcript auto-save off.
                chat.Title = "Renamed chat";
                dataStore.MarkChatChanged(chat);
                await dataStore.SaveAsync();

                using var store = new ChatStore(DataStore.ChatDatabasePath);
                var stored = Assert.Single(store.LoadChats(), row => row.Chat.Id == chat.Id).Chat;
                Assert.Equal("Renamed chat", stored.Title);
                Assert.Empty(stored.WaitingSends);
                Assert.Equal("Already saved", Assert.Single(await store.ReadAllAsync(chat.Id)).Content);
                Assert.Equal("Keep in memory only", Assert.Single(vm.QueuedSends).Text);
            }
            finally
            {
                dataStore.Data.Settings.AutoSaveChats = originalSetting;
                dataStore.Data.Chats.Remove(chat);
                dataStore.MarkChatDeleted(chat.Id);
                await dataStore.SaveAsync();
                dataStore.CloseChatStorage();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task InterruptedResume_SwitchingToAnotherProviderResumesTheSameSession()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc { LiveModel = RunningModel };
            host.AttachSession(rpc);
            host.Chat.UnfinishedTurn = UnfinishedChatTurn.Interactive;
            var settings = host.DataStore.Data.Settings;
            settings.ByokEndpoints.Add(new ByokEndpoint
            {
                Id = "e1", Name = "Local", ProviderType = "openai", BaseUrl = "https://api.example.com/v1",
                WireApi = "completions", ApiKeyMode = ByokApiKeyMode.None, IsEnabled = true
            });
            var model = new ByokModel { Id = "m1", EndpointId = "e1", ModelId = "local-model", DisplayName = "Local", IsEnabled = true };
            settings.ByokModels.Add(model);
            await host.PickModelAsync(RunningModel);
            await host.PickModelAsync(ByokConfigHelper.BuildModelToken(model));

            await host.ViewModel.ResumeChatCommand.ExecuteAsync(null);

            Assert.Equal(rpc.Session.SessionId, host.Chat.CopilotSessionId);
            Assert.Null(host.ViewModel.PauseError);
            Assert.Equal(1, rpc.EmptyBatchCount);
            Assert.Equal(ByokConfigHelper.GetSessionModelId(model), rpc.LiveModel);
            Assert.Empty(host.Chat.Messages);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedResume_AndSendWaitingForConnection_CannotBothStart(bool cancelResume)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc);
            host.Chat.UnfinishedTurn = UnfinishedChatTurn.Interactive;
            host.ViewModel.PromptText = "New message";
            connection.SetState(ConnectionState.Disconnected);
            var gate = (SemaphoreSlim)typeof(CopilotService)
                .GetField("_connectGate", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(TestCopilot.Shared)!;
            await gate.WaitAsync();
            Task send;
            Task resume;
            try
            {
                send = host.ViewModel.SendMessageCommand.ExecuteAsync(null);
                resume = host.ViewModel.ResumeChatCommand.ExecuteAsync(null);
                Assert.False(send.IsCompleted);
                Assert.False(resume.IsCompleted);
                if (cancelResume)
                {
                    Assert.True(host.ViewModel.CancelExternalSendReservation(host.Chat.Id));
                    await resume.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            finally
            {
                connection.SetState(ConnectionState.Connected);
                gate.Release();
            }

            await Task.WhenAll(send, resume).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(cancelResume ? 0 : 1, rpc.EmptyBatchCount);
            Assert.Equal(cancelResume ? 1 : 0, rpc.SendCount);
            if (!cancelResume)
                Assert.Equal("New message", host.ViewModel.PromptText);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ResumeDuringPause_WaitsForInterruptionBeforeContinuing()
    {
        await TestCopilot.Shared.ConnectAsync();
        using var host = DeferredSendHost.Create();
        var reply = new TaskCompletionSource<AbortResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rpc = new AbortRpc { AbortReply = reply };
        host.AttachSession(rpc);
        host.MarkRuntimeBusy();
        host.PrepareFreshTurn();

        var pause = host.ViewModel.TrySetChatPausedAsync(host.Chat, true);
        await rpc.AbortReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var resume = host.ViewModel.TrySetChatPausedAsync(host.Chat, false);
        Assert.True(host.Chat.IsPausePending);
        Assert.False(resume.IsCompleted);
        Assert.Equal(0, rpc.EmptyBatchCount);
        reply.SetResult(new AbortResult { Success = true });

        Assert.Null(await pause);
        Assert.Null(await resume);
        Assert.False(host.Chat.IsPaused);
        Assert.Equal(1, rpc.AbortCount);
        Assert.Equal(1, rpc.EmptyBatchCount);
        Assert.Equal(0, rpc.BatchMessageCount);
    }

    private static async Task SeedSessionAsync(IAgentSession session, string prompt)
    {
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? answer = null;
        using var replies = session.On<AssistantMessageEvent>(message => answer = message.Data.Content);
        using var completion = session.On<SessionIdleEvent>(_ => idle.TrySetResult());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await session.SendAsync(new MessageOptions { Prompt = prompt }, timeout.Token);
        await idle.Task.WaitAsync(timeout.Token);
        Assert.Equal("LOOPBACK_OK", answer);
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public async Task ResumingPausedChatAppliesPendingAccountChangesWithoutReplacingItsSession()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var inference = new ByokSubagentIntegrationTests.LoopbackResponsesServer();
            var model = AddOwnAccount(host);
            host.DataStore.Data.Settings.UseBYOKOnly = true;
            host.DataStore.Data.Settings.SuggestFollowUps = false;
            host.DataStore.Data.Settings.ByokEndpoints.Single().BaseUrl = inference.BaseUrl;
            host.DataStore.Data.Settings.ByokEndpoints.Single().WireApi = "responses";
            host.Chat.LastModelUsed = model;
            host.ViewModel.ApplyModelSelection(model, reasoningEffort: null);
            Assert.True(await host.ViewModel.EnsureSessionAsync(host.Chat, CancellationToken.None));
            var original = host.CachedSession!;
            await SeedSessionAsync(original, "Seed the test session.");

            host.Chat.PauseNeedsContinuation = true;
            host.ViewModel.SetChatPaused(host.Chat, true);
            host.QueueSessionRefresh(sameSession: true);

            var error = await host.ViewModel.TrySetChatPausedAsync(host.Chat, false);
            Assert.True(error is null, error);
            Assert.False(host.Chat.IsPaused);
            Assert.Equal(original.SessionId, host.CachedSession?.SessionId);
            Assert.NotSame(original, host.CachedSession);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EnablingOwnAccountsOnlyDisablesCopilotOnTheRunningSession()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = StartWorkingTurn(host);
        Assert.True(await host.PickModelAsync("gpt-5.4"));
        Assert.Equal(["gpt-5.4"], rpc.QueuedModelSwitches);
        host.DataStore.Data.Settings.UseBYOKOnly = true;

        host.ViewModel.OnUseByokOnlyChanged();

        await rpc.CapiDisabled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rpc.QueueItemRemoved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, rpc.AbortCount);
        Assert.Same(rpc.Agent, host.CachedSession);
        Assert.Null(host.Runtime.PendingModelSwitch);
        Assert.Equal(RemoteModelSwitchState.None, host.ViewModel.GetModelSwitchState(host.Chat));
        Assert.Empty(rpc.QueuedModelSwitches);
    }

    [Fact]
    public async Task CachedSessionWithoutSkippedByokModel_RefreshesSameSessionWhenThatModelIsSelected()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var inference = new ByokSubagentIntegrationTests.LoopbackResponsesServer();
            var modelToken = AddOwnAccount(host);
            host.DataStore.Data.Settings.UseBYOKOnly = true;
            host.DataStore.Data.Settings.SuggestFollowUps = false;
            var endpoint = host.DataStore.Data.Settings.ByokEndpoints.Single();
            endpoint.BaseUrl = inference.BaseUrl;
            endpoint.WireApi = "responses";
            host.Chat.LastModelUsed = modelToken;
            host.ViewModel.ApplyModelSelection(modelToken, reasoningEffort: null);

            // Open a real tracked session and persist its state on the runtime.
            Assert.True(await host.ViewModel.EnsureSessionAsync(host.Chat, CancellationToken.None));
            var original = host.CachedSession!;
            await SeedSessionAsync(original, "Seed skipped-model refresh test.");

            // Simulate the BYOK model having been skipped when the session originally opened.
            host.Runtime.RegisteredByokModelIds = new HashSet<string>(StringComparer.Ordinal);
            Assert.False(host.IsSessionReadyForUse());

            // Calling EnsureSessionAsync directly (without a pending reconfiguration flag) must
            // detach/release the cached handle cleanly, keep the new MCP plan, and resume the same session.
            Assert.True(await host.ViewModel.EnsureSessionAsync(host.Chat, CancellationToken.None, allowCreateFallback: false));
            var refreshed = host.CachedSession!;
            Assert.Equal(original.SessionId, refreshed.SessionId);
            Assert.NotSame(original, refreshed);
            Assert.True(host.IsSessionReadyForUse());
            Assert.Contains(host.DataStore.Data.Settings.ByokModels.Single().Id, host.Runtime.RegisteredByokModelIds!);
            var mcpPlans = (System.Collections.IDictionary)typeof(ChatViewModel)
                .GetField("_sessionMcpPlans", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(host.ViewModel)!;
            Assert.True(mcpPlans.Contains(host.Chat.Id));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MixedByokChatShowsCopilotCreditsOnlyWhenTheRuntimeReportsThem()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        var model = AddOwnAccount(host);
        host.Chat.LastModelUsed = model;
        host.ViewModel.ApplyModelSelection(model, reasoningEffort: null);

        await host.ViewModel.RefreshChatCopilotUsageAsync(host.Chat, rpc.Agent);
        Assert.Null(host.Chat.CopilotCreditUsage);

        rpc.ReportedCopilotNanoAiu = 750_000_000;
        await host.ViewModel.RefreshChatCopilotUsageAsync(host.Chat, rpc.Agent);
        Assert.Equal(750_000_000, host.Chat.CopilotCreditUsage?.ReportedNanoAiu);
    }

    [Fact]
    public async Task ResumeDuringStop_WaitsForCleanup_AndDoesNotRestartTheCancelledTask()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            var reply = new TaskCompletionSource<AbortResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var rpc = new AbortRpc { AbortReply = reply };
            host.AttachSession(rpc);
            host.Chat.PauseNeedsContinuation = true;
            host.ViewModel.SetChatPaused(host.Chat, true);

            var stop = host.StopGenerationAsync();
            await rpc.AbortReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var resume = host.ViewModel.TrySetChatPausedAsync(host.Chat, false);
            try
            {
                Assert.False(stop.IsCompleted);
                Assert.False(resume.IsCompleted);
                Assert.Equal(0, rpc.EmptyBatchCount);
            }
            finally
            {
                reply.TrySetResult(new AbortResult { Success = true });
                await stop;
                await resume;
            }

            Assert.False(host.Chat.IsPaused);
            Assert.False(host.Chat.PauseNeedsContinuation);
            Assert.False(host.IsChatRuntimeActive());
            Assert.False(host.Runtime.IsContinuationTurn);
            Assert.Equal(0, rpc.EmptyBatchCount);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PausedQueue_ReloadPreservesFifoAttachmentsAndReply_AndDeliversEachMessageOnce()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            var attachmentPath = Path.Combine("C:\\attachments", "paused.txt");
            var reply = new MessageReply { MessageId = Guid.NewGuid(), Quote = "quoted answer", Author = "Lumi" };
            string messagesJson;
            using (var original = DeferredSendHost.Create())
            {
                original.ViewModel.SetChatPaused(original.Chat, true);
                original.ViewModel.AddAttachment(attachmentPath);
                original.QueuePrompt("first paused message");
                original.Chat.Messages[0].ReplyTo = reply;
                original.QueuePrompt("second paused message");
                messagesJson = JsonSerializer.Serialize(
                    original.Chat.Messages.Select(message => message.Clone()).ToList(),
                    AppDataJsonContext.Default.ListChatMessage);
            }

            var chat = new Chat { IsPaused = true };
            chat.Messages.AddRange(JsonSerializer.Deserialize(
                messagesJson, AppDataJsonContext.Default.ListChatMessage)!);
            using var restored = DeferredSendHost.Create(chat);
            await restored.ViewModel.LoadChatAsync(chat);
            await restored.ViewModel.LoadChatAsync(chat);
            Assert.Equal(["first paused message", "second paused message"], restored.QueuedPrompts());
            Assert.All(restored.ViewModel.Messages, message =>
                Assert.Equal(MessageSteerState.Queued, message.SteerState));
            Assert.Equal([attachmentPath], chat.Messages[0].Attachments);
            Assert.Equal(reply.Quote, chat.Messages[0].ReplyTo!.Quote);

            using var rpc = new AbortRpc();
            restored.AttachSession(rpc);
            Assert.Null(await restored.ViewModel.TrySetChatPausedAsync(chat, false));
            await restored.DrainAsync();
            Assert.Equal(1, rpc.SendCount);
            Assert.Equal(["second paused message"], restored.QueuedPrompts());
            restored.MarkRuntimeTerminal();
            restored.ApplyDisplayedRuntimeState();
            await restored.DrainAsync();
            restored.MarkRuntimeTerminal();
            restored.ApplyDisplayedRuntimeState();
            await restored.DrainAsync();

            Assert.Equal(2, rpc.SendCount);
            Assert.Empty(restored.QueuedPrompts());
            Assert.Equal(2, chat.Messages.Count(message => message.Role == "user"));
            Assert.Contains("first paused message", rpc.SentMessages[0].GetProperty("prompt").GetString());
            Assert.Contains(reply.Quote, rpc.SentMessages[0].GetProperty("prompt").GetString());
            Assert.Contains("second paused message", rpc.SentMessages[1].GetProperty("prompt").GetString());
            Assert.Equal(attachmentPath, rpc.SentMessages[0].GetProperty("attachments")[0].GetProperty("path").GetString());

            var deliveredJson = JsonSerializer.Serialize(chat.Messages, AppDataJsonContext.Default.ListChatMessage);
            var deliveredChat = new Chat { IsPaused = true };
            deliveredChat.Messages.AddRange(JsonSerializer.Deserialize(
                deliveredJson, AppDataJsonContext.Default.ListChatMessage)!);
            using var delivered = DeferredSendHost.Create(deliveredChat);
            await delivered.ViewModel.LoadChatAsync(deliveredChat);
            Assert.Empty(delivered.QueuedPrompts());
        }, CancellationToken.None);
    }

    [Fact]
    public void Pause_MakesAnExistingQueueDurable_AndFailureClearsItsPendingMarker()
    {
        using var host = DeferredSendHost.Create();
        host.QueuePrompt("queued before pause");
        var message = Assert.Single(host.Chat.Messages);
        Assert.False(message.IsPendingPausedSend);

        host.ViewModel.SetChatPaused(host.Chat, true);
        Assert.True(message.IsPendingPausedSend);
        Assert.True(message.Clone().IsPendingPausedSend);

        host.FailQueued();
        Assert.False(message.IsPendingPausedSend);
        Assert.Equal(MessageSteerState.Failed, message.SteerDelivery);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pause_CompletedAsyncLaunchIsInterrupted_ButCompletedCommandsStayCompleted(
        bool idleBeforeAbortAcknowledgement)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            Lumi.Localization.Loc.Load("en");
            using var host = DeferredSendHost.Create();
            var reply = new TaskCompletionSource<AbortResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var rpc = new AbortRpc { AbortReply = reply };
            host.AttachSession(rpc, subscribe: true);
            host.MarkTurnEndedWithBackgroundWorkPending();
            var launch = new ChatMessage
            {
                Role = "tool", ToolName = "powershell", ToolStatus = "Completed",
                Content = "{\"command\":\"Start-Sleep -Seconds 300\",\"mode\":\"async\"}",
                ToolCallId = "async-command", ToolDurationMs = 5
            };
            var completed = new ChatMessage
            {
                Role = "tool", ToolName = "powershell", ToolStatus = "Completed",
                Content = "{\"command\":\"Get-Date\"}", ToolCallId = "finished-command", ToolDurationMs = 10
            };
            host.Chat.Messages.AddRange([launch, completed]);
            host.RebuildTranscript();
            host.ViewModel.RebuildTranscript();
            host.TrackBackgroundShell(launch.ToolCallId!);
            rpc.RunningShells.Add(launch.ToolCallId!);
            var card = host.TerminalCard(launch.ToolCallId!);
            Assert.True(card.IsRunningInBackground);

            var pause = host.ViewModel.TrySetChatPausedAsync(host.Chat, true);
            await rpc.AbortReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (idleBeforeAbortAcknowledgement)
            {
                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
                Dispatcher.UIThread.RunJobs();
            }
            reply.SetResult(new AbortResult { Success = true });
            Assert.Null(await pause);

            Assert.Equal([launch.ToolCallId], rpc.CancelledShells);
            Assert.Equal("Stopped", launch.ToolStatus);
            Assert.Equal("Completed", completed.ToolStatus);
            Assert.Equal(10, completed.ToolDurationMs);
            Assert.False(card.IsRunningInBackground);
            Assert.Contains("Command interrupted", card.ToolName);
            Assert.Equal(StrataTheme.Controls.StrataAiToolCallStatus.Stopped, card.Status);
            Assert.Equal(launch.ToolDurationMs, card.DurationMs);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Pause_RejectedAttachedTaskCancellation_ReportsFailureInsteadOfClaimingPaused()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc { RejectTaskCancellation = true };
        rpc.RunningShells.Add("cannot-cancel");
        host.AttachSession(rpc);
        host.MarkTurnEndedWithBackgroundWorkPending();

        var error = await host.ViewModel.TrySetChatPausedAsync(host.Chat, true);

        Assert.NotNull(error);
        Assert.False(host.Chat.IsPaused);
        Assert.False(host.Chat.PauseNeedsContinuation);
        Assert.True(host.Runtime.HasPendingBackgroundWork);
        Assert.False(rpc.DrainPaused);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "CoreQA")]
    public async Task StopSession_CancelsRunningShellsInsteadOfOnlyAbortingTheAssistant(bool detached)
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc { ReportsDetachedShells = detached };
        rpc.RunningShells.Add("debug-process");
        host.AttachSession(rpc);
        host.MarkTurnEndedWithBackgroundWorkPending();

        var error = await host.StopGenerationAsync();

        Assert.Null(error);
        Assert.Equal(["debug-process"], rpc.CancelledShells);
        Assert.Empty(rpc.RunningShells);
        Assert.False(host.IsChatRuntimeActive());
    }

    [Fact]
    public async Task StopSession_DropsProgressPollsThatWereReadingDetachedTasks()
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                using var host = DeferredSendHost.Create();
                var progress = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var rpc = new AbortRpc { ReportsDetachedShells = true, TaskProgressReply = progress };
                host.AttachSession(rpc);
                host.MarkTurnEndedWithBackgroundWorkPending();
                foreach (var id in new[] { "first-shell", "second-shell" })
                {
                    rpc.RunningShells.Add(id);
                    host.Chat.Messages.Add(new ChatMessage
                    {
                        Role = "tool", ToolName = "powershell", ToolCallId = id, ToolStatus = "Completed",
                        Content = "{\"command\":\"Start-Sleep -Seconds 300\",\"mode\":\"async\",\"detach\":true}"
                    });
                }
                host.RebuildTranscript();
                host.ViewModel.RebuildTranscript();

                var refresh = host.ViewModel.RefreshBackgroundActivityAsync();
                await rpc.TaskProgressReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Null(await host.StopGenerationAsync());
                Assert.Empty(host.Runtime.RunningBackgroundShells);
                progress.SetResult(new { progress = new { type = "shell", recentOutput = "stale output", pid = 1234.0 } });
                await refresh;

                Assert.Empty(host.Runtime.RunningBackgroundShells);
                Assert.All(host.Chat.Messages, message =>
                    Assert.False(host.TerminalCard(message.ToolCallId!).IsRunningInBackground));
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    [Fact]
    [Trait("Category", "CoreQA")]
    public async Task StopSession_RejectedTaskCancellation_PreservesBackgroundActivityAndReportsFailure()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc { RejectTaskCancellation = true };
        rpc.RunningShells.Add("debug-process");
        host.AttachSession(rpc);
        host.MarkTurnEndedWithBackgroundWorkPending();
        host.QueuePrompt("must not replace a failed stop");

        var error = await host.StopGenerationAsync();

        Assert.NotNull(error);
        Assert.True(host.IsChatRuntimeActive());
        Assert.True(host.Runtime.HasPendingBackgroundWork);
        Assert.Equal(MessageSteerState.Failed, Assert.Single(host.ViewModel.Messages).SteerState);
    }

    /// <summary>
    /// Once Copilot aborts a running turn it keeps detached commands running and refuses to cancel them, then
    /// reports the session idle anyway, during the stop or after it. The stop settles and the reply can be
    /// resumed, but such a command must not read as stopped: it stays listed as running, with why, until
    /// Copilot's task list no longer shows it running. The activity poll usually finds that first, before the
    /// turn Copilot starts to report it, which still finishes as a reply.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task StopSession_DetachedCommandCopilotKeeps_SettlesButStaysListedAsRunning(bool pause, bool idleAfterStop)
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                using var host = DeferredSendHost.Create();
                // Copilot's own turn below finishes a reply: keep it from asking the shared Copilot for suggestions.
                host.DataStore.Data.Settings.SuggestFollowUps = false;
                var reply = new TaskCompletionSource<AbortResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var rpc = new AbortRpc { ReportsDetachedShells = true, RejectTaskCancellation = true, AbortReply = reply };
                host.AttachSession(rpc, subscribe: true);
                host.MarkTurnEndedWithBackgroundWorkPending();
                host.Chat.UnfinishedTurn = UnfinishedChatTurn.Interactive;
                var launch = new ChatMessage
                {
                    Role = "tool", ToolName = "powershell", ToolStatus = "Completed", ToolCallId = "launch-dev-server",
                    Content = "{\"command\":\"Start-Sleep -Seconds 300\",\"mode\":\"async\",\"detach\":true}"
                };
                host.Chat.Messages.Add(launch);
                host.RebuildTranscript();
                host.ViewModel.RebuildTranscript();
                host.TrackBackgroundShell(launch.ToolCallId!);
                rpc.RunningShells.Add("dev-server");
                var card = host.TerminalCard(launch.ToolCallId!);

                var stop = pause ? host.ViewModel.TrySetChatPausedAsync(host.Chat, true) : host.StopGenerationAsync();
                await rpc.AbortReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (!idleAfterStop)
                    EmitStoppedTurnIdle();
                reply.SetResult(new AbortResult { Success = true });
                Assert.Null(await stop);
                if (idleAfterStop)
                    EmitStoppedTurnIdle();
                await WaitUntilAsync(() => card.IsRunningInBackground
                                           && host.ViewModel.BackgroundActivityNotice == Loc.Chat_BackgroundCommandsKept);

                Assert.Equal(pause, host.Chat.IsPaused);
                Assert.False(host.Chat.IsPausePending);
                Assert.False(host.Runtime.IsBusy);
                Assert.True(host.Runtime.IsSessionActive);
                // Paused, or "Reply interrupted · Resume".
                Assert.True(host.ViewModel.ShowContinuationStatus);
                Assert.Empty(rpc.CancelledShells);
                Assert.Equal("Completed", launch.ToolStatus);
                Assert.Equal("dev-server", Assert.Single(host.ViewModel.RunningSessionActivities).Id);

                // The command ends. Between replies, the activity poll finds that in Copilot's task list.
                rpc.RunningShells.Remove("dev-server");
                await PollActivityUntilAsync(host.ViewModel, () => !host.Runtime.IsSessionActive);
                Assert.False(host.ViewModel.KeepsDetachedCommands(host.Chat.Id));
                Assert.False(card.IsRunningInBackground);
                Assert.Empty(host.ViewModel.RunningSessionActivities);
                if (!pause)
                {
                    // Copilot then reports that in a turn of its own, which is no stopped reply: it finishes as one.
                    rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "command-ended" } });
                    rpc.Emit(new AssistantMessageEvent
                    {
                        Data = new AssistantMessageData { MessageId = "report", Content = "The dev server stopped." }
                    });
                    rpc.Emit(new AssistantTurnEndEvent { Data = new AssistantTurnEndData { TurnId = "command-ended" } });
                    rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
                    rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
                    await WaitUntilAsync(() => !host.Runtime.IsBusy && host.Chat.UnfinishedTurn == UnfinishedChatTurn.None);
                    Assert.False(host.Runtime.IsSessionActive);
                    Assert.False(host.ViewModel.ShowContinuationStatus);
                }

                void EmitStoppedTurnIdle()
                {
                    rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData { Aborted = true } });
                    Dispatcher.UIThread.RunJobs();
                }
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    /// <summary>#116: Send now on a steer, in a chat whose detached command Copilot keeps through the stop.</summary>
    [Fact]
    public async Task SendNow_WhenCopilotKeepsADetachedCommand_DeliversTheMessageExactlyOnce()
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                await TestCopilot.Shared.ConnectAsync();
                using var host = DeferredSendHost.Create();
                var reply = new TaskCompletionSource<AbortResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var rpc = new AbortRpc { ReportsDetachedShells = true, RejectTaskCancellation = true, AbortReply = reply };
                rpc.RunningShells.Add("dev-server");
                host.AttachSession(rpc, subscribe: true);
                host.PrepareFreshTurn();
                host.MarkRuntimeBusy();
                host.Runtime.AssistantTurnStarted = true;
                var message = host.AddTranscriptMessage("answer me now", MessageSteerState.Steering);

                var sendNow = host.SendNowAsync(message);
                await rpc.AbortReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData { Aborted = true } });
                Dispatcher.UIThread.RunJobs();
                reply.SetResult(new AbortResult { Success = true });
                await sendNow;
                await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(200);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(1, rpc.SendCount);
                Assert.Null(rpc.LastSendMode);
                Assert.Equal(1, rpc.AbortCount);
                Assert.Empty(rpc.CancelledShells);
                Assert.Empty(host.QueuedPrompts());
                Assert.Equal(MessageSteerState.None, message.Message.SteerDelivery);
                Assert.True(host.ViewModel.KeepsDetachedCommands(host.Chat.Id));
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    /// <summary>
    /// A reply after the stop (a follow-up, or Resume) ends with an ordinary idle while the command Copilot kept
    /// still runs. That idle ends the reply, not the command: Copilot's task list says when the command ends, and
    /// until then it stays listed as running and keeps the session, so Stop on the PC, the phone or another chat
    /// still has something to stop, also while the chat is off screen.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ReplyAfterStop_DetachedCommandCopilotKeeps_StaysRunningUntilItsTaskEnds(bool resume, bool displayed)
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                await TestCopilot.Shared.ConnectAsync();
                using var host = DeferredSendHost.Create();
                // The reply below finishes: keep it from asking the shared Copilot for suggestions.
                host.DataStore.Data.Settings.SuggestFollowUps = false;
                using var rpc = new AbortRpc { ReportsDetachedShells = true, RejectTaskCancellation = true };
                host.AttachSession(rpc, subscribe: true);
                host.MarkTurnEndedWithBackgroundWorkPending();
                host.Chat.UnfinishedTurn = UnfinishedChatTurn.Interactive;
                var launch = new ChatMessage
                {
                    Role = "tool", ToolName = "powershell", ToolStatus = "Completed", ToolCallId = "launch-dev-server",
                    Content = "{\"command\":\"Start-Sleep -Seconds 300\",\"mode\":\"async\",\"detach\":true}"
                };
                host.Chat.Messages.Add(launch);
                host.RebuildTranscript();
                host.ViewModel.RebuildTranscript();
                host.TrackBackgroundShell(launch.ToolCallId!);
                rpc.RunningShells.Add("dev-server");
                var card = host.TerminalCard(launch.ToolCallId!);
                Assert.Null(await host.StopGenerationAsync());
                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData { Aborted = true } });
                Dispatcher.UIThread.RunJobs();
                Assert.True(host.ViewModel.KeepsDetachedCommands(host.Chat.Id));

                if (resume)
                {
                    await host.ViewModel.ResumeChatCommand.ExecuteAsync(null);
                    Assert.Equal(1, rpc.EmptyBatchCount);
                }
                else
                {
                    await host.SendCoreAsync("What should I check next?");
                    await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Null(rpc.LastSendMode);
                    rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = "What should I check next?" } });
                }
                if (!displayed)
                {
                    var other = new Chat { Title = "other" };
                    host.DataStore.Data.Chats.Add(other);
                    host.ViewModel.CurrentChat = other;
                }

                rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "reply" } });
                rpc.Emit(new AssistantMessageEvent
                {
                    Data = new AssistantMessageData { MessageId = "answer", Content = "Check the logs." }
                });
                rpc.Emit(new AssistantTurnEndEvent { Data = new AssistantTurnEndData { TurnId = "reply" } });
                rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
                var listed = rpc.TaskListCount;
                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
                Dispatcher.UIThread.RunJobs();
                Assert.False(host.Runtime.IsBusy);
                Assert.True(host.Runtime.IsSessionActive);

                // Copilot's task list, read after the reply, still shows the command running.
                await WaitUntilAsync(() => rpc.TaskListCount > listed);
                await Task.Delay(100);
                Dispatcher.UIThread.RunJobs();
                Assert.True(host.Runtime.IsSessionActive);
                Assert.True(host.ViewModel.KeepsDetachedCommands(host.Chat.Id));
                Assert.True(host.ViewModel.IsChatBusy(host.Chat.Id));
                Assert.Empty(rpc.CancelledShells);
                if (displayed)
                {
                    Assert.True(card.IsRunningInBackground);
                    Assert.Equal("dev-server", Assert.Single(host.ViewModel.RunningSessionActivities).Id);
                    Assert.Equal(Loc.Chat_BackgroundCommandsKept, host.ViewModel.BackgroundActivityNotice);
                }

                // The command ends, and the turn Copilot starts to report that ends with an idle.
                rpc.RunningShells.Remove("dev-server");
                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
                // A chat off screen then lets go of its runtime, as any idle chat does.
                await WaitUntilAsync(() => !host.Chat.IsSessionActive);
                Assert.False(host.ViewModel.KeepsDetachedCommands(host.Chat.Id));
                Assert.False(host.ViewModel.IsChatBusy(host.Chat.Id));
                if (displayed)
                    Assert.False(card.IsRunningInBackground);
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    /// <summary>
    /// The check at a reply's end can fail to read Copilot's task list. Once the command has ended, the next
    /// successful activity poll between replies lets the session go, but never while a reply holds it: that
    /// reply's own idle checks again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedCheckAfterReply_DetachedCommandCopilotKept_ActivityPollLetsTheSessionGo(bool replyUnderWay)
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                await TestCopilot.Shared.ConnectAsync();
                using var host = DeferredSendHost.Create();
                // The replies below finish: keep them from asking the shared Copilot for suggestions.
                host.DataStore.Data.Settings.SuggestFollowUps = false;
                using var rpc = new AbortRpc { ReportsDetachedShells = true, RejectTaskCancellation = true };
                host.AttachSession(rpc, subscribe: true);
                host.MarkTurnEndedWithBackgroundWorkPending();
                host.Chat.UnfinishedTurn = UnfinishedChatTurn.Interactive;
                var launch = new ChatMessage
                {
                    Role = "tool", ToolName = "powershell", ToolStatus = "Completed", ToolCallId = "launch-dev-server",
                    Content = "{\"command\":\"Start-Sleep -Seconds 300\",\"mode\":\"async\",\"detach\":true}"
                };
                host.Chat.Messages.Add(launch);
                host.RebuildTranscript();
                host.ViewModel.RebuildTranscript();
                host.TrackBackgroundShell(launch.ToolCallId!);
                rpc.RunningShells.Add("dev-server");
                var card = host.TerminalCard(launch.ToolCallId!);
                Assert.Null(await host.StopGenerationAsync());
                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData { Aborted = true } });
                Dispatcher.UIThread.RunJobs();
                Assert.True(host.ViewModel.KeepsDetachedCommands(host.Chat.Id));

                // The command ends and Copilot reports it, but its task list can't be read when that turn is idle.
                rpc.FailTaskLists = true;
                rpc.RunningShells.Remove("dev-server");
                rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "command-ended" } });
                rpc.Emit(new AssistantMessageEvent
                {
                    Data = new AssistantMessageData { MessageId = "report", Content = "The dev server stopped." }
                });
                rpc.Emit(new AssistantTurnEndEvent { Data = new AssistantTurnEndData { TurnId = "command-ended" } });
                rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
                var failed = rpc.FailedTaskLists;
                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
                await WaitUntilAsync(() => rpc.FailedTaskLists > failed);
                await Task.Delay(300);
                Dispatcher.UIThread.RunJobs();
                Assert.False(host.Runtime.IsBusy);
                Assert.Equal(UnfinishedChatTurn.None, host.Chat.UnfinishedTurn);
                Assert.True(host.Runtime.IsSessionActive);
                Assert.True(host.ViewModel.KeepsDetachedCommands(host.Chat.Id));

                if (replyUnderWay)
                {
                    await host.SendCoreAsync("What should I check next?");
                    await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = "What should I check next?" } });
                    rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "reply" } });
                    Dispatcher.UIThread.RunJobs();

                    // A successful poll while the reply runs leaves the session to it.
                    rpc.FailTaskLists = false;
                    var listed = rpc.TaskListCount;
                    await PollActivityUntilAsync(host.ViewModel, () => rpc.TaskListCount > listed);
                    await Task.Delay(100);
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(host.Runtime.IsBusy);
                    Assert.True(host.Runtime.IsSessionActive);
                    Assert.True(host.ViewModel.IsChatBusy(host.Chat.Id));

                    rpc.Emit(new AssistantMessageEvent
                    {
                        Data = new AssistantMessageData { MessageId = "answer", Content = "Check the logs." }
                    });
                    rpc.Emit(new AssistantTurnEndEvent { Data = new AssistantTurnEndData { TurnId = "reply" } });
                    rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
                    rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
                    await WaitUntilAsync(() => !host.Runtime.IsSessionActive);
                }
                else
                {
                    // Between replies, the next successful poll finds the command ended and lets the session go.
                    rpc.FailTaskLists = false;
                    await PollActivityUntilAsync(host.ViewModel, () => !host.Runtime.IsSessionActive);
                }

                Assert.False(host.Runtime.IsBusy);
                Assert.False(host.ViewModel.KeepsDetachedCommands(host.Chat.Id));
                Assert.False(host.ViewModel.IsChatBusy(host.Chat.Id));
                Assert.False(host.ViewModel.IsSessionActive);
                Assert.False(card.IsRunningInBackground);
                Assert.Empty(host.ViewModel.RunningSessionActivities);
                Assert.Equal(UnfinishedChatTurn.None, host.Chat.UnfinishedTurn);
                Assert.Empty(rpc.CancelledShells);
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    /// <summary>
    /// While another chat's session is set up, the displayed chat's activity poll can read that session's task
    /// list. A command Copilot kept for this chat isn't on it, but that mustn't let the command go: the chat keeps
    /// it until its own session's list stops showing it.
    /// </summary>
    [Fact]
    public async Task ActivityPollOnAnotherChatsSession_KeepsTheCommandCopilotKept()
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                using var host = DeferredSendHost.Create();
                using var rpc = new AbortRpc { ReportsDetachedShells = true, RejectTaskCancellation = true };
                using var otherChat = new AbortRpc();
                host.AttachSession(rpc, subscribe: true);
                host.MarkTurnEndedWithBackgroundWorkPending();
                var launch = new ChatMessage
                {
                    Role = "tool", ToolName = "powershell", ToolStatus = "Completed", ToolCallId = "launch-dev-server",
                    Content = "{\"command\":\"Start-Sleep -Seconds 300\",\"mode\":\"async\",\"detach\":true}"
                };
                host.Chat.Messages.Add(launch);
                host.RebuildTranscript();
                host.ViewModel.RebuildTranscript();
                host.TrackBackgroundShell(launch.ToolCallId!);
                rpc.RunningShells.Add("dev-server");
                var card = host.TerminalCard(launch.ToolCallId!);
                Assert.Null(await host.StopGenerationAsync());
                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData { Aborted = true } });
                Dispatcher.UIThread.RunJobs();
                Assert.True(host.ViewModel.KeepsDetachedCommands(host.Chat.Id));

                host.PointDisplayedSessionAt(otherChat);
                await PollActivityUntilAsync(host.ViewModel, () => otherChat.TaskListCount > 0);
                await Task.Delay(100);
                Dispatcher.UIThread.RunJobs();
                Assert.True(host.ViewModel.KeepsDetachedCommands(host.Chat.Id));
                Assert.True(host.Runtime.IsSessionActive);
                Assert.True(host.ViewModel.IsChatBusy(host.Chat.Id));

                // Back on its own session, the poll finds the command still running.
                host.RestoreDisplayedSession();
                await PollActivityUntilAsync(host.ViewModel, () => card.IsRunningInBackground);
                Assert.True(host.ViewModel.KeepsDetachedCommands(host.Chat.Id));
                Assert.Equal("dev-server", Assert.Single(host.ViewModel.RunningSessionActivities).Id);
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    /// <summary>
    /// The activity poll can read Copilot's task list before a detached command starts and get the answer only
    /// after Stop kept that command. That list can't speak for the command: the chat keeps it, its card stays
    /// running, and the next poll lists it.
    /// </summary>
    [Fact]
    public async Task ActivityPollReadBeforeStopKeptACommand_KeepsItRunning()
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                using var host = DeferredSendHost.Create();
                using var rpc = new AbortRpc { ReportsDetachedShells = true, RejectTaskCancellation = true };
                host.AttachSession(rpc, subscribe: true);
                host.MarkTurnEndedWithBackgroundWorkPending();
                host.ApplyDisplayedRuntimeState();
                var launch = new ChatMessage
                {
                    Role = "tool", ToolName = "powershell", ToolStatus = "Completed", ToolCallId = "launch-dev-server",
                    Content = "{\"command\":\"Start-Sleep -Seconds 300\",\"mode\":\"async\",\"detach\":true}"
                };
                host.Chat.Messages.Add(launch);
                host.RebuildTranscript();
                host.ViewModel.RebuildTranscript();
                await host.StopActivityPollsAsync();

                // A poll reads the list before the command starts, and Copilot is slow to answer it.
                var answer = rpc.HoldNextTaskList();
                var listed = rpc.TaskListCount;
                var poll = host.ViewModel.RefreshBackgroundActivityAsync();
                await WaitUntilAsync(() => rpc.TaskListCount > listed);

                // The command starts, and Stop keeps it.
                rpc.RunningShells.Add("dev-server");
                host.TrackBackgroundShell(launch.ToolCallId!);
                var card = host.TerminalCard(launch.ToolCallId!);
                Assert.Null(await host.StopGenerationAsync());
                Assert.True(host.ViewModel.KeepsDetachedCommands(host.Chat.Id));

                answer.SetResult();
                await poll;
                Dispatcher.UIThread.RunJobs();
                Assert.True(host.ViewModel.KeepsDetachedCommands(host.Chat.Id));
                Assert.True(host.Runtime.IsSessionActive);
                Assert.True(host.ViewModel.IsChatBusy(host.Chat.Id));
                Assert.True(card.IsRunningInBackground);

                await PollActivityUntilAsync(host.ViewModel, () => host.ViewModel.HasRunningSessionActivities);
                Assert.Equal("dev-server", Assert.Single(host.ViewModel.RunningSessionActivities).Id);
                Assert.Equal(Loc.Chat_BackgroundCommandsKept, host.ViewModel.BackgroundActivityNotice);
                Assert.True(card.IsRunningInBackground);
                Assert.Empty(rpc.CancelledShells);
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    /// <summary>
    /// The check after an idle can read Copilot's task list before another Stop keeps a second command, and get the
    /// answer only after. It can only let go of the commands it set out to check, so the newly kept one stays.
    /// </summary>
    [Fact]
    public async Task IdleCheckReadBeforeAnotherStop_KeepsTheCommandThatStopKept()
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                using var host = DeferredSendHost.Create();
                using var rpc = new AbortRpc { ReportsDetachedShells = true, RejectTaskCancellation = true };
                host.AttachSession(rpc, subscribe: true);
                host.MarkTurnEndedWithBackgroundWorkPending();
                rpc.RunningShells.Add("debug-process");
                Assert.Null(await host.StopGenerationAsync());
                Assert.True(host.ViewModel.KeepsDetachedCommands(host.Chat.Id));
                await host.StopActivityPollsAsync();

                // Copilot reports the stopped turn idle, and the check that follows is slow to get its answer.
                var answer = rpc.HoldNextTaskList();
                var listed = rpc.TaskListCount;
                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData { Aborted = true } });
                await WaitUntilAsync(() => rpc.TaskListCount > listed);

                // Another command starts, and Stop keeps it too.
                rpc.RunningShells.Add("dev-server");
                Assert.Null(await host.StopGenerationAsync());
                Assert.Contains("dev-server", host.Runtime.KeptDetachedShellIds);

                answer.SetResult();
                await Task.Delay(300);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("debug-process", host.Runtime.KeptDetachedShellIds);
                Assert.Contains("dev-server", host.Runtime.KeptDetachedShellIds);
                Assert.True(host.Runtime.IsSessionActive);
                Assert.Empty(rpc.CancelledShells);
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    /// <summary>
    /// Commands Copilot kept running through a stop never hold up a send, also when the session has to be
    /// resumed first (an error dropped it) or replaced (another account's model was picked): a phone message
    /// isn't queued behind them, and the session can be replaced. The chat still owns them, so Stop can try
    /// again.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendAfterStop_DetachedCommandCopilotKeeps_DoesNotWaitForIt(bool sessionDropped)
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                using var host = DeferredSendHost.Create();
                using var rpc = new AbortRpc { ReportsDetachedShells = true, RejectTaskCancellation = true };
                rpc.RunningShells.Add("dev-server");
                host.AttachSession(rpc);
                host.MarkTurnEndedWithBackgroundWorkPending();
                Assert.Null(await host.StopGenerationAsync());

                if (sessionDropped)
                    host.ReleaseSessionResources();
                else
                    host.QueueSessionRefresh(sameSession: false);

                Assert.False(host.CanStartTurnOnReadySession());
                Assert.True(host.ViewModel.KeepsDetachedCommands(host.Chat.Id));
                Assert.True(host.ViewModel.IsChatBusy(host.Chat.Id));
                Assert.False(host.ViewModel.CanQueueExternalMessage(host.Chat));
                Assert.False(host.HasConfigurationConflict());
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var waited = 0; !condition() && waited < 5000; waited += 20)
        {
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.True(condition());
    }

    /// <summary>Polls the displayed chat's activity, as its timer does, until <paramref name="condition"/> holds.</summary>
    private static async Task PollActivityUntilAsync(ChatViewModel viewModel, Func<bool> condition)
    {
        for (var waited = 0; !condition() && waited < 5000; waited += 20)
        {
            await viewModel.RefreshBackgroundActivityAsync();
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.True(condition());
    }

    [Fact]
    public async Task SendNow_BackgroundOnlyAbortWithoutIdle_ReleasesTheChat()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.MarkTurnEndedWithBackgroundWorkPending();
        host.QueuePrompt("answer me now");
        var message = Assert.Single(host.ViewModel.Messages);

        await host.SendNowAsync(message);

        Assert.Equal(1, rpc.AbortCount);
        Assert.False(host.IsChatRuntimeActive());
        Assert.Equal(["answer me now"], host.QueuedPrompts());
        Assert.Equal(MessageSteerState.Queued, message.SteerState);
    }

    [Fact]
    public async Task SendNow_RejectedAbort_SurfacesTheErrorAndDoesNotSend()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc
        {
            Result = new AbortResult { Success = false, Error = "The session could not be interrupted." }
        };
        host.AttachSession(rpc);
        host.MarkTurnEndedWithBackgroundWorkPending();
        host.QueuePrompt("answer me now");
        var message = Assert.Single(host.ViewModel.Messages);

        await host.SendNowAsync(message);

        Assert.Equal(MessageSteerState.Failed, message.SteerState);
        Assert.Empty(host.QueuedPrompts());
        Assert.True(host.IsChatRuntimeActive());
        Assert.False(host.Runtime.IsStopping);
        Assert.False(host.Runtime.ManualStopRequested);
        Assert.Contains("The session could not be interrupted.", host.ViewModel.StatusText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "CoreQA")]
    public async Task EditAndRegenerate_PreserveHistoryAndDoNotSendWhenInterruptionFails(bool edited)
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc
        {
            Result = new AbortResult { Success = false, Error = "The session could not be interrupted." }
        };
        var original = new ChatMessage { Role = "user", Content = "Keep this turn." };
        host.Chat.Messages.Add(original);
        host.ViewModel.Messages.Add(new ChatMessageViewModel(original));
        host.ViewModel.PromptText = "Keep this newer draft.";
        host.AttachSession(rpc);
        host.MarkTurnEndedWithBackgroundWorkPending();

        await host.ViewModel.ResendFromMessageAsync(original, wasEdited: edited);

        Assert.Same(original, Assert.Single(host.Chat.Messages));
        Assert.Equal(original.Content, Assert.Single(host.ViewModel.Messages).Content);
        Assert.Equal("Keep this newer draft.", host.ViewModel.PromptText);
        Assert.Equal(0, rpc.SendCount);
        Assert.True(host.Runtime.HasPendingBackgroundWork);
        Assert.Contains("The session could not be interrupted.", host.ViewModel.StatusText);
    }

    [Fact]
    public async Task SendingAnEdit_TakesItAtOnce_WhileTheEditBarIsStillReadingItsFiles()
    {
        var abortReply = new TaskCompletionSource<AbortResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var eventsReply = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc { AbortReply = abortReply, EventsReply = eventsReply };
        var original = new ChatMessage { Role = "user", Content = "Say hello." };
        host.Chat.Messages.Add(original);
        host.ViewModel.Messages.Add(new ChatMessageViewModel(original));
        host.AttachSession(rpc);
        host.BeginEdit(original);
        // The edit bar reads the session for the files going back would put back, and that read hangs.
        Assert.True(await rpc.EventsRequests.WaitAsync(TimeSpan.FromSeconds(10)));

        host.MarkTurnEndedWithBackgroundWorkPending();
        host.ViewModel.PromptText = "Say hello twice.";
        Assert.True(host.ViewModel.IsEditingMessage);
        var sending = host.ViewModel.SendMessageCommand.ExecuteAsync(null);

        // Sending takes the edit before it waits for anything, so nothing typed or cancelled afterwards changes
        // what it sends, and it goes ahead without the read.
        Assert.False(host.ViewModel.IsEditingMessage);
        Assert.Equal("", host.ViewModel.PromptText);
        await rpc.AbortReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            Assert.True(host.ViewModel.IsPreparingEditedResend);
            Assert.False(host.ViewModel.IsComposerBusy);
            Assert.Null(host.ViewModel.TryReserveExternalSend(host.Chat.Id));
            Assert.Same(original, Assert.Single(host.Chat.Messages));
        }
        finally
        {
            abortReply.SetResult(new AbortResult { Success = false, Error = "The session could not be interrupted." });
            eventsReply.SetResult(new { events = Array.Empty<object>() });
        }
        await sending.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(host.ViewModel.IsPreparingEditedResend);
        Assert.False(host.ViewModel.IsExternalSendReserved(host.Chat.Id));
        Assert.Contains("The session could not be interrupted.", host.ViewModel.StatusText);
    }

    [Fact]
    public async Task SendingAnEdit_ShowsPreparationUntilTheNormalReplyStarts()
    {
        using var ui = HeadlessTestSession.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await ui.Dispatch(async () =>
        {
            var eventsReply = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc { EventsReply = eventsReply };
            host.AttachSession(rpc);
            var original = host.AddTranscriptMessage("Say hello.", MessageSteerState.None);
            original.Message.Author = RemoteChatSender.AuthorFor("Manager");
            original.Message.SenderChatId = Guid.NewGuid();
            host.DataStore.Data.Settings.UserName = "Alex";
            var localSends = 0;
            host.ViewModel.UserMessageSent += () => localSends++;
            host.BeginEdit(original.Message);
            await rpc.EventsRequests.WaitAsync(timeout.Token); // The edit bar's file preview.

            host.ViewModel.PromptText = "Say hello twice.";
            var sending = host.ViewModel.SendMessageCommand.ExecuteAsync(null);
            try
            {
                await rpc.EventsRequests.WaitAsync(timeout.Token); // The resend is reading history for rewind.
                var replacement = Assert.Single(host.Chat.Messages);
                Assert.Equal("Say hello twice.", replacement.Content);
                Assert.Equal("Alex", replacement.Author);
                Assert.Null(replacement.SenderChatId);
                Assert.Equal(1, localSends);
                Assert.True(host.ViewModel.IsPreparingEditedResend);
                Assert.False(host.ViewModel.IsComposerBusy);
                Assert.Null(host.ViewModel.TryReserveExternalSend(host.Chat.Id));

                host.ViewModel.PromptText = "Next draft";
                await host.ViewModel.SendMessageCommand.ExecuteAsync(null);
                Assert.Equal("Next draft", host.ViewModel.PromptText);
                Assert.Equal(0, rpc.SendCount);
            }
            finally
            {
                eventsReply.TrySetResult(new
                {
                    events = new[]
                    {
                        new
                        {
                            id = Guid.NewGuid(),
                            type = "user.message",
                            timestamp = DateTimeOffset.UtcNow,
                            data = new { content = original.Message.Content }
                        }
                    }
                });
            }
            await sending.WaitAsync(timeout.Token);

            Assert.False(host.ViewModel.IsPreparingEditedResend);
            Assert.True(host.ViewModel.IsComposerBusy);
            Assert.Equal("Say hello twice.", Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString());
        }, timeout.Token);
    }

    [Fact]
    public async Task EditingAMessage_ReadsItsFiles_WithTheModelTheEditIsSentWith()
    {
        var eventsReply = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc { EventsReply = eventsReply };
        var ownModel = AddOwnAccount(host);
        var original = new ChatMessage { Role = "user", Content = "Say hello.", Model = ownModel };
        host.Chat.Messages.Add(original);
        host.ViewModel.Messages.Add(new ChatMessageViewModel(original));
        host.AttachSession(rpc);
        host.Chat.LastModelUsed = "gpt-6-luna";

        host.BeginEdit(original);

        Assert.Equal(ownModel, host.ViewModel.SelectedModel);
        Assert.True(await rpc.EventsRequests.WaitAsync(TimeSpan.FromSeconds(10)));
        eventsReply.SetResult(new { events = Array.Empty<object>() });
    }

    [Fact]
    public async Task EditingAfterPickingAModelOfAnotherAccount_StillOffersFiles_BecauseSessionIsShared()
    {
        var eventsReply = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc { EventsReply = eventsReply };
        var ownModel = AddOwnAccount(host);
        var original = new ChatMessage { Role = "user", Content = "Say hello.", Model = ownModel };
        host.Chat.Messages.Add(original);
        host.ViewModel.Messages.Add(new ChatMessageViewModel(original));
        host.AttachSession(rpc);
        // Picking a Copilot model no longer invalidates the session.
        host.ViewModel.SelectedModel = "gpt-6-luna";

        host.BeginEdit(original);

        Assert.True(host.ViewModel.IsEditingMessage);
        Assert.Equal(ownModel, host.ViewModel.SelectedModel);
        Assert.True(await rpc.EventsRequests.WaitAsync(TimeSpan.FromSeconds(10)));
        eventsReply.SetResult(new { events = Array.Empty<object>() });
    }

    [Fact]
    public async Task EditingWithPendingSessionInvalidation_OffersNoFiles()
    {
        var eventsReply = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc { EventsReply = eventsReply };
        var original = new ChatMessage { Role = "user", Content = "Say hello.", Model = "claude-sonnet-5" };
        host.Chat.Messages.Add(original);
        host.ViewModel.Messages.Add(new ChatMessageViewModel(original));
        host.AttachSession(rpc);
        host.QueueSessionRefresh(sameSession: false);

        host.BeginEdit(original);

        Assert.True(host.ViewModel.IsEditingMessage);
        Assert.False(await rpc.EventsRequests.WaitAsync(TimeSpan.FromMilliseconds(500)));
        eventsReply.SetResult(new { events = Array.Empty<object>() });
    }

    [Fact]
    public async Task PickingAModelWhileEditing_KeepsOfferAcrossProviders_AndWithdrawsWhenBlockedByByokOnly()
    {
        var eventsReply = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc { EventsReply = eventsReply };
        var ownModel = AddOwnAccount(host);
        var original = new ChatMessage { Role = "user", Content = "Say hello.", Model = "claude-sonnet-5" };
        host.Chat.Messages.Add(original);
        host.ViewModel.Messages.Add(new ChatMessageViewModel(original));
        host.AttachSession(rpc);
        host.BeginEdit(original);
        Assert.True(await rpc.EventsRequests.WaitAsync(TimeSpan.FromSeconds(10)));
        var offer = FileRewindOffer.From(new RewindFilesPreview([new RewindFile("notes.md", RewindFileChange.Created)]))!;
        offer.IsChosen = false;
        host.ViewModel.EditFileRewind = offer;

        // Switching to another account keeps the offer and the person's choice because the session is shared.
        host.ViewModel.SelectedModel = ownModel;
        Assert.Same(offer, host.ViewModel.EditFileRewind);
        Assert.False(offer.IsChosen);

        // With UseBYOKOnly on, picking a Copilot model can't send in this session, so the offer withdraws.
        host.DataStore.Data.Settings.UseBYOKOnly = true;
        host.ViewModel.SelectedModel = "claude-sonnet-5";
        Assert.Null(host.ViewModel.EditFileRewind);

        // Back on an allowed account model, the bar reads the files again.
        host.ViewModel.SelectedModel = ownModel;
        Assert.True(await rpc.EventsRequests.WaitAsync(TimeSpan.FromSeconds(10)));
        eventsReply.SetResult(new { events = Array.Empty<object>() });
    }

    [Fact]
    public async Task Rewind_PutsTheFilesBack_OnlyForTheTurnOfTheSessionThePersonPreviewed()
    {
        using var rpc = new AbortRpc();
        var previewed = new RewindFilesPreview([new RewindFile("notes.md", RewindFileChange.Created)])
        {
            SessionId = rpc.Session.SessionId,
            TurnEventId = "turn-1"
        };

        var asPreviewed = await SessionRewind.RewindAsync(rpc.Session, "turn-1", previewed, CancellationToken.None);

        Assert.Equal("conversation-and-files", rpc.RewindModes[^1]);
        Assert.Equal(RewindFilesStatus.Restored, asPreviewed.Files!.Status);
        Assert.Equal(RewindFileChange.Created, Assert.Single(asPreviewed.Files.Restored).Change);

        // Since the preview the chat moved to another session, or the edit goes back to another turn: the
        // preview no longer says what putting files back would do, so only the conversation goes back.
        var replaced = await SessionRewind.RewindAsync(
            rpc.Session, "turn-1", previewed with { SessionId = "replaced-session" }, CancellationToken.None);
        Assert.Equal("conversation", rpc.RewindModes[^1]);
        var otherTurn = await SessionRewind.RewindAsync(rpc.Session, "turn-2", previewed, CancellationToken.None);
        Assert.Equal("conversation", rpc.RewindModes[^1]);
        Assert.All([replaced, otherTurn], result =>
        {
            Assert.True(result.HistoryRewound);
            Assert.Equal(RewindFilesStatus.Unavailable, result.Files!.Status);
            Assert.Empty(result.Files.Restored);
        });
    }

    /// <summary>Adds one of the person's own accounts with a model and returns its picker token.</summary>
    private static string AddOwnAccount(DeferredSendHost host)
    {
        var endpoint = new ByokEndpoint
        {
            Id = "own-endpoint",
            Name = "Own account",
            BaseUrl = "http://localhost:11434/v1",
            ProviderType = "openai",
            ApiKeyMode = ByokApiKeyMode.None
        };
        var model = new ByokModel { Id = "own-model", EndpointId = endpoint.Id, ModelId = "wire-model", DisplayName = "Own model" };
        host.DataStore.Data.Settings.ByokEndpoints.Add(endpoint);
        host.DataStore.Data.Settings.ByokModels.Add(model);
        return ByokConfigHelper.BuildModelToken(model);
    }

    [Fact]
    public async Task RemoteMessageEdit_InterruptionFailureKeepsTheOriginalMessageAndDesktopDraft()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc
        {
            Result = new AbortResult { Success = false, Error = "The session could not be interrupted." }
        };
        var original = new ChatMessage { Role = "user", Content = "Keep this turn." };
        host.Chat.Messages.Add(original);
        host.ViewModel.Messages.Add(new ChatMessageViewModel(original));
        host.ViewModel.PromptText = "Keep this newer draft.";
        host.AttachSession(rpc);
        host.MarkTurnEndedWithBackgroundWorkPending();

        var result = await host.ViewModel.StartExternalMessageEditAsync(
            host.Chat, original.Id, "Do not replace it yet.", "phone", "edit-request", CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Same(original, Assert.Single(host.Chat.Messages));
        Assert.Equal("Keep this turn.", original.Content);
        Assert.Equal("Keep this newer draft.", host.ViewModel.PromptText);
        Assert.Equal(0, rpc.SendCount);
        Assert.Null(host.Chat.LastRemoteRequestId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoteMessageEdit_AcceptedEditCarriesItsReceiptAndKeepsTheDesktopDraft(bool retry)
    {
        using var host = DeferredSendHost.Create();
        var original = new ChatMessage
        {
            Role = "user", Content = "Replace this turn.", Author = RemoteChatSender.AuthorFor("Manager"),
            SenderChatId = retry ? Guid.NewGuid() : null
        };
        var answer = new ChatMessage { Role = retry ? "error" : "assistant", Content = "An answer the edit removes." };
        host.Chat.Messages.Add(original);
        host.Chat.Messages.Add(answer);
        host.ViewModel.Messages.Add(new ChatMessageViewModel(original));
        host.ViewModel.Messages.Add(new ChatMessageViewModel(answer));
        host.ViewModel.PromptText = "Keep this newer draft.";
        var localSends = 0;
        host.ViewModel.UserMessageSent += () => localSends++;

        var text = retry ? original.Content : "The corrected turn.";
        var result = await host.ViewModel.StartExternalMessageEditAsync(
            host.Chat, original.Id, text, "phone", "edit-request", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(result.Accepted, result.Error);
        var edited = Assert.Single(host.Chat.Messages, message => message.Role == "user");
        Assert.NotEqual(original.Id, edited.Id);
        Assert.Equal(text, edited.Content);
        Assert.Equal(retry ? original.Author : "Lumi Mobile", edited.Author);
        Assert.Equal(retry ? original.SenderChatId : null, edited.SenderChatId);
        Assert.DoesNotContain(answer, host.Chat.Messages);
        Assert.Equal("edit-request", edited.RemoteRequestId);
        Assert.Equal("phone", host.Chat.LastRemoteDeviceId);
        Assert.Equal("edit-request", host.Chat.LastRemoteRequestId);
        Assert.Equal("Keep this newer draft.", host.ViewModel.PromptText);
        Assert.Equal(0, localSends);
    }

    /// <summary>A phone's edit sheet shows no model, so the message keeps its own. A composer shows the chat's.</summary>
    [Theory]
    [InlineData(false, "model-then")]
    [InlineData(true, "model-now")]
    public async Task RemoteMessageEdit_GoesWithTheChatsSettingsWhenItsComposerShowedThem(bool usesChatSettings, string expected)
    {
        using var host = DeferredSendHost.Create();
        var original = new ChatMessage { Role = "user", Content = "Replace this turn.", Model = "model-then" };
        host.Chat.Messages.Add(original);
        host.ViewModel.Messages.Add(new ChatMessageViewModel(original));
        host.ViewModel.SelectedModel = "model-now";

        var result = await host.ViewModel.StartExternalMessageEditAsync(
            host.Chat, original.Id, "The corrected turn.", "phone", "edit-request", CancellationToken.None, usesChatSettings)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(result.Accepted, result.Error);
        Assert.Equal(expected, Assert.Single(host.Chat.Messages, message => message.Role == "user").Model);
    }

    [Fact]
    public async Task Stop_CoalescesRequestsAndKeepsNewSendsQueuedUntilCleanupCompletes()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc
        {
            AbortReply = new TaskCompletionSource<AbortResult>(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        host.AttachSession(rpc);
        host.MarkTurnEndedWithBackgroundWorkPending();
        host.QueuePrompt("selected");

        var firstStop = host.StopGenerationAsync();
        await rpc.AbortReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.MarkRuntimeTerminal();

        Assert.True(host.Runtime.IsStopping);
        Assert.True(host.IsChatRuntimeActive());
        Assert.Same(firstStop, host.StopGenerationAsync());

        await host.SendCoreAsync("sent during stop");
        await host.DrainAsync();
        Assert.Equal(["selected", "sent during stop"], host.QueuedPrompts());
        Assert.Equal(0, rpc.SendCount);

        rpc.AbortReply.SetResult(new AbortResult { Success = true });
        Assert.Null(await firstStop);
        Assert.Equal(1, rpc.AbortCount);
        Assert.False(host.Runtime.IsStopping);
        Assert.False(host.IsChatRuntimeActive());
    }

    [Fact]
    public async Task Stop_DisconnectedTransport_CompletesWithoutAnIdleWaiter()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc
        {
            AbortReply = new TaskCompletionSource<AbortResult>(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        host.AttachSession(rpc);
        host.MarkTurnEndedWithBackgroundWorkPending();
        host.QueuePrompt("selected");

        var stop = host.StopGenerationAsync();
        await rpc.AbortReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rpc.Disconnect();

        var error = await stop.WaitAsync(TimeSpan.FromSeconds(5));
        rpc.AbortReply.TrySetResult(new AbortResult { Success = false });
        Assert.NotNull(error);
        Assert.False(host.Runtime.IsStopping);
        Assert.False(host.IsChatRuntimeActive());
        Assert.Equal(MessageSteerState.Failed, Assert.Single(host.ViewModel.Messages, message => message.Role == "user").SteerState);
        Assert.Empty(host.QueuedPrompts());
    }

    [Fact]
    [Trait("Category", "CoreQA")]
    public async Task AssistantIdle_WithBackgroundWork_ReadiesTheAssistantWithoutReleasingTheSession()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.ViewModel.IsBusy = true;
            host.ViewModel.IsStreaming = true;
            host.Runtime.HasPendingBackgroundWork = true;

            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();

            Assert.False(host.ViewModel.IsBusy);
            Assert.False(host.ViewModel.IsStreaming);
            Assert.False(host.Chat.IsRunning);
            Assert.True(host.Chat.IsSessionActive);
            Assert.True(host.ViewModel.HasBackgroundActivity);
            Assert.True(host.IsChatRuntimeActive());
            Assert.True(host.Runtime.HasPendingBackgroundWork);
            Assert.Equal(0, rpc.AbortCount);

            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "continuation" } });
            Dispatcher.UIThread.RunJobs();

            Assert.True(host.ViewModel.IsBusy);
            Assert.True(host.Chat.IsRunning);
            Assert.True(host.Runtime.HasPendingBackgroundWork);
            Assert.False(host.ViewModel.HasBackgroundActivity);

            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();

            Assert.False(host.ViewModel.IsBusy);
            Assert.False(host.ViewModel.IsSessionActive);
            Assert.False(host.Chat.IsSessionActive);
            Assert.False(host.IsChatRuntimeActive());
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SessionIdle_ClosesBackgroundShellReseededByTranscriptRebuild()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.MarkTurnEndedWithBackgroundWorkPending();
            host.Chat.Messages.AddRange([
                new() { Role = "user", Content = "Check the build." },
                new()
                {
                    Role = "tool", ToolName = "powershell", ToolCallId = "build",
                    ToolStatus = "Completed", Content = """{"command":"build","mode":"async"}""",
                },
                new() { Role = "reasoning", Content = "Review the output." },
                new() { Role = "assistant", Content = "The build was started.", IsProgress = false },
            ]);
            host.RebuildTranscript();
            host.ViewModel.RebuildTranscript();
            host.TrackBackgroundShell("build");

            host.ViewModel.RebuildTranscriptAndHistory();
            var terminal = host.TerminalCard("build");
            Assert.True(terminal.IsRunningInBackground);
            Assert.True(terminal.IsExpanded);

            // Handle session.idle before the first task poll of the rebuilt transcript.
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();

            Assert.False(terminal.IsRunningInBackground);
            Assert.False(terminal.IsExpanded);
            var summary = Assert.Single(host.ViewModel.TranscriptTurns.SelectMany(turn => turn.Items).OfType<TurnSummaryItem>());
            Assert.False(summary.IsExpanded);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BackgroundChangeQueuedAfterSessionIdle_DoesNotReactivateTheSession()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.Runtime.HasPendingBackgroundWork = true;

            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            rpc.Emit(new SessionBackgroundTasksChangedEvent { Data = new SessionBackgroundTasksChangedData() });
            Dispatcher.UIThread.RunJobs();

            Assert.False(host.IsChatRuntimeActive());
            Assert.False(host.Chat.IsSessionActive);
            Assert.False(host.ViewModel.HasBackgroundActivity);
            Assert.False(host.Runtime.HasPendingBackgroundWork);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AJobsTurn_IsUnattendedOnlyUntilTheSessionSettles()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            host.DataStore.Data.Settings.AwayApprovalBehavior = AwayApprovalBehavior.Skip;
            host.Chat.ApprovalMode = ApprovalMode.AskFirst;
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.ViewModel.MarkTurnUnattended(host.Chat.Id);
            var answered = new List<string>();
            PermissionRequestViewModel? Ask(string requestId) => host.ViewModel.PresentPermissionRequest(
                host.Chat, "session", requestId,
                new PermissionPromptRequestCommands
                {
                    FullCommandText = "git push",
                    Intention = "Publish the branch",
                    CommandIdentifiers = ["git push"],
                    CanOfferSessionApproval = true
                },
                managed: false,
                (_, _, _) =>
                {
                    answered.Add(requestId);
                    return Task.FromResult(true);
                });

            // While the job's turn runs, nobody is there, so the user's Skip choice answers for them.
            Assert.Null(Ask("during-job"));
            Assert.Equal(["during-job"], answered);

            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();

            // Once it settled, what comes next (Regenerate, Edit, a retry) waits for the user.
            Assert.NotNull(Ask("after-job"));
            Assert.Equal(["during-job"], answered);
            Assert.True(host.Chat.IsAwaitingApproval);
            return Task.CompletedTask;
        }, CancellationToken.None);
    }

    [Fact]
    [Trait("Category", "CoreQA")]
    public async Task ChildActivity_AfterAssistantIdle_DoesNotRestartTheAssistantSpinner()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.ViewModel.IsBusy = true;

            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            rpc.Emit(new SubagentStartedEvent
            {
                AgentId = "background-child",
                Data = new SubagentStartedData
                {
                    ToolCallId = "child-tool",
                    AgentName = "task",
                    AgentDisplayName = "Background child",
                    AgentDescription = "Continues independently"
                }
            });
            rpc.Emit(new ToolExecutionStartEvent
            {
                AgentId = "background-child",
                Data = new ToolExecutionStartData { ToolCallId = "child-shell", ToolName = "powershell" }
            });
            rpc.Emit(new SessionBackgroundTasksChangedEvent { Data = new SessionBackgroundTasksChangedData() });
            Dispatcher.UIThread.RunJobs();

            Assert.False(host.ViewModel.IsBusy);
            Assert.False(host.Chat.IsRunning);
            Assert.True(host.IsChatRuntimeActive());
            Assert.Equal(1, host.Runtime.ActiveSubagentExecutionDepth);
            Assert.Equal("InProgress", host.Chat.Messages.Single(message => message.ToolCallId == "child-tool").ToolStatus);
        }, CancellationToken.None);
    }

    /// <summary>
    /// A cancelled sub-agent's desktop call never gets external_tool.completed. It must end with its agent,
    /// not show — and be saved — as running forever, while a sibling agent's work stays live.
    /// </summary>
    [Fact]
    public async Task CancelledSubagent_StopsItsUnfinishedCalls_AndSessionIdleSettlesTheRest()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.MarkRuntimeBusy();

            foreach (var agent in new[] { "cancelled", "sibling" })
            {
                rpc.Emit(new SubagentStartedEvent
                {
                    AgentId = agent,
                    Data = new SubagentStartedData { ToolCallId = agent + "-agent", AgentName = "LogsMigration", AgentDisplayName = "Logs Migration", AgentDescription = "Migrates logs" }
                });
            }
            rpc.Emit(new ExternalToolRequestedEvent
            {
                AgentId = "cancelled",
                Data = new ExternalToolRequestedData
                {
                    RequestId = "stuck-request",
                    SessionId = rpc.Session.SessionId,
                    ToolCallId = "stuck-ui-do",
                    ToolName = "ui_do"
                }
            });
            rpc.Emit(new ToolExecutionStartEvent
            {
                AgentId = "sibling",
                Data = new ToolExecutionStartData { ToolCallId = "sibling-shell", ToolName = "powershell" }
            });
            rpc.Emit(new ToolExecutionStartEvent
            {
                Data = new ToolExecutionStartData { ToolCallId = "orphan-shell", ToolName = "powershell" }
            });
            rpc.Emit(new SubagentCompletedEvent
            {
                Data = new SubagentCompletedData { ToolCallId = "cancelled-agent", AgentName = "LogsMigration", AgentDisplayName = "Logs Migration", Cancelled = true }
            });
            Dispatcher.UIThread.RunJobs();

            string Status(string toolCallId) => host.Chat.Messages.Single(m => m.ToolCallId == toolCallId).ToolStatus!;
            Assert.Equal("cancelled-agent", host.Chat.Messages.Single(m => m.ToolCallId == "stuck-ui-do").ParentToolCallId);
            Assert.Equal("Stopped", Status("cancelled-agent"));
            Assert.Equal("Stopped", Status("stuck-ui-do"));
            Assert.Equal("InProgress", Status("sibling-agent"));
            Assert.Equal("InProgress", Status("sibling-shell"));
            Assert.Equal("InProgress", Status("orphan-shell"));

            rpc.Emit(new SubagentCompletedEvent
            {
                Data = new SubagentCompletedData { ToolCallId = "sibling-agent", AgentName = "LogsMigration", AgentDisplayName = "Logs Migration" }
            });
            var answered = new ChatMessage
            {
                Role = "tool",
                ToolName = "ask_question",
                ToolStatus = "InProgress",
                QuestionId = "answered-question",
                ToolOutput = "User answered: Yes"
            };
            host.Chat.Messages.Add(answered);
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("Completed", Status("sibling-agent"));
            Assert.Equal("Stopped", Status("sibling-shell"));
            Assert.Equal("Stopped", Status("orphan-shell"));
            Assert.Equal("Completed", answered.ToolStatus);
            Assert.True(TranscriptBuilder.ReadStoredQuestion(answered).IsAnswered);
            Assert.DoesNotContain(host.Chat.Messages, m => m.ToolStatus == "InProgress");
        }, CancellationToken.None);
    }

    /// <summary>Copilot's events arrive on the thread that opened the session, which in the app is the UI thread. Other agents' don't.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatASubagentSaid_ShowsOnceOnItsPage(bool onUiThread)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.MarkRuntimeBusy();

            async Task EmitAsync(SessionEvent evt)
            {
                evt.AgentId = "helper";
                if (onUiThread)
                    rpc.Emit(evt);
                else
                    await Task.Run(() => rpc.Emit(evt));
                Dispatcher.UIThread.RunJobs();
            }

            await EmitAsync(new SubagentStartedEvent
            {
                Data = new SubagentStartedData { ToolCallId = "helper-call", AgentName = "explore", AgentDisplayName = "Helper", AgentDescription = "Helps" }
            });
            await EmitAsync(new AssistantReasoningDeltaEvent { Data = new AssistantReasoningDeltaData { ReasoningId = "thought", DeltaContent = "Checking first." } });
            await EmitAsync(new AssistantReasoningEvent { Data = new AssistantReasoningData { ReasoningId = "thought", Content = "Checking first." } });
            await EmitAsync(new AssistantMessageDeltaEvent { Data = new AssistantMessageDeltaData { MessageId = "report", DeltaContent = "Helper ready." } });
            await EmitAsync(new AssistantMessageEvent { Data = new AssistantMessageData { MessageId = "report", Content = "Helper ready." } });
            await EmitAsync(new SubagentCompletedEvent
            {
                Data = new SubagentCompletedData { ToolCallId = "helper-call", AgentName = "explore", AgentDisplayName = "Helper" }
            });

            host.ViewModel.SelectedSubagentRun = Assert.Single(host.ViewModel.SubagentRuns);
            var shown = host.ViewModel.SubagentRunTurns.SelectMany(static turn => turn.Items).ToList();
            Assert.Equal("Helper ready.", Assert.Single(shown.OfType<AssistantMessageItem>()).Content);
            Assert.Equal("Checking first.", Assert.Single(shown.OfType<ReasoningItem>()).Content);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("Removed 1 image from the model request to stay within the 50-image request limit. User-provided images were prioritized over tool-generated images, with newer messages kept first.", null)]
    [InlineData("Removed 12 images from the model request to stay within the 100-image request limit.", "")]
    [InlineData("Image context was automatically adjusted.", "   ")]
    public async Task SessionWarning_AutomaticImageLimit_DoesNotChangeTranscriptOrActivity(string message, string? url)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.MarkRuntimeBusy();
            host.Runtime.IsStreaming = true;
            host.Runtime.StatusText = "Generating reply";
            host.ViewModel.IsBusy = true;
            host.ViewModel.IsStreaming = true;
            host.ViewModel.StatusText = host.Runtime.StatusText;
            var scrollRequests = 0;
            host.ViewModel.ScrollToEndRequested += () => scrollRequests++;

            rpc.Emit(new SessionWarningEvent
            {
                Data = new SessionWarningData
                {
                    WarningType = "image_limit",
                    Message = message,
                    Url = url
                }
            });
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(host.Chat.Messages);
            Assert.Empty(host.ViewModel.Messages);
            Assert.Equal("Generating reply", host.Runtime.StatusText);
            Assert.Equal("Generating reply", host.ViewModel.StatusText);
            Assert.True(host.Runtime.IsBusy);
            Assert.True(host.Runtime.IsStreaming);
            Assert.True(host.ViewModel.IsBusy);
            Assert.True(host.ViewModel.IsStreaming);
            Assert.Equal(0, scrollRequests);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("image_limit", "sign_in", null)]
    [InlineData("image_limit", "future_remediation", null)]
    [InlineData("image_limit", null, "https://github.com/settings/copilot")]
    [InlineData("subscription", null, null)]
    [InlineData("policy", null, null)]
    [InlineData("mcp", null, null)]
    [InlineData("future_warning", null, null)]
    public async Task SessionWarning_ActionableImageLimitAndOtherCategories_RemainVisible(
        string warningType, string? remediation, string? url)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            const string message = "Removed 1 image from the model request to stay within the 50-image request limit.";

            rpc.Emit(new SessionWarningEvent
            {
                Data = new SessionWarningData
                {
                    WarningType = warningType,
                    Message = message,
                    Remediation = remediation is null ? null : new RemediationAction(remediation),
                    Url = url
                }
            });
            Dispatcher.UIThread.RunJobs();

            var warning = Assert.Single(host.Chat.Messages);
            Assert.Equal("system", warning.Role);
            Assert.Equal(message, warning.Content);
            Assert.Same(warning, Assert.Single(host.ViewModel.Messages).Message);
            Assert.Equal(string.Format(Loc.Status_Warning, warningType), host.Runtime.StatusText);
            Assert.Equal(host.Runtime.StatusText, host.ViewModel.StatusText);
        }, CancellationToken.None);
    }

    /// <summary>
    /// An MCP server's sampling request (Azure MCP asks the client's model to pick a command) blocks the
    /// server's tool call until the host answers. Lumi can't run the inference, so it must decline at once;
    /// leaving the request pending hung the plugin tool call and the whole turn forever.
    /// </summary>
    [Fact]
    public async Task McpSamplingRequest_IsDeclinedInsteadOfLeftPending()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);

            rpc.Emit(new SamplingRequestedEvent
            {
                Data = new SamplingRequestedData
                {
                    RequestId = "sampling-request",
                    ServerName = "azure",
                    McpRequestId = JsonSerializer.SerializeToElement(1)
                }
            });

            await rpc.SamplingDecided.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var decision = Assert.Single(rpc.SamplingDecisions);
            Assert.Equal("sampling-request", decision.GetProperty("requestId").GetString());
            Assert.True(!decision.TryGetProperty("response", out var response)
                || response.ValueKind == JsonValueKind.Null);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SendNow_OnReadyActiveSession_DoesNotWaitForAnotherAssistantStart()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();

            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();
            host.QueuePrompt("run this now");

            await host.SendNowAsync(Assert.Single(host.ViewModel.Messages));

            Assert.Equal(1, rpc.AbortCount);
            Assert.False(host.Runtime.SendQueuedNowWhenTurnStarts);
            Assert.False(host.Runtime.IsSessionActive);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AssistantIdle_LeavesAReplyUnreadInAChatWithoutAnActiveDesktopWindow()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.ViewModel.AddDisplayHost();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "The work is done." });

            var unreadAtNotification = new TaskCompletionSource<bool>();
            host.ChatEvents.AttentionRaised += attention =>
            {
                if (attention.ChatId == host.Chat.Id && attention.Kind == ChatAttentionKind.Reply)
                    unreadAtNotification.TrySetResult(host.Chat.HasUnreadMessages);
            };

            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();

            Assert.True(host.ViewModel.IsDisplayedSurface);
            Assert.False(unreadAtNotification.Task.IsCompleted);
            Assert.True(host.Chat.HasUnreadMessages);

            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();

            Assert.True(await unreadAtNotification.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(host.Chat.HasUnreadMessages);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AssistantIdle_WithBackgroundWork_DoesNotNotifyUntilSessionFinishes()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.Runtime.HasPendingBackgroundWork = true;
            host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Started the build in the background." });

            var replies = new List<ChatAttention>();
            host.ChatEvents.AttentionRaised += attention =>
            {
                if (attention.ChatId == host.Chat.Id && attention.Kind == ChatAttentionKind.Reply)
                    replies.Add(attention);
            };

            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(replies);
            Assert.True(host.Chat.IsSessionActive);
            Assert.False(host.Chat.HasUnreadMessages);

            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "continuation" } });
            Dispatcher.UIThread.RunJobs();
            host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Build succeeded." });

            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(replies);

            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();

            var reply = Assert.Single(replies);
            Assert.Equal("Build succeeded.", reply.Text);
            Assert.False(host.Chat.IsSessionActive);
            Assert.True(host.Chat.HasUnreadMessages);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AssistantIdle_AnInboxUpdateDoesNotAnnounceTheReplyBeforeAttachedWorkFinishes()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            var chat = new Chat { IsCompanion = true, Title = "Pixel" };
            using var host = DeferredSendHost.Create(chat);
            host.DataStore.Data.Settings.MyLumi = new() { Enabled = true, ChatId = chat.Id };
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.Runtime.HasPendingBackgroundWork = true;
            chat.Messages.Add(new() { Role = "assistant", Content = "The build is running." });
            Assert.True(host.ViewModel.QueueExternalMessage(chat, "No change", RemoteChatSender.AuthorFor("Calendar"),
                senderChatId: Guid.NewGuid()));
            var replies = new List<string>();
            host.ChatEvents.AttentionRaised += attention => replies.Add(attention.Text);

            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(replies);
            Assert.False(chat.HasUnreadMessages);
            Assert.Empty(rpc.SentMessages);

            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(["The build is running."], replies);
            await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("No change", Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString());
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AssistantIdle_WithBackgroundWork_StoppedBeforeFinish_NeverNotifies()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.Runtime.HasPendingBackgroundWork = true;
            host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Started the build in the background." });

            var replies = new List<ChatAttention>();
            host.ChatEvents.AttentionRaised += attention =>
            {
                if (attention.ChatId == host.Chat.Id && attention.Kind == ChatAttentionKind.Reply)
                    replies.Add(attention);
            };

            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(replies);

            host.Runtime.ManualStopRequested = true;
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData { Aborted = true } });
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(replies);
            Assert.False(host.Chat.IsSessionActive);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SessionIdle_WithQueuedFollowUp_DoesNotNotifyUntilQueuedWorkFinishes()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "First step done." });
            host.Chat.WaitingSends.Add(new ChatMessage { Role = "user", Content = "Follow-up task" });

            var replies = new List<ChatAttention>();
            host.ChatEvents.AttentionRaised += attention =>
            {
                if (attention.ChatId == host.Chat.Id && attention.Kind == ChatAttentionKind.Reply)
                    replies.Add(attention);
            };

            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(replies);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SessionIdle_WithOnlyKeptDetachedShell_StillNotifiesWhenTurnFinishes()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc { ReportsDetachedShells = true };
            rpc.RunningShells.Add("dev-server");
            host.AttachSession(rpc, subscribe: true);
            host.Runtime.KeptDetachedShellIds.Add("dev-server");
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "All tests passed." });

            var replies = new List<ChatAttention>();
            host.ChatEvents.AttentionRaised += attention =>
            {
                if (attention.ChatId == host.Chat.Id && attention.Kind == ChatAttentionKind.Reply)
                    replies.Add(attention);
            };

            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();

            var reply = Assert.Single(replies);
            Assert.Equal("All tests passed.", reply.Text);
            Assert.True(host.Chat.IsSessionActive);
            Assert.True(host.ViewModel.KeepsOnlyDetachedCommands(host.Chat.Id));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RecoveredIdle_AfterAssistantIdle_PublishesHeldReplyNotification()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Recovered answer." });

            var replies = new List<ChatAttention>();
            host.ChatEvents.AttentionRaised += attention =>
            {
                if (attention.ChatId == host.Chat.Id && attention.Kind == ChatAttentionKind.Reply)
                    replies.Add(attention);
            };

            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(replies);

            var applyRecoveredIdle = typeof(ChatViewModel).GetMethod(
                "ApplyRecoveredIdleAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)applyRecoveredIdle.Invoke(host.ViewModel, [host.Chat, null])!;
            Dispatcher.UIThread.RunJobs();

            var reply = Assert.Single(replies);
            Assert.Equal("Recovered answer.", reply.Text);
            Assert.False(host.Chat.IsSessionActive);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AssistantIdle_MyLumisReplyOfAReactionAlone_StillReachesTheMemoryAgent()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            // My Lumi answers some messages, news among them, with a reaction alone (NO_REPLY): nothing to read, but
            // what the user said may be worth remembering. A message with nothing lasting is screened out without a
            // model call, and the agent records the turn it looked at.
            var chat = new Chat { Title = "Pixel", IsCompanion = true };
            var said = new ChatMessage { Role = "user", Content = "haha nice 😄" };
            var silence = new ChatMessage { Role = "assistant", Content = Lumi.Services.MyLumi.CompanionText.SilenceMarker };
            chat.Messages.Add(said);
            chat.Messages.Add(silence);
            using var host = DeferredSendHost.Create(chat);
            host.DataStore.Data.Settings.EnableMemoryAutoSave = true;
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();

            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();

            string? LookedAt()
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                lock (typeof(MemoryAgentService).GetField("_checkpointSync", flags)!.GetValue(host.MemoryAgent)!)
                {
                    return ((Dictionary<Guid, string>)typeof(MemoryAgentService)
                        .GetField("_lastCheckpointByChat", flags)!.GetValue(host.MemoryAgent)!).GetValueOrDefault(chat.Id);
                }
            }

            for (var waited = 0; LookedAt() is null && waited < 2000; waited += 20)
                await Task.Delay(20);
            Assert.Equal($"{said.Id:N}:{silence.Id:N}", LookedAt());
        }, CancellationToken.None);
    }

    [Fact]
    [Trait("Category", "CoreQA")]
    public async Task ReadySession_AdmitsANewTurnWithoutCancelingItsBackgroundLifetime()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            using var backgroundLifetime = new CancellationTokenSource();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.SetTurnCancellation(backgroundLifetime);
            host.Runtime.HasPendingBackgroundWork = true;

            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();

            Assert.True(host.CanStartTurnOnReadySession());
            Assert.False(host.ViewModel.IsAssistantBusy(host.Chat.Id));
            Assert.False(host.ViewModel.IsChatBusyForSend(host.Chat.Id));
            Assert.False(host.ReleasePreviousTurnCancellation());
            Assert.False(backgroundLifetime.IsCancellationRequested);
            Assert.True(host.ViewModel.OwnsLiveChat(host.Chat.Id));
            Assert.Equal(0, rpc.AbortCount);

            using var reservation = host.ViewModel.TryReserveExternalSend(host.Chat.Id);
            Assert.NotNull(reservation);
            Assert.True(host.ViewModel.IsChatBusyForSend(host.Chat.Id));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AssistantIdle_DrainsQueuedMessagesWhileBackgroundWorkContinues()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            using var backgroundLifetime = new CancellationTokenSource();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.SetTurnCancellation(backgroundLifetime);
            host.Runtime.HasPendingBackgroundWork = true;
            host.QueuePrompt("first follow-up");
            host.QueuePrompt("second follow-up");

            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, rpc.SendCount);
            Assert.Equal(["second follow-up"], host.QueuedPrompts());
            Assert.Equal(MessageSteerState.None, host.Chat.Messages[0].SteerDelivery);
            Assert.Equal(MessageSteerState.Queued, host.Chat.Messages[1].SteerDelivery);
            Assert.False(backgroundLifetime.IsCancellationRequested);
            Assert.True(host.Runtime.IsSessionActive);
            Assert.Equal(0, rpc.AbortCount);
            Assert.Equal(0, rpc.DestroyCount);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ReadySession_NewSendDrainsAnEarlierQueuedMessageInOrder()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.Runtime.HasPendingBackgroundWork = true;
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();

            host.QueuePrompt("earlier follow-up");
            await host.SendCoreAsync("new follow-up");
            await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, rpc.SendCount);
            Assert.Equal(["new follow-up"], host.QueuedPrompts());
            Assert.Equal(["earlier follow-up", "new follow-up"], host.Chat.Messages.Select(message => message.Content));
            Assert.Equal(MessageSteerState.None, host.Chat.Messages[0].SteerDelivery);
            Assert.Equal(0, rpc.AbortCount);
            Assert.Equal(0, rpc.DestroyCount);
        }, CancellationToken.None);
    }

    private static RemoteCommand PhoneClarification(Chat chat) =>
        new RemoteCommand(RemoteProtocol.Actions.SendMessage) { AuthenticatedDeviceId = "phone", RequestId = "clarify" }
            .With("chatId", chat.Id.ToString()).With("steer", "true").With("message", "What would change?");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhoneClarification_BlockedModelKeepsTheQuestionAndRejectsTheSend(bool blockedDuringSave)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var storage = new ChatStore(Path.Combine(TestProfile.Root, $"phone-clarification-{Guid.NewGuid():N}.db"));
            using var host = DeferredSendHost.Create(storage: storage);
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.MarkRuntimeBusy();
            var question = host.TrackPendingQuestion();
            host.QuestionMessage.QuestionText = "Which theme?";
            host.ViewModel.Messages.Add(new ChatMessageViewModel(host.QuestionMessage));
            host.ViewModel.RebuildTranscript();
            using var main = new MainViewModel(host.DataStore, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
            main.ChatSurfaceRegistry.Attach(host.ViewModel);
            host.Chat.LastModelUsed = "gpt-4o";
            host.DataStore.Data.Settings.UseBYOKOnly = !blockedDuringSave;
            host.DataStore.IndexSaved += () =>
            {
                if (host.Chat.LastRemoteRequestId == "clarify")
                    host.DataStore.Data.Settings.UseBYOKOnly = true;
            };

            var result = await new RemoteCommandRouter(host.DataStore, main).ExecuteAsync(PhoneClarification(host.Chat), CancellationToken.None);
            Dispatcher.UIThread.RunJobs();

            Assert.True(host.DataStore.Data.Settings.UseBYOKOnly);
            Assert.False(result.Ok);
            Assert.False(question.Task.IsCompleted);
            Assert.Null(host.Chat.LastRemoteRequestId);
            Assert.DoesNotContain(host.Chat.Messages, m => m.Role == "user");
            var items = host.ViewModel.TranscriptTurns.SelectMany(turn => turn.EnumerateItems()).ToList();
            Assert.Empty(items.OfType<UserMessageItem>());
            Assert.False(Assert.Single(items.OfType<QuestionItem>()).IsExpired);
            if (blockedDuringSave)
            {
                Assert.Null(Assert.Single(storage.LoadChats()).Chat.LastRemoteRequestId);
                Assert.DoesNotContain(await storage.ReadAllAsync(host.Chat.Id), m => m.Role == "user");
            }
            Assert.Equal(0, rpc.AbortCount);
            Assert.Equal(0, rpc.SendCount);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DeferredSend_BlockedAtDispatchIsMarkedUndelivered()
    {
        using var host = DeferredSendHost.Create();
        host.Chat.LastModelUsed = "gpt-4o";
        host.QueuePrompt("What would change?");
        host.DataStore.Data.Settings.UseBYOKOnly = true;

        await host.DrainAsync();

        Assert.Empty(host.QueuedPrompts());
        Assert.Equal(MessageSteerState.Failed, Assert.Single(host.Chat.Messages, m => m.Role == "user").SteerDelivery);
    }

    public enum DuringPhoneSave { Unchanged, SwitchChat, SessionIdle, Approval, ReplacementQuestion, AdditionalQuestion }

    [Theory]
    [InlineData(DuringPhoneSave.Unchanged)]
    [InlineData(DuringPhoneSave.SwitchChat)]
    [InlineData(DuringPhoneSave.SessionIdle)]
    [InlineData(DuringPhoneSave.Approval)]
    [InlineData(DuringPhoneSave.ReplacementQuestion)]
    [InlineData(DuringPhoneSave.AdditionalQuestion)]
    public async Task PhoneClarification_DeliversOneFreshTurnAfterPersistence(DuringPhoneSave change)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            var chat = new Chat { Title = "Phone clarification" };
            var store = DeferredSendHost.CreateStore(chat);
            using var rpc = new AbortRpc();
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            var host = new DeferredSendHost(main.ChatVM, chat);
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            var question = host.TrackPendingQuestion("first-choice");
            var router = new RemoteCommandRouter(store, main);
            var command = PhoneClarification(chat);
            PermissionRequestViewModel? approval = null;
            Task<ChatViewModel.PendingQuestionAnswer>? nextQuestion = null;
            var saved = false;
            host.DataStore.IndexSaved += () =>
            {
                if (saved || host.Chat.LastRemoteRequestId != command.RequestId)
                    return;
                saved = true;
                if (change == DuringPhoneSave.SwitchChat)
                {
                    main.NewChatCommand.Execute(null);
                    Assert.NotSame(host.ViewModel, main.ChatVM);
                    Assert.Null(main.ChatVM.CurrentChat);
                    Assert.Same(chat, host.ViewModel.CurrentChat);
                    Assert.True(main.ChatSurfaceRegistry.TryGetLiveOwner(chat.Id, out var owner));
                    Assert.Same(host.ViewModel, owner);
                }
                if (change is DuringPhoneSave.SessionIdle or DuringPhoneSave.ReplacementQuestion)
                    host.ViewModel.SubmitQuestionAnswer("first-choice", "Dark");
                if (change == DuringPhoneSave.SessionIdle)
                    rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
                if (change is DuringPhoneSave.ReplacementQuestion or DuringPhoneSave.AdditionalQuestion)
                    nextQuestion = host.TrackPendingQuestion("next-choice").Task;
                if (change == DuringPhoneSave.Approval)
                    approval = host.ViewModel.PresentPermissionRequest(host.Chat, "session", "approval",
                        new PermissionPromptRequestCommands
                        {
                            FullCommandText = "git push", Intention = "Publish", CommandIdentifiers = ["git push"],
                            CanOfferSessionApproval = true
                        }, managed: false, (_, _, _) => Task.FromResult(true));
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(host.QueuedPrompts());
                Assert.Equal(0, rpc.SendCount);
                Assert.Equal(0, rpc.AbortCount);
            };

            var result = await router.ExecuteAsync(command, CancellationToken.None);
            Assert.True(result.Ok, result.Error);
            Assert.True(saved);
            var interrupted = change is DuringPhoneSave.Unchanged or DuringPhoneSave.SwitchChat;
            Assert.Equal(interrupted ? Loc.Remote_TurnStoppedMessageQueued : Loc.Steer_Queued, result.Message);
            if (nextQuestion is not null)
            {
                Dispatcher.UIThread.RunJobs();
                Assert.False(nextQuestion.IsCompleted);
                Assert.Equal(0, rpc.SendCount);
                if (change == DuringPhoneSave.AdditionalQuestion)
                {
                    Assert.False(question.Task.IsCompleted);
                    host.ViewModel.SubmitQuestionAnswer("first-choice", "Dark");
                }
                host.ViewModel.SubmitQuestionAnswer("next-choice", "Blue");
                rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "continuation" } });
                Dispatcher.UIThread.RunJobs();
                Assert.Single(host.QueuedPrompts());
                Assert.Equal(0, rpc.SendCount);
                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            }
            if (change == DuringPhoneSave.Approval)
            {
                Assert.NotNull(approval);
                Assert.False(approval.IsDecided);
                Assert.False(question.Task.IsCompleted);
                host.ViewModel.SubmitQuestionAnswer(host.QuestionMessage.QuestionId!, "Dark");
                rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, rpc.SendCount);
                await approval.DenyCommand.ExecuteAsync(null);
                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            }
            await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var retry = await router.ExecuteAsync(command, CancellationToken.None);
            Assert.True(retry.Ok, retry.Error);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(interrupted, question.Task.IsCanceled);
            Assert.Equal(interrupted ? 1 : 0, rpc.AbortCount);
            Assert.Equal(1, rpc.SendCount);
            Assert.Null(rpc.LastSendMode);
            // What Lumi adds to a session's first message may follow it.
            Assert.StartsWith(command.Get("message")!, Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString());
            Assert.Empty(host.QueuedPrompts());
            Assert.Single(host.Chat.Messages, m => m.RemoteRequestId == command.RequestId);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(ChatRunOptions.None, ChatRunOptions.Autopilot)]
    [InlineData(ChatRunOptions.Autopilot, ChatRunOptions.None)]
    public async Task StopAndSend_PersistsBeforeIdleDrainAndStopsBeforeDelivery(
        ChatRunOptions runOptions, ChatRunOptions remainingDraft)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.Runtime.HasPendingBackgroundWork = true;
            rpc.RunningShells.Add("preview");
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();
            host.ViewModel.PromptText = "desktop draft";
            host.Chat.DraftRunOptions = ChatRunOptions.Autopilot;
            host.ViewModel.AddAttachment(@"C:\desktop-draft.txt");

            const string requestId = "stop-and-send-fixture";
            var receiptObserved = false;
            host.DataStore.IndexSaved += () =>
            {
                if (receiptObserved || host.Chat.LastRemoteRequestId != requestId)
                    return;
                receiptObserved = true;
                Assert.Empty(host.QueuedPrompts());
                rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, rpc.SendCount);
                Assert.Empty(rpc.CancelledShells);
            };

            Assert.Equal(ChatViewModel.StopAndSendResult.Stopped, await host.ViewModel.StopAndSendExternalMessageAsync(
                host.Chat, "stop and answer this", "Lumi Mobile", "phone", requestId, runOptions: runOptions));
            await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(receiptObserved);
            Assert.Equal(1, rpc.SendCount);
            Assert.Equal(["preview"], rpc.CancelledShells);
            Assert.True(rpc.Operations.IndexOf("cancel:preview") < rpc.Operations.IndexOf("send"));
            Assert.Empty(host.QueuedPrompts());
            var message = Assert.Single(host.Chat.Messages, message => message.Role == "user");
            Assert.Equal(runOptions, message.RunOptions);
            Assert.Equal(remainingDraft, host.Chat.DraftRunOptions);
            Assert.Equal(requestId, message.RemoteRequestId);
            Assert.Equal(MessageSteerState.None, message.SteerDelivery);
            Assert.Empty(message.Attachments);
            Assert.Equal("desktop draft", host.ViewModel.PromptText);
            Assert.Equal([@"C:\desktop-draft.txt"], host.ViewModel.PendingAttachments);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("prompt")]
    [InlineData("workspace")]
    [InlineData("agent")]
    public async Task ReadySession_ConfigurationRefreshPreservesSessionAndBackgroundLifetime(string change)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            var client = (CopilotClient)typeof(CopilotService)
                .GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(TestCopilot.Shared)!;
            using var rpc = new AbortRpc(client);
            using var backgroundLifetime = new CancellationTokenSource();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.SetTurnCancellation(backgroundLifetime);
            host.Runtime.HasPendingBackgroundWork = true;
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();

            if (change == "workspace")
            {
                var project = new Project { Name = "Fixture workspace", WorkingDirectory = Environment.CurrentDirectory };
                host.DataStore.Data.Projects.Add(project);
                host.ViewModel.SetProjectId(project.Id);
            }
            else if (change == "agent")
            {
                var agent = new LumiAgent { Name = "Fixture agent", HasExplicitToolSelection = true };
                host.DataStore.Data.Agents.Add(agent);
                host.ViewModel.SetActiveAgent(agent);
            }
            else
                host.ViewModel.InvalidateSystemPromptSession();

            Assert.True(host.CanStartTurnOnReadySession());
            Assert.False(host.HasConfigurationConflict());
            Assert.True(host.ConsumeSessionRefresh());
            Assert.Equal(rpc.Session.SessionId, host.Chat.CopilotSessionId);
            Assert.Same(rpc.Agent, host.SessionPendingResume());
            Assert.NotSame(rpc.Agent, host.CachedSession);
            Assert.False(backgroundLifetime.IsCancellationRequested);
            Assert.True(host.Runtime.IsSessionActive);
            Assert.True(host.Runtime.HasPendingBackgroundWork);
            Assert.Equal(0, rpc.AbortCount);
            Assert.Equal(0, rpc.DestroyCount);
        }, CancellationToken.None);
    }

    [Fact]
    [Trait("Category", "CoreQA")]
    public async Task AssistantTurnEnd_IsAStepBoundary_NotAssistantReadiness()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();

            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "step" } });
            rpc.Emit(new AssistantTurnEndEvent { Data = new AssistantTurnEndData { TurnId = "step" } });
            Dispatcher.UIThread.RunJobs();

            Assert.True(host.ViewModel.IsBusy);
            Assert.True(host.Chat.IsRunning);
            Assert.True(host.Chat.IsSessionActive);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ChildModelChange_DoesNotOverwriteTheParentComposerOrStreamingModel()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.ViewModel.UpdateModelCapabilities(
            [
                new ModelInfo { Id = "claude-opus-5.5", SupportedReasoningEfforts = ["low", "max"] },
                new ModelInfo { Id = "gpt-6.1-sol", SupportedReasoningEfforts = ["low", "max"] }
            ]);
            host.ViewModel.ApplyModelSelection("claude-opus-5.5", "max");
            host.Chat.LastModelUsed = "claude-opus-5.5";
            host.Chat.LastReasoningEffortUsed = "max";
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            rpc.Emit(new SessionModelChangeEvent
            {
                Data = new SessionModelChangeData { NewModel = "claude-opus-5.5", ReasoningEffort = "max" }
            });
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "parent-turn" } });
            rpc.Emit(new AssistantMessageDeltaEvent
            {
                Data = new AssistantMessageDeltaData { MessageId = "parent-answer", DeltaContent = "Parent reply" }
            });
            Dispatcher.UIThread.RunJobs();
            var answer = Assert.Single(host.ViewModel.Messages, message => message.Role == "assistant").Message;
            Assert.Equal("claude-opus-5.5", answer.Model);

            rpc.Emit(new SessionModelChangeEvent
            {
                AgentId = "independent-sol-reviewer",
                Data = new SessionModelChangeData { NewModel = "gpt-6.1-sol", ReasoningEffort = "low" }
            });
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("claude-opus-5.5", host.ViewModel.SelectedModel);
            Assert.Equal("claude-opus-5.5", host.Chat.LastModelUsed);
            Assert.Equal("claude-opus-5.5", host.Runtime.ActiveModelId);
            Assert.Equal("max", host.Chat.LastReasoningEffortUsed);
            Assert.Equal("claude-opus-5.5", answer.Model);
            Assert.DoesNotContain("gpt-6.1-sol", host.ViewModel.AvailableModels);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("start", false)]
    [InlineData("start", true)]
    [InlineData("resume", false)]
    [InlineData("resume", true)]
    [InlineData("change", false)]
    public async Task SessionModelEvents_UpdateTheLiveModelWithoutReplacingTheChatSelection(string eventType, bool child)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.ViewModel.UpdateModelCapabilities(
            [
                new ModelInfo { Id = "claude-opus-5.5", SupportedReasoningEfforts = ["low", "max"] },
                new ModelInfo { Id = "gpt-6.1-sol", SupportedReasoningEfforts = ["low", "max"] }
            ]);
            host.ViewModel.ApplyModelSelection("claude-opus-5.5", "max");
            host.Chat.LastModelUsed = "claude-opus-5.5";
            host.Chat.LastReasoningEffortUsed = "max";
            host.AttachSession(rpc, subscribe: true);
            host.Runtime.ActiveModelId = "claude-opus-5.5";

            SessionEvent modelEvent = eventType switch
            {
                "start" => new SessionStartEvent
                {
                    Data = new SessionStartData
                    {
                        Version = 1,
                        StartTime = DateTimeOffset.UtcNow,
                        SessionId = rpc.Session.SessionId,
                        Producer = "copilot-agent",
                        CopilotVersion = "1.0.105",
                        SelectedModel = "gpt-6.1-sol",
                        ReasoningEffort = "low"
                    }
                },
                "resume" => new SessionResumeEvent
                {
                    Data = new SessionResumeData
                    {
                        EventCount = 0,
                        ResumeTime = DateTimeOffset.UtcNow,
                        SelectedModel = "gpt-6.1-sol",
                        ReasoningEffort = "low"
                    }
                },
                _ => new SessionModelChangeEvent
                {
                    Data = new SessionModelChangeData { NewModel = "gpt-6.1-sol", ReasoningEffort = "low" }
                }
            };
            modelEvent.AgentId = child ? "reviewer" : null;
            rpc.Emit(modelEvent);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("claude-opus-5.5", host.ViewModel.SelectedModel);
            Assert.Equal("claude-opus-5.5", host.Chat.LastModelUsed);
            Assert.Equal(child ? "claude-opus-5.5" : "gpt-6.1-sol", host.Runtime.ActiveModelId);
            Assert.Equal("max", host.Chat.LastReasoningEffortUsed);
            Assert.Equal(!child, host.ViewModel.AvailableModels.Contains("gpt-6.1-sol"));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ChildLifecycleEvents_DoNotStopTheParentOrConfirmItsSteer()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.MarkRuntimeBusy();
            host.PrepareFreshTurn();
            var steer = host.AddTranscriptMessage("for the parent", MessageSteerState.Steering);
            host.RegisterPendingSteer(steer);

            rpc.Emit(new UserMessageEvent { AgentId = "child", Data = new UserMessageData { Content = "child prompt" } });
            rpc.Emit(new AssistantTurnStartEvent { AgentId = "child", Data = new AssistantTurnStartData { TurnId = "child-turn" } });
            rpc.Emit(new AssistantTurnEndEvent { AgentId = "child", Data = new AssistantTurnEndData { TurnId = "child-turn" } });
            rpc.Emit(new AbortEvent { AgentId = "child", Data = new AbortData { Reason = new Microsoft.Copilot.AbortReason("subagent_cancelled") } });
            rpc.Emit(new SessionErrorEvent { AgentId = "child", Data = new SessionErrorData { ErrorType = "test", Message = "Child failed" } });
            rpc.Emit(new SessionIdleEvent { AgentId = "child", Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();

            Assert.True(host.Runtime.TurnInProgress);
            Assert.False(host.Runtime.AssistantTurnStarted);
            Assert.Equal(1, host.Runtime.PendingSessionUserMessageCount);
            Assert.Equal(MessageSteerState.Steering, steer.SteerState);
            Assert.True(host.IsChatRuntimeActive());

            rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = "for the parent" } });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(MessageSteerState.Steered, steer.SteerState);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ForeignConnectionInputItem_SessionError_OffersRetryWithRebuild()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();

            rpc.Emit(new SessionErrorEvent
            {
                Data = new SessionErrorData
                {
                    StatusCode = 400,
                    ErrorType = "query",
                    Message = "input item ID does not belong to this connection"
                }
            });
            Dispatcher.UIThread.RunJobs();

            Assert.False(host.ViewModel.IsBusy);
            Assert.False(host.Chat.IsRunning);
            Assert.Equal(rpc.Session.SessionId, host.Chat.CopilotSessionId);
            var error = Assert.Single(host.Chat.Messages);
            Assert.Equal(SessionFailureDisposition.RebuildSession, error.FailureDisposition);
            var item = Assert.IsType<ErrorMessageItem>(
                Assert.Single(Assert.Single(host.ViewModel.TranscriptTurns).Items));
            Assert.True(item.ShowRetryButton);
            Assert.NotNull(item.RetryCommand);
            var pending = (HashSet<Guid>)typeof(ChatViewModel)
                .GetField("_pendingSessionInvalidations", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(host.ViewModel)!;
            Assert.Contains(host.Chat.Id, pending);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SteeredParentOutput_StaysOutsideTheRunningChildCard()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            rpc.Emit(new SubagentStartedEvent
            {
                AgentId = "child",
                Data = new SubagentStartedData
                {
                    ToolCallId = "child-tool",
                    AgentName = "task",
                    AgentDisplayName = "Child",
                    AgentDescription = "Background work"
                }
            });
            Dispatcher.UIThread.RunJobs();

            rpc.Emit(new AssistantMessageEvent
            {
                Data = new AssistantMessageData { MessageId = "parent-answer", Content = "PARENT_STEER_OK" }
            });
            rpc.Emit(new AssistantMessageEvent
            {
                AgentId = "child",
                Data = new AssistantMessageData { MessageId = "child-answer", Content = "CHILD_DONE" }
            });
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("PARENT_STEER_OK", Assert.Single(host.Chat.Messages, message => message.Role == "assistant").Content);
            var child = Assert.Single(host.Chat.Messages, message => message.ToolCallId == "child-tool");
            Assert.Contains("CHILD_DONE", child.Content);
            Assert.DoesNotContain("PARENT_STEER_OK", child.Content);
            Assert.Equal("InProgress", child.ToolStatus);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReloadingDuringReasoning_SettlesTheVisibleRowWithoutLosingAReadersChoice(bool readerReopened)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.ApplyDisplayedRuntimeState();
            var vm = host.ViewModel;
            var appeared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.Messages.CollectionChanged += (_, _) =>
            {
                if (vm.Messages.Any(message => message.Role == "reasoning"))
                    appeared.TrySetResult();
            };
            rpc.Emit(new AssistantReasoningDeltaEvent
            {
                Data = new AssistantReasoningDeltaData { ReasoningId = "thinking", DeltaContent = "Checking" }
            });
            await appeared.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await vm.LoadChatAsync(host.Chat);
            var reasoning = Assert.Single(vm.TranscriptTurns.SelectMany(turn => turn.Items).OfType<ReasoningItem>());
            Assert.True(reasoning.IsExpanded);
            if (readerReopened)
            {
                reasoning.IsExpanded = false;
                reasoning.IsExpanded = true;
            }
            rpc.Emit(new AssistantReasoningEvent
            {
                Data = new AssistantReasoningData { ReasoningId = "thinking", Content = "Checked the result." }
            });
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsBusy);
            Assert.Equal(readerReopened, reasoning.IsExpanded);
            Assert.False(reasoning.IsActive);
            Assert.Equal("Checked the result.", reasoning.Content);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AssistantIdle_LateReasoningPrecedesItsAnswerWithoutChangingStoredOrder(bool deltasOnly)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.ApplyDisplayedRuntimeState();
            rpc.Emit(new AssistantMessageEvent
            {
                Data = new AssistantMessageData
                {
                    MessageId = "answer",
                    Content = "The result is ready.",
                    Phase = "final_answer",
                }
            });
            Dispatcher.UIThread.RunJobs();

            if (deltasOnly)
            {
                rpc.Emit(new AssistantReasoningDeltaEvent
                {
                    Data = new AssistantReasoningDeltaData
                    {
                        ReasoningId = "late",
                        DeltaContent = "Checking how to explain the result.",
                    }
                });
            }
            else
            {
                rpc.Emit(new AssistantReasoningEvent
                {
                    Data = new AssistantReasoningData
                    {
                        ReasoningId = "late",
                        Content = "Checking how to explain the result.",
                    }
                });
            }
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();

            Assert.False(host.ViewModel.IsBusy);
            Assert.Equal(["assistant", "reasoning"], host.Chat.Messages.Select(static message => message.Role));
            var turn = Assert.Single(host.ViewModel.TranscriptTurns);
            Assert.Collection(turn.Items.Where(static item => item is not TurnModelItem),
                item => Assert.Equal("Checking how to explain the result.", Assert.IsType<ReasoningItem>(item).Content),
                item => Assert.Equal("The result is ready.", Assert.IsType<AssistantMessageItem>(item).Content));
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviousTurnTerminalCallback_CannotClearTheReplacementTurn(bool abort)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.ViewModel.BeginChatLifecycleTurn(host.Chat);
            host.PrepareFreshTurn();
            rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = "original" } });
            Dispatcher.UIThread.RunJobs();

            if (abort)
                rpc.Emit(new AbortEvent { Data = new AbortData { Reason = Microsoft.Copilot.AbortReason.UserInitiated } });
            else
                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });

            host.ViewModel.BeginChatLifecycleTurn(host.Chat);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            Dispatcher.UIThread.RunJobs();

            Assert.True(host.Runtime.TurnInProgress);
            Assert.Equal(1, host.Runtime.PendingSessionUserMessageCount);
            Assert.True(host.IsChatRuntimeActive());
            Assert.DoesNotContain(host.Chat.Messages, message => message.Role == "error");
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppingAStream_KeepsThePartialTextOutOfTheLatestReply(bool turnEndBeforeAbort)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Previous completed reply." });
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "step" } });
            rpc.Emit(new AssistantMessageDeltaEvent
            {
                Data = new AssistantMessageDeltaData { MessageId = "stopped", DeltaContent = "An unfinished reply" }
            });
            Dispatcher.UIThread.RunJobs();

            host.Runtime.ManualStopRequested = true;
            if (turnEndBeforeAbort)
                rpc.Emit(new AssistantTurnEndEvent { Data = new AssistantTurnEndData { TurnId = "step" } });
            rpc.Emit(new AbortEvent { Data = new AbortData { Reason = Microsoft.Copilot.AbortReason.UserInitiated } });
            Dispatcher.UIThread.RunJobs();

            Assert.Contains(host.Chat.Messages, message => message is { Content: "An unfinished reply", IsStreaming: false });
            Assert.Equal("Previous completed reply.", (await host.DataStore.ReadLatestChatReplyAsync(host.Chat))?.Content);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AbortedIdleAfterReplacementEcho_DoesNotEndTheReplacementTurn()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.ViewModel.BeginChatLifecycleTurn(host.Chat);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = "replacement" } });
            Dispatcher.UIThread.RunJobs();

            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData { Aborted = true } });
            Dispatcher.UIThread.RunJobs();

            Assert.True(host.Runtime.TurnInProgress);
            Assert.Equal(1, host.Runtime.PendingSessionUserMessageCount);
            Assert.True(host.IsChatRuntimeActive());
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SendNow_OnLaterQueuedMessage_MovesTheSelectedMessageToTheFront()
    {
        using var host = DeferredSendHost.Create();
        host.MarkRuntimeBusy();
        host.Runtime.AssistantTurnStarted = true;
        host.QueuePrompt("first");
        host.QueuePrompt("selected");
        var selected = host.ViewModel.Messages.Single(item => item.Content == "selected");

        await host.SendNowAsync(selected);

        Assert.Equal(["selected", "first"], host.QueuedPrompts());
    }

    [Theory]
    [InlineData("ask_question")]
    [InlineData("ask_input")]
    public async Task ComposerSend_InterruptsPendingCardWithoutSubmittingIt(string tool)
    {
        using var host = DeferredSendHost.Create();
        var pending = host.TrackPendingQuestion();
        host.QuestionMessage.ToolName = tool;
        host.ViewModel.PromptText = "Do this later";
        await host.ViewModel.QueueMessageCommand.ExecuteAsync(null);
        Assert.False(pending.Task.IsCompleted);

        host.ViewModel.PromptText = "What is the difference?";
        await host.ViewModel.SendMessageCommand.ExecuteAsync(null);

        Assert.True(pending.Task.IsCanceled);
        Assert.Equal("Failed", host.QuestionMessage.ToolStatus);
        Assert.False(host.IsChatRuntimeActive());
        Assert.Empty(host.ViewModel.PromptText);
        Assert.Equal("What is the difference?", Assert.Single(host.QueuedPrompts()));
        Assert.Equal("Do this later", Assert.Single(host.Chat.WaitingSends).Content);
    }

    [Fact]
    public async Task ComposerSend_DoesNotCancelTwoIndependentRequests()
    {
        using var host = DeferredSendHost.Create();
        var question = host.TrackPendingQuestion("theme");
        var form = host.TrackPendingQuestion("details");
        host.QuestionMessage.ToolName = "ask_input";

        host.ViewModel.PromptText = "What would this change?";
        await host.ViewModel.SendMessageCommand.ExecuteAsync(null);

        Assert.False(question.Task.IsCompleted);
        Assert.False(form.Task.IsCompleted);
        Assert.Equal("What would this change?", Assert.Single(host.QueuedPrompts()));
    }

    [Fact]
    public async Task ComposerSend_DoesNotInterruptAnApprovalAlongsideAQuestion()
    {
        using var host = DeferredSendHost.Create();
        var pending = host.TrackPendingQuestion();
        var approval = host.ViewModel.PresentPermissionRequest(host.Chat, "session", "approval",
            new PermissionPromptRequestCommands
            {
                FullCommandText = "git push", Intention = "Publish", CommandIdentifiers = ["git push"],
                CanOfferSessionApproval = true
            }, managed: false, (_, _, _) => Task.FromResult(true));
        Assert.NotNull(approval);

        host.ViewModel.PromptText = "What would this change?";
        await host.ViewModel.SendMessageCommand.ExecuteAsync(null);

        Assert.False(approval.IsDecided);
        Assert.False(pending.Task.IsCompleted);
    }

    /// <summary>
    /// A pending ask_question task is Lumi-owned state, not SDK turn state. Stopping the SDK tool without
    /// cancelling that task leaves HasPendingQuestion true forever, so the post-stop drain and every later
    /// send remain queued even though the UI says the chat is idle.
    /// </summary>
    [Fact]
    public async Task SendNow_WithPendingQuestion_CancelsQuestionBeforeTheQueuedSendDrain()
    {
        using var host = DeferredSendHost.Create();
        var pendingQuestion = host.TrackPendingQuestion();
        var message = host.AddTranscriptMessage("answer me now", MessageSteerState.Steering);

        Assert.True(host.IsChatRuntimeActive());

        await host.SendNowAsync(message);

        Assert.True(pendingQuestion.Task.IsCanceled);
        Assert.Equal("Failed", host.QuestionMessage.ToolStatus);
        Assert.Equal(MessageSteerState.Queued, message.SteerState);
        Assert.False(host.IsChatRuntimeActive());
        Assert.Contains("answer me now", host.QueuedPrompts());
    }

    /// <summary>A question the user stopped is gone, so it must not reach, or stay on, a phone.</summary>
    [Fact]
    public async Task SendNow_WithPendingQuestion_TakesTheQuestionDownOnPhones()
    {
        using var host = DeferredSendHost.Create();
        var resolved = new List<(Guid ChatId, string RequestId)>();
        host.ChatEvents.AttentionResolved += (chatId, requestId) => resolved.Add((chatId, requestId));
        host.TrackPendingQuestion();
        var message = host.AddTranscriptMessage("answer me now", MessageSteerState.Steering);

        await host.SendNowAsync(message);

        Assert.Contains((host.Chat.Id, "q-send-now"), resolved);
    }

    public enum QuestionStopTiming { None, AfterSubmit, AfterToolReturn }

    [Theory]
    [InlineData(true, QuestionStopTiming.None)]
    [InlineData(false, QuestionStopTiming.None)]
    [InlineData(false, QuestionStopTiming.AfterSubmit)]
    [InlineData(false, QuestionStopTiming.AfterToolReturn)]
    public async Task QuestionTool_OwnsOneCardAndAnswerRegardlessOfSdkEventOrder(bool presentFirst, QuestionStopTiming stop)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            rpc.RegisterTool(host.BuildQuestionTool());
            var presented = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.ViewModel.QuestionAsked += (id, _, _, _) => presented.TrySetResult(id);
            const string callId = "theme-call";
            var arguments = JsonSerializer.SerializeToElement(new
            {
                question = "Which theme?", options = new[] { "Light", "Dark" }, allowFreeText = true, allowMultiSelect = false
            });
            void EmitStart()
            {
                rpc.Emit(new ToolExecutionStartEvent
                {
                    Data = new ToolExecutionStartData { ToolCallId = callId, ToolName = "ask_question", Arguments = arguments }
                });
                Dispatcher.UIThread.RunJobs();
            }

            if (!presentFirst)
                EmitStart();
            var invocation = rpc.BroadcastAsync(new ExternalToolRequestedEvent
            {
                Data = new ExternalToolRequestedData
                {
                    RequestId = "theme", SessionId = rpc.Session.SessionId, ToolCallId = callId,
                    ToolName = "ask_question", Arguments = arguments
                }
            });
            var questionId = await presented.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (presentFirst)
                EmitStart();
            host.ViewModel.SubmitQuestionAnswer(questionId, "Dark");
            if (stop == QuestionStopTiming.AfterSubmit)
                Assert.Null(await host.StopGenerationAsync());

            await invocation.WaitAsync(TimeSpan.FromSeconds(5));
            var message = Assert.Single(host.Chat.Messages, m => m.ToolName == "ask_question");
            Assert.Equal("User answered: Dark", message.ToolOutput);
            if (stop == QuestionStopTiming.AfterToolReturn)
            {
                // The native tool has returned but the SDK hasn't announced completion yet.
                Assert.Equal("InProgress", message.ToolStatus);
                Assert.Null(await host.StopGenerationAsync());
            }
            else if (stop == QuestionStopTiming.None)
            {
                rpc.Emit(new ToolExecutionCompleteEvent
                {
                    Data = new ToolExecutionCompleteData { ToolCallId = callId, Success = true }
                });
            }
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(callId, message.ToolCallId);
            Assert.Equal(questionId, message.QuestionId);
            Assert.Equal("Which theme?", message.QuestionText);
            var transcript = RemoteProjector.BuildTranscript(host.Chat, host.Chat.Messages,
                new RemoteChatStatus { ChatId = host.Chat.Id }, true, true, revision: 1, compact: true);
            var receipt = Assert.Single(transcript.Turns.SelectMany(t => t.Items), i => i.Question is not null);
            Assert.Equal("User answered: Dark", receipt.Question!.Answer);
            Assert.True(receipt.Question.IsAnswered);
            Assert.Null(receipt.Status);
            Assert.Equal("Completed", message.ToolStatus);
            Assert.True(TranscriptBuilder.ReadStoredQuestion(message).IsAnswered);
            var card = Assert.Single(host.ViewModel.TranscriptTurns.SelectMany(turn => turn.EnumerateItems()).OfType<QuestionItem>());
            Assert.Equal(questionId, card.QuestionId);
            Assert.Equal("Dark", card.SelectedAnswer);
            Assert.True(card.IsAnswered);
            Assert.False(card.IsExpired);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task QuestionRequestTimeout_ReleasesTheIdleChat_ForTheNextSend()
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                using var host = DeferredSendHost.Create();
                using var rpc = new AbortRpc();
                host.AttachSession(rpc, subscribe: true);
                rpc.RegisterTool(host.BuildQuestionTool());
                var presented = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                host.ViewModel.QuestionAsked += (id, _, _, _) => presented.TrySetResult(id);
                const string requestId = "expired-question";
                const string toolCallId = "expired-question-call";

                var invocation = rpc.BroadcastAsync(new ExternalToolRequestedEvent
                {
                    Data = new ExternalToolRequestedData
                    {
                        RequestId = requestId,
                        SessionId = rpc.Session.SessionId,
                        ToolCallId = toolCallId,
                        ToolName = "ask_question",
                        Arguments = JsonSerializer.SerializeToElement(new
                        {
                            question = "Approve the rebase?",
                            options = new[] { "Yes", "No" },
                            allowFreeText = true,
                            allowMultiSelect = false
                        })
                    }
                });
                var questionId = await presented.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(host.IsChatRuntimeActive());

                await rpc.BroadcastAsync(new ExternalToolCompletedEvent
                {
                    Data = new ExternalToolCompletedData { RequestId = requestId }
                });
                rpc.Emit(new ToolExecutionCompleteEvent
                {
                    Data = new ToolExecutionCompleteData
                    {
                        ToolCallId = toolCallId,
                        Success = false,
                        Error = new ToolExecutionCompleteError
                        {
                            Message = "External tool request received no response within 1800 seconds.",
                            Code = "failure"
                        }
                    }
                });
                rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
                Dispatcher.UIThread.RunJobs();

                Assert.False(host.Runtime.IsBusy);
                Assert.False(host.Runtime.IsSessionActive);
                await invocation.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                Assert.False(host.IsChatRuntimeActive());
                Assert.False(host.ViewModel.IsChatBusy(host.Chat.Id));
                Assert.True(host.CanStartTurnOnReadySession());
                Assert.True(host.QuestionCard(questionId).IsExpired);
                Assert.Equal("Failed", host.Chat.Messages.Single(m => m.QuestionId == questionId).ToolStatus);

                await TestCopilot.Shared.ConnectAsync();
                await host.SendCoreAsync("Rebase on latest main");
                Assert.Equal(1, rpc.SendCount);
                Assert.Null(rpc.LastSendMode);
                Assert.Empty(host.QueuedPrompts());
                Assert.Equal(MessageSteerState.None, host.Chat.Messages.Last(m => m.Role == "user").SteerDelivery);
                Assert.Equal(0, rpc.AbortCount);
                Assert.Equal(0, rpc.DestroyCount);
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    [Fact]
    public async Task QuestionRequest_AlreadyCanceled_DoesNotCreateAQuestionOrBlockTheChat()
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                using var host = DeferredSendHost.Create();
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();
                var tool = host.BuildQuestionTool();
                Assert.Equal(["question", "options", "allowFreeText", "allowMultiSelect"],
                    tool.JsonSchema.GetProperty("properties").EnumerateObject().Select(property => property.Name));

                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => host.AskQuestionAsync("Never present this", cancellation.Token));
                Dispatcher.UIThread.RunJobs();

                Assert.Empty(host.Chat.Messages);
                Assert.Empty(host.ViewModel.TranscriptTurns);
                Assert.False(host.IsChatRuntimeActive());
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    [Fact]
    public async Task QuestionCancellation_AfterIdleDrain_RetriesTheAlreadyQueuedMessage()
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                await TestCopilot.Shared.ConnectAsync();
                using var host = DeferredSendHost.Create();
                using var rpc = new AbortRpc();
                using var cancellation = new CancellationTokenSource();
                host.AttachSession(rpc);
                var presented = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                host.ViewModel.QuestionAsked += (id, _, _, _) => presented.TrySetResult(id);
                var invocation = host.AskQuestionAsync("Please choose", cancellation.Token);
                await presented.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(host.IsChatRuntimeActive());

                // Idle was processed before the asynchronous SDK cancellation reached the handler.
                host.QueuePrompt("the message already waiting");
                await host.DrainAsync();
                Assert.Equal(0, rpc.SendCount);
                Assert.Single(host.QueuedPrompts());
                Assert.False(host.Runtime.IsSessionActive);

                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => invocation.WaitAsync(TimeSpan.FromSeconds(5)));
                await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Empty(host.QueuedPrompts());
                Assert.Equal(1, rpc.SendCount);
                Assert.Null(rpc.LastSendMode);
                Assert.Single(host.Chat.Messages, m => m.Role == "user");
                Assert.Equal(0, rpc.AbortCount);
                Assert.Equal(0, rpc.DestroyCount);
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    [Fact]
    public async Task QuestionCancellation_ExpiresOnlyThatQuestion_AndPreservesAnotherAnswer()
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                using var host = DeferredSendHost.Create();
                using var cancellation = new CancellationTokenSource();
                var presented = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                host.ViewModel.QuestionAsked += (id, _, _, _) => presented.TrySetResult(id);
                var expired = host.AskQuestionAsync("Expired choice", cancellation.Token);
                var firstId = await presented.Task.WaitAsync(TimeSpan.FromSeconds(5));
                presented = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var active = host.AskQuestionAsync("Active choice");
                var secondId = await presented.Task.WaitAsync(TimeSpan.FromSeconds(5));

                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => expired.WaitAsync(TimeSpan.FromSeconds(5)));
                Dispatcher.UIThread.RunJobs();

                Assert.True(host.QuestionCard(firstId).IsExpired);
                Assert.False(host.QuestionCard(secondId).IsExpired);
                Assert.True(host.IsChatRuntimeActive());
                Assert.False(active.IsCompleted);
                host.ViewModel.SubmitQuestionAnswer(firstId, "too late");
                Assert.Null(host.Chat.Messages.First().ToolOutput);

                host.QuestionCard(secondId).Submit("Yes");
                var result = await active.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("User answered: Yes", result?.ToString());
                Assert.Equal("User answered: Yes", host.Chat.Messages.Last().ToolOutput);
                Assert.True(host.QuestionCard(secondId).IsAnswered);
                Assert.False(host.QuestionCard(secondId).IsExpired);
                Assert.False(host.IsChatRuntimeActive());
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    [Theory]
    [InlineData("Yes")]
    [InlineData("An answer typed on the phone")]
    public async Task RemoteQuestionAnswer_UpdatesTheExistingDesktopCard(string answer)
    {
        var ui = HeadlessTestSession.Start();
        try
        {
            await ui.Dispatch(async () =>
            {
                using var host = DeferredSendHost.Create();
                var presented = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                host.ViewModel.QuestionAsked += (id, _, _, _) => presented.TrySetResult(id);
                var invocation = host.AskQuestionAsync("Choose on the phone");
                var questionId = await presented.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var card = host.QuestionCard(questionId);
                var changed = new List<string?>();
                card.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

                host.ViewModel.SubmitQuestionAnswer(questionId, answer);
                var result = await invocation.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();

                Assert.Same(card, host.QuestionCard(questionId));
                Assert.True(card.IsAnswered);
                Assert.False(card.IsExpired);
                Assert.Equal(answer, card.SelectedAnswer);
                Assert.Contains(nameof(QuestionItem.SelectedAnswer), changed);
                Assert.Contains(nameof(QuestionItem.IsAnswered), changed);
                Assert.Contains($"User answered: {answer}", result?.ToString());
                Assert.Equal($"User answered: {answer}", host.Chat.Messages.Last().ToolOutput);
                Assert.False(host.IsChatRuntimeActive());
            }, CancellationToken.None);
        }
        finally
        {
            await Task.Run(ui.Dispose);
        }
    }

    /// <summary>
    /// "Send now" is offered for exactly the two pending states. A delivered or failed message has
    /// nothing left to expedite.
    /// </summary>
    [Theory]
    [InlineData(MessageSteerState.Queued, true)]
    [InlineData(MessageSteerState.Steering, true)]
    [InlineData(MessageSteerState.Steered, false)]
    [InlineData(MessageSteerState.Failed, false)]
    [InlineData(MessageSteerState.None, false)]
    public void IsSteerInProgress_IsOfferedForPendingMessagesOnly(MessageSteerState state, bool expected)
    {
        var message = new ChatMessageViewModel(new ChatMessage { Role = "user", Content = "m" })
        {
            SteerState = state
        };

        Assert.Equal(expected, message.IsSteerInProgress);
    }

    [Fact]
    public async Task Queue_WhileTheReplyRuns_WaitsAboveTheComposer_AndSendsAfterTheReply()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            host.Runtime.PendingSessionUserMessageCount = 1;

            host.ViewModel.PromptText = "and then  write\nthe tests";
            await host.ViewModel.QueueMessageCommand.ExecuteAsync(null);

            Assert.Equal("", host.ViewModel.PromptText);
            Assert.Equal(0, rpc.SendCount);
            Assert.Empty(host.QueuedPrompts());
            Assert.Empty(host.Chat.Messages);
            var queued = Assert.Single(host.ViewModel.QueuedSends);
            Assert.Equal("and then write the tests", queued.Text);
            Assert.True(host.ViewModel.HasQueuedSends);

            // The reply keeps writing while the message waits; it stays above the queued message.
            host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "the answer" });
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, rpc.SendCount);
            Assert.NotEqual("immediate", rpc.LastSendMode);
            Assert.Equal(["the answer", "and then  write\nthe tests"], host.Chat.Messages.Select(message => message.Content));
            Assert.Equal(MessageSteerState.None, host.Chat.Messages[1].SteerDelivery);
            Assert.Empty(host.ViewModel.QueuedSends);
            Assert.False(host.ViewModel.HasQueuedSends);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ComposerAutopilot_IsScopedToTheDraft_AndHoldsQueuedSendsUntilItStops()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);

            host.ViewModel.ToggleComposerRunOptionCommand.Execute(nameof(ChatRunOptions.Autopilot));
            host.ViewModel.PromptText = "Finish the work";
            await host.ViewModel.SendMessageCommand.ExecuteAsync(null);

            Assert.Equal("autopilot", Assert.Single(rpc.SentMessages).GetProperty("agentMode").GetString());
            Assert.Equal(ChatRunOptions.Autopilot, Assert.Single(host.Chat.Messages).RunOptions);
            Assert.DoesNotContain(host.ViewModel.ComposerRunOptions, option => option.IsSelected);

            rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = "Finish the work" } });
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "autopilot-step" } });
            host.ViewModel.PromptText = "Ordinary follow-up";
            await host.ViewModel.QueueMessageCommand.ExecuteAsync(null);
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData { Mode = SessionMode.Autopilot } });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(UnfinishedChatTurn.Autopilot, host.Chat.UnfinishedTurn);
            Assert.True(host.ViewModel.IsBusy);
            Assert.Single(rpc.SentMessages);
            Assert.Single(host.ViewModel.QueuedSends);

            rpc.Emit(new SessionTaskCompleteEvent { Data = new SessionTaskCompleteData { Summary = "Completed without a separate reply." } });
            rpc.Emit(new SessionAutopilotStoppedEvent { Data = new SessionAutopilotStoppedData { Reason = "task_complete" } });
            await rpc.SecondSendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(UnfinishedChatTurn.None, host.Chat.UnfinishedTurn);
            Assert.Equal(2, rpc.SendCount);
            Assert.True(!rpc.SentMessages[1].TryGetProperty("agentMode", out var mode) || mode.ValueKind == JsonValueKind.Null);
            Assert.Equal(ChatRunOptions.None, host.Chat.Messages.Last().RunOptions);
            Assert.Equal("Completed without a separate reply.", Assert.Single(host.Chat.Messages, message => message.Role == "assistant").Content);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ComposerAutopilot_ResumesWithoutAddingAUserBubble()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc);
            host.MarkRuntimeBusy(turnInProgress: true);
            host.Runtime.IsComposerAutopilot = true;
            host.Runtime.PendingSessionUserMessageCount = 1;

            Assert.Null(await host.ViewModel.TrySetChatPausedAsync(host.Chat, true));
            Assert.True(host.Chat.PauseContinuesAutopilot);
            Assert.Equal(1, rpc.AbortCount);
            Assert.Null(await host.ViewModel.TrySetChatPausedAsync(host.Chat, false));

            var resumed = Assert.Single(rpc.SentMessages);
            Assert.Equal("autopilot", resumed.GetProperty("agentMode").GetString());
            Assert.Equal("automation-lumi-resume", resumed.GetProperty("source").GetString());
            Assert.DoesNotContain(host.Chat.Messages, message => message.Role == "user");
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ComposerParallelAndAutopilot_QueueTogetherAndStartOneNativeFleetRun()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc);
            host.MarkRuntimeBusy(turnInProgress: true);

            host.ViewModel.ToggleComposerRunOptionCommand.Execute(nameof(ChatRunOptions.Autopilot));
            host.ViewModel.ToggleComposerRunOptionCommand.Execute(nameof(ChatRunOptions.Parallel));
            host.ViewModel.PromptText = "Split the work";
            await host.ViewModel.SendMessageCommand.ExecuteAsync(null);
            Assert.Empty(rpc.Operations);
            Assert.Equal(ChatRunOptions.Autopilot | ChatRunOptions.Parallel,
                Assert.Single(host.ViewModel.QueuedSends).Message.RunOptions);
            Assert.DoesNotContain(host.ViewModel.ComposerRunOptions, option => option.IsSelected);

            host.MarkRuntimeTerminal();
            host.ApplyDisplayedRuntimeState();
            await host.DrainAsync();

            Assert.Equal(["mode:autopilot", "fleet"],
                rpc.Operations.Where(operation => operation == "fleet" || operation.StartsWith("mode:", StringComparison.Ordinal)));
            Assert.Equal(0, rpc.SendCount);
            Assert.Contains("Split the work", rpc.FleetPrompt);

            host.MarkRuntimeTerminal();
            host.ApplyDisplayedRuntimeState();
            host.ViewModel.PromptText = "Plain follow-up";
            await host.ViewModel.SendMessageCommand.ExecuteAsync(null);

            Assert.Equal(["mode:autopilot", "fleet", "mode:interactive", "send"],
                rpc.Operations.Where(operation => operation is "fleet" or "send" || operation.StartsWith("mode:", StringComparison.Ordinal)));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ComposerResearch_UsesTheNativeCommandAndSendsItsPreparedRequestOnce()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc);

            host.ViewModel.ToggleComposerRunOptionCommand.Execute(nameof(ChatRunOptions.Parallel));
            host.ViewModel.ToggleComposerRunOptionCommand.Execute(nameof(ChatRunOptions.Research));
            host.ViewModel.PromptText = "Compare the sources";
            await host.ViewModel.SendMessageCommand.ExecuteAsync(null);

            Assert.Contains("Compare the sources", rpc.ResearchInput);
            Assert.True(rpc.SendCount == 1, host.Chat.Messages.LastOrDefault(message => message.Role == "error")?.Content);
            Assert.StartsWith("Native research directive: ", Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString());
            Assert.DoesNotContain("fleet", rpc.Operations);
            Assert.Equal(ChatRunOptions.Research, Assert.Single(host.Chat.Messages).RunOptions);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PauseDuringStrategyPreparation_ResumesTheOriginalPrompt(bool research)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            var releasePreparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var rpc = new AbortRpc { RunPreparation = releasePreparation.Task };
            host.AttachSession(rpc);
            host.Chat.DraftRunOptions = research
                ? ChatRunOptions.Research
                : ChatRunOptions.Autopilot | ChatRunOptions.Parallel;
            host.ViewModel.PromptText = "Finish this original request";
            var sending = host.ViewModel.SendMessageCommand.ExecuteAsync(null);
            await rpc.RunPreparationReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var waitingForResume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Runtime.PauseGate.WaitingChanged += () => waitingForResume.TrySetResult();
            try
            {
                Assert.Null(await host.ViewModel.TrySetChatPausedAsync(host.Chat, paused: true));
                Assert.False(host.Chat.PauseNeedsContinuation);
                Assert.Equal(0, rpc.AbortCount);
                releasePreparation.TrySetResult();
                await waitingForResume.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Empty(rpc.SentMessages);
                Assert.Null(rpc.FleetPrompt);
            }
            finally
            {
                releasePreparation.TrySetResult();
                await host.ViewModel.TrySetChatPausedAsync(host.Chat, paused: false);
            }

            await sending.WaitAsync(TimeSpan.FromSeconds(5));
            var sentPrompt = research
                ? Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString()
                : rpc.FleetPrompt;
            Assert.Contains("Finish this original request", sentPrompt);
            Assert.Single(host.Chat.Messages, message => message.Role == "user");
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ConnectionRetry_DoesNotUseOrConsumeTheNextDraftsStrategy()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc);
            host.Chat.DraftRunOptions = ChatRunOptions.Parallel;
            host.ViewModel.PromptText = "A separate follow-up";

            await host.RetryAfterConnectionLossAsync();

            Assert.Contains("Try again", Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString());
            Assert.Null(rpc.FleetPrompt);
            Assert.Equal(ChatRunOptions.Parallel, host.Chat.DraftRunOptions);
            Assert.Equal("A separate follow-up", host.ViewModel.PromptText);
            Assert.DoesNotContain(host.Chat.Messages, message => message.Role == "user");
        }, CancellationToken.None);
    }

    [Fact]
    public void ComposerStrategy_PersistsOnChatStorage_ShowsOnSentMessage_AndSurvivesEditAndFork()
    {
        var original = new Chat
        {
            Title = "Persisted strategy",
            DraftRunOptions = ChatRunOptions.Autopilot | ChatRunOptions.Parallel
        };
        var json = Lumi.Services.Storage.ChatStorageJson.SerializeChat(original);
        var restored = Lumi.Services.Storage.ChatStorageJson.DeserializeChat(json);
        Assert.Equal(ChatRunOptions.Autopilot | ChatRunOptions.Parallel, restored.DraftRunOptions);
        var cloned = AppDataSnapshotFactory.CreateIndexSnapshot(new AppData { Chats = [original] }).Chats.Single();
        Assert.Equal(original.DraftRunOptions, cloned.DraftRunOptions);

        using var host = DeferredSendHost.Create();
        host.ViewModel.ToggleComposerRunOptionCommand.Execute(nameof(ChatRunOptions.Parallel));
        Assert.True(host.ViewModel.ComposerRunOptions.Single(o => o.Id == nameof(ChatRunOptions.Parallel)).IsSelected);
        var sent = new ChatMessage
        {
            Role = "user",
            Content = "Run with autopilot",
            RunOptions = ChatRunOptions.Autopilot
        };
        host.Chat.Messages.Add(sent);
        host.ViewModel.Messages.Add(new ChatMessageViewModel(sent));

        var userItem = host.ViewModel.TranscriptTurns
            .SelectMany(static turn => turn.EnumerateItems())
            .OfType<UserMessageItem>()
            .Single(item => item.Message.Id == sent.Id);
        Assert.True(userItem.HasRunOptions);
        Assert.Equal(Loc.Get("Composer_Autopilot"), Assert.Single(userItem.RunOptions).Label);

        host.BeginEdit(sent);
        Assert.Equal(ChatRunOptions.Autopilot, host.ViewModel.DraftRunOptions);
        host.ViewModel.ToggleComposerRunOptionCommand.Execute(nameof(ChatRunOptions.Parallel));
        Assert.Equal(ChatRunOptions.Autopilot | ChatRunOptions.Parallel, host.ViewModel.DraftRunOptions);
        // Draft on the chat itself was untouched while editing.
        Assert.Equal(ChatRunOptions.Parallel, host.Chat.DraftRunOptions);

        host.ViewModel.CancelComposerEditCommand.Execute(null);
        Assert.Equal(ChatRunOptions.Parallel, host.ViewModel.DraftRunOptions);

        var fork = ChatForkFactory.CreateFork(original, [sent], sent.Id);
        Assert.Equal(ChatRunOptions.Autopilot, fork.ComposerRunOptions);
        var copy = ChatForkFactory.CreateFork(original, [sent], throughMessageId: null);
        Assert.Equal(ChatRunOptions.Autopilot | ChatRunOptions.Parallel, copy.Chat.DraftRunOptions);
    }

    [Fact]
    public async Task Queue_WhenNothingRuns_IsAnOrdinarySend()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);

            host.ViewModel.PromptText = "just send it";
            await host.ViewModel.QueueMessageCommand.ExecuteAsync(null);
            await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Empty(host.ViewModel.QueuedSends);
            Assert.Equal(1, rpc.SendCount);
            Assert.Equal("just send it", Assert.Single(host.Chat.Messages).Content);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SteerNow_OnAQueuedMessage_SteersItIntoTheRunningReply()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.MarkRuntimeBusy(turnInProgress: true);
        host.Runtime.PendingSessionUserMessageCount = 1;

        host.ViewModel.PromptText = "actually, steer this";
        await host.ViewModel.QueueMessageCommand.ExecuteAsync(null);
        await Assert.Single(host.ViewModel.QueuedSends).SteerNowCommand.ExecuteAsync(null);

        Assert.Empty(host.ViewModel.QueuedSends);
        Assert.Equal(1, rpc.SendCount);
        Assert.Equal("immediate", rpc.LastSendMode);
        Assert.Equal(MessageSteerState.Steering, Assert.Single(host.ViewModel.Messages).SteerState);
    }

    [Fact]
    public async Task Steer_WhileAMessageIsQueued_GoesIntoTheRunningReplyFirst()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.MarkRuntimeBusy(turnInProgress: true);
        host.Runtime.PendingSessionUserMessageCount = 1;

        host.ViewModel.PromptText = "for later";
        await host.ViewModel.QueueMessageCommand.ExecuteAsync(null);
        await host.SendCoreAsync("for now");

        Assert.Equal("immediate", rpc.LastSendMode);
        Assert.Equal("for now", Assert.Single(host.Chat.Messages).Content);
        Assert.Equal("for later", Assert.Single(host.ViewModel.QueuedSends).Text);
    }

    [Fact]
    public async Task Steer_ThatBecomesANewTurn_AppliesTheCurrentProgrammaticToolSetting()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            var settings = host.DataStore.Data.Settings;
            settings.EnableProgrammaticToolCalling = true;
            TestCopilot.Shared.SetSettingsProvider(() => settings);
            try
            {
                await TestCopilot.Shared.ApplyProgrammaticToolCallingForTurnAsync(rpc.Session, CancellationToken.None);
                host.AttachSession(rpc, subscribe: true);
                host.PrepareFreshTurn();
                host.MarkRuntimeBusy();
                host.Runtime.HasPendingBackgroundWork = true;
                host.ViewModel.ChatUpdated += FinishReplyWhilePreparingSteer;

                await host.SendCoreAsync("one more thing");

                Assert.Equal(["programmatic:True", "programmatic:False", "send"], rpc.Operations);
                Assert.Equal("immediate", rpc.LastSendMode);
            }
            finally
            {
                TestCopilot.Shared.SetSettingsProvider(null);
            }

            void FinishReplyWhilePreparingSteer()
            {
                host.ViewModel.ChatUpdated -= FinishReplyWhilePreparingSteer;
                settings.EnableProgrammaticToolCalling = false;
                rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
                Dispatcher.UIThread.RunJobs();
                Assert.False(host.ViewModel.IsAssistantBusy(host.Chat.Id));
                Assert.True(host.Runtime.HasPendingBackgroundWork);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RemovingAQueuedMessage_DropsIt_AndAFailedReplyKeepsTheRestAsUndelivered()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.MarkRuntimeBusy(turnInProgress: true);

        host.ViewModel.PromptText = "drop me";
        await host.ViewModel.QueueMessageCommand.ExecuteAsync(null);
        host.ViewModel.PromptText = "keep me";
        await host.ViewModel.QueueMessageCommand.ExecuteAsync(null);
        host.ViewModel.QueuedSends[0].RemoveCommand.Execute(null);

        Assert.Equal("keep me", Assert.Single(host.ViewModel.QueuedSends).Text);
        Assert.True(host.ViewModel.OwnsLiveChat(host.Chat.Id));

        host.FailQueued();

        Assert.Empty(host.ViewModel.QueuedSends);
        var message = Assert.Single(host.Chat.Messages);
        Assert.Equal("keep me", message.Content);
        Assert.Equal(MessageSteerState.Failed, message.SteerDelivery);
        Assert.Equal(0, rpc.SendCount);
    }

    [Fact]
    public async Task Pause_HoldsQueuedMessagesDurably_AfterEarlierDeferredSends()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.MarkRuntimeBusy(turnInProgress: true);
        host.Runtime.PendingSessionUserMessageCount = 1;
        host.ViewModel.PromptText = "queued for after";
        await host.ViewModel.QueueMessageCommand.ExecuteAsync(null);
        host.QueuePrompt("deferred earlier");

        host.ViewModel.SetChatPaused(host.Chat, true);

        Assert.Empty(host.ViewModel.QueuedSends);
        Assert.Equal(["deferred earlier", "queued for after"], host.QueuedPrompts());
        Assert.All(host.Chat.Messages, message =>
        {
            Assert.True(message.IsPendingPausedSend);
            Assert.Equal(MessageSteerState.Queued, message.SteerDelivery);
        });
    }

    [Fact]
    public async Task DeletingAChat_DropsItsQueuedMessages_WithoutWritingThemIntoIt()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.MarkRuntimeBusy(turnInProgress: true);
        host.ViewModel.PromptText = "never sent";
        await host.ViewModel.QueueMessageCommand.ExecuteAsync(null);

        host.CleanupSession();

        Assert.Empty(host.ViewModel.QueuedSends);
        Assert.Empty(host.Chat.Messages);
        Assert.False(host.ViewModel.OwnsLiveChat(host.Chat.Id));
    }

    [Fact]
    public async Task EditingAQueuedMessage_PutsItBackInTheComposer_KeepingTheDraftAfterIt()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.MarkRuntimeBusy(turnInProgress: true);
        var file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "queued-note.txt");
        host.ViewModel.AddAttachment(file);
        host.ViewModel.PromptText = "queued words";
        await host.ViewModel.QueueMessageCommand.ExecuteAsync(null);
        host.ViewModel.PromptText = "draft in progress";

        host.ViewModel.QueuedSends[0].EditCommand.Execute(null);

        Assert.Empty(host.ViewModel.QueuedSends);
        Assert.Equal("queued words" + Environment.NewLine + Environment.NewLine + "draft in progress", host.ViewModel.PromptText);
        Assert.Equal([file], host.ViewModel.PendingAttachments);
        Assert.Empty(host.Chat.Messages);
        Assert.Equal(0, rpc.SendCount);
    }

    [Fact]
    public async Task QueuedMessages_AreNumberedInSendingOrder()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.MarkRuntimeBusy(turnInProgress: true);
        foreach (var prompt in new[] { "one", "two", "three" })
        {
            host.ViewModel.PromptText = prompt;
            await host.ViewModel.QueueMessageCommand.ExecuteAsync(null);
        }

        host.ViewModel.QueuedSends[0].RemoveCommand.Execute(null);

        Assert.Equal([("two", 1), ("three", 2)], host.ViewModel.QueuedSends.Select(item => (item.Text, item.Position)));
    }

    [Fact]
    public async Task SessionReleaseCleanup_CompletesWithoutPostingToUiDispatcher_AndNeverRacesHeadlessStartup()
    {
        var trackRelease = typeof(ChatViewModel)
            .GetMethod("TrackPendingSessionRelease", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var releaseGateField = typeof(ChatViewModel)
            .GetField("_sessionReleaseGate", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var releaseTasksField = typeof(ChatViewModel)
            .GetField("_sessionReleaseTasks", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Verify completion clears tracking directly without relying on Dispatcher.UIThread.Post.
        using (var host = DeferredSendHost.Create())
        {
            var pendingRelease = new TaskCompletionSource();
            trackRelease.Invoke(host.ViewModel, [host.Chat.Id, pendingRelease.Task]);
            var releaseGate = releaseGateField.GetValue(host.ViewModel)!;
            var releaseTasks = (Dictionary<Guid, Task>)releaseTasksField.GetValue(host.ViewModel)!;
            bool trackedBefore;
            lock (releaseGate)
                trackedBefore = releaseTasks.ContainsKey(host.Chat.Id);
            Assert.True(trackedBefore);

            await Task.Run(() => pendingRelease.SetResult());
            bool trackedAfter;
            lock (releaseGate)
                trackedAfter = releaseTasks.ContainsKey(host.Chat.Id);
            Assert.False(trackedAfter);
        }

        // Exercise rapid non-headless session cleanup/disposal immediately followed by headless startup.
        for (var i = 0; i < 8; i++)
        {
            using (var host = DeferredSendHost.Create())
            using (var rpc = new AbortRpc())
            {
                host.AttachSession(rpc);
                host.CleanupSession();
            }

            using var ui = HeadlessTestSession.Start();
            await ui.Dispatch(() =>
            {
                Assert.True(Dispatcher.UIThread.CheckAccess());
            }, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(PendingSteerAction.Cancel)]
    [InlineData(PendingSteerAction.Queue)]
    [InlineData(PendingSteerAction.Edit)]
    public async Task PendingSteer_IsTakenBackFromTheSession_WithoutStoppingTheReply(PendingSteerAction action)
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.MarkRuntimeBusy(turnInProgress: true);
        host.Runtime.PendingSessionUserMessageCount = 1;
        host.ViewModel.PromptText = "draft in progress";
        await host.SendCoreAsync("actually, use tea");
        var steer = Assert.Single(host.ViewModel.Messages);
        Assert.Equal(MessageSteerState.Steering, steer.SteerState);
        Assert.Contains(UserBubbles(host), item => item.Message == steer.Message);
        Assert.Equal(1, host.ViewModel.WorkspaceMessages.TotalCount);

        Assert.Equal(SteerWithdrawal.Taken, await host.ViewModel.WithdrawPendingSteerAsync(steer.Message, action));

        var withdrawal = Assert.Single(rpc.Withdrawals);
        Assert.Equal(Assert.Single(rpc.SentMessageIds), withdrawal.GetProperty("messageId").GetString());
        Assert.Equal(
            Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString(),
            withdrawal.GetProperty("expectedPrompt").GetString());
        Assert.Equal(0, rpc.AbortCount);
        Assert.True(host.Runtime.IsBusy);
        Assert.Empty(host.Chat.Messages);
        Assert.Empty(host.ViewModel.Messages);
        Assert.Empty(UserBubbles(host));
        Assert.Equal(0, host.ViewModel.WorkspaceMessages.TotalCount);
        Assert.Equal(
            action == PendingSteerAction.Queue ? ["actually, use tea"] : [],
            host.ViewModel.QueuedSends.Select(item => item.Text));
        Assert.Equal(
            action == PendingSteerAction.Edit
                ? "actually, use tea" + Environment.NewLine + Environment.NewLine + "draft in progress"
                : "draft in progress",
            host.ViewModel.PromptText);
    }

    [Fact]
    public async Task TakingBackASteer_LeavesTheSkillsItCarriedForTheNextMessage()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.MarkRuntimeBusy(turnInProgress: true);
        host.Runtime.PendingSessionUserMessageCount = 1;
        var skill = new Lumi.Models.Skill { Name = "Tea expert", Content = "Brew green tea at 80 degrees." };
        host.DataStore.Data.Skills.Add(skill);
        host.ViewModel.AddSkill(skill);

        await host.SendCoreAsync("actually, use tea");
        Assert.Contains(skill.Content, Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString());
        Assert.Equal(SteerWithdrawal.Taken, await host.ViewModel.WithdrawPendingSteerAsync(
            Assert.Single(host.ViewModel.Messages).Message, PendingSteerAction.Cancel));

        await host.SendCoreAsync("use tea, but iced");
        Assert.Contains(skill.Content, rpc.SentMessages[1].GetProperty("prompt").GetString());
    }

    [Fact]
    public async Task TakingBackASteer_LeavesTheSessionsEchoesToTheOthers()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.MarkRuntimeBusy(turnInProgress: true);
        host.Runtime.PendingSessionUserMessageCount = 1;
        await host.SendCoreAsync("first");
        await host.SendCoreAsync("second");
        var (first, second) = (host.ViewModel.Messages[0], host.ViewModel.Messages[1]);

        Assert.Equal(SteerWithdrawal.Taken, await host.ViewModel.WithdrawPendingSteerAsync(first.Message, PendingSteerAction.Cancel));
        // The session read the second one first: it stays, and its echo still confirms it.
        rpc.WithdrawReply = (Removed: false, Interrupted: false);
        Assert.Equal(SteerWithdrawal.NotTaken,
            await host.ViewModel.WithdrawPendingSteerAsync(second.Message, PendingSteerAction.Cancel));
        var shown = Assert.Single(host.ViewModel.Messages);
        Assert.Same(second.Message, shown.Message);
        Assert.Equal(MessageSteerState.Steering, shown.SteerState);
        host.ConfirmPendingSteer(rpc.SentMessageIds[1]);

        Assert.Equal(MessageSteerState.Steered, shown.SteerState);
        Assert.Equal(2, rpc.Withdrawals.Count);
    }

    [Fact]
    public async Task TakingBackASteer_WhileTheSessionReadsTheNextOne_ConfirmsTheOneItReadById()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            await host.SendCoreAsync("first");
            await host.SendCoreAsync("second");
            var (first, second) = (host.ViewModel.Messages[0], host.ViewModel.Messages[1]);
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rpc.WithdrawGate = answer.Task;

            var takingBack = host.ViewModel.WithdrawPendingSteerAsync(first.Message, PendingSteerAction.Cancel);
            await rpc.WithdrawReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // The session takes the first back and reads the second before its answer reaches Lumi.
            rpc.Emit(new UserMessageEvent
            {
                Data = new UserMessageData { Content = "second", MessageId = rpc.SentMessageIds[1] }
            });
            Dispatcher.UIThread.RunJobs();
            answer.SetResult();

            Assert.Equal(SteerWithdrawal.Taken, await takingBack);
            var shown = Assert.Single(host.ViewModel.Messages);
            Assert.Same(second.Message, shown.Message);
            Assert.Equal(MessageSteerState.Steered, shown.SteerState);
            Assert.False(shown.CanSendNow);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task TakingBackASteerThatStartedATurn_StopsThatTurnAsTheUsersStop(bool removed, bool abortBeforeAnswer)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            Loc.Load("en");
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "running" } });
            Dispatcher.UIThread.RunJobs();
            // The running reply answers another chat, until the user's own words take part in it.
            host.Runtime.BeginReply(new ChatMessage { Role = "user", ReplyToSender = true });
            await host.SendCoreAsync("actually, use tea");
            var steer = Assert.Single(host.ViewModel.Messages);
            // The steer already started a turn, so Copilot can only take it back by interrupting that turn, and
            // removes it only while the reply hasn't answered it.
            rpc.WithdrawReply = (removed, Interrupted: true);
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rpc.WithdrawGate = answer.Task;

            var takingBack = host.ViewModel.WithdrawPendingSteerAsync(steer.Message, PendingSteerAction.Cancel);
            await rpc.WithdrawReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            void Interrupt()
            {
                rpc.Emit(new AbortEvent { Data = new AbortData { Reason = new AbortReason("user_initiated") } });
                Dispatcher.UIThread.RunJobs();
            }

            if (abortBeforeAnswer)
                Interrupt();
            answer.SetResult();
            var outcome = await takingBack;
            Dispatcher.UIThread.RunJobs();
            if (!abortBeforeAnswer)
                Interrupt();

            Assert.Equal(removed ? SteerWithdrawal.Taken : SteerWithdrawal.ReplyStopped, outcome);
            Assert.Equal(!removed, host.Chat.Messages.Contains(steer.Message));
            if (!removed)
                Assert.Equal(MessageSteerState.Steered, steer.SteerState);
            // A steer the reply read takes the user into its audience, as any read steer does; one taken back unread doesn't.
            Assert.Equal(removed, host.Runtime.ReplyToSenderOnly);
            // The user's stop, not a broken session: the session stays and the status says Stopped.
            Assert.Equal(Loc.Status_Stopped, host.Runtime.StatusText);
            Assert.Same(rpc.Agent, host.CachedSession);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EditFromThePhone_TakesTheSteerBackWhole_AndTheReplyEndingMeanwhileSendsNothing()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            Loc.Load("en");
            var chat = new Chat { Title = "steered" };
            var dataStore = new DataStore(new AppData
            {
                Chats = [chat],
                Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false, NotificationsEnabled = false }
            });
            using var main = new MainViewModel(dataStore, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
            main.ChatVM.CurrentChat = chat;
            var host = DeferredSendHost.ForMainWindow(main, chat);
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            await host.SendCoreAsync("use tea, not coffee");
            var steer = Assert.Single(host.ViewModel.Messages);
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rpc.WithdrawGate = answer.Task;

            var editing = new RemoteCommandRouter(dataStore, main).ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.EditSteeredMessage)
                    .With("chatId", chat.Id.ToString())
                    .With("messageId", steer.Message.Id.ToString()),
                CancellationToken.None);
            await rpc.WithdrawReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // The reply finishes while the PC is still taking the message back.
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();
            answer.SetResult();
            var edited = await editing;
            await host.DrainAsync();

            Assert.True(edited.Ok, edited.Error);
            Assert.Equal("use tea, not coffee", edited.Text);
            Assert.Equal(1, rpc.SendCount);
            Assert.Empty(host.ViewModel.QueuedSends);
            Assert.Empty(host.QueuedPrompts());
            Assert.DoesNotContain(chat.Messages, message => message.Content == "use tea, not coffee");
            // It went to the phone's composer, not the PC's.
            Assert.True(string.IsNullOrEmpty(host.ViewModel.PromptText));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DeferredSteer_IsTakenBackWithoutAskingTheSession()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        host.MarkRuntimeBusy();
        host.QueuePrompt("wait for the turn");
        var deferred = Assert.Single(host.ViewModel.Messages);
        Assert.True(deferred.CanSendNow);

        Assert.Equal(SteerWithdrawal.Taken, await host.ViewModel.WithdrawPendingSteerAsync(deferred.Message, PendingSteerAction.Queue));

        Assert.Empty(rpc.Withdrawals);
        Assert.Empty(host.QueuedPrompts());
        Assert.Empty(host.Chat.Messages);
        Assert.Empty(UserBubbles(host));
        Assert.Equal("wait for the turn", Assert.Single(host.ViewModel.QueuedSends).Text);
    }

    [Fact]
    public async Task ASteerMovedToTheQueue_IsShownAgainWithItsSkill_WhenTheQueueSendsIt()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc);
            host.MarkRuntimeBusy(turnInProgress: true);
            host.Runtime.PendingSessionUserMessageCount = 1;
            var skill = new Lumi.Models.Skill { Name = "Tea expert", Content = "Brew green tea at 80 degrees." };
            host.DataStore.Data.Skills.Add(skill);
            host.ViewModel.AddSkill(skill);
            await host.SendCoreAsync("actually, use tea");
            var steer = Assert.Single(host.ViewModel.Messages).Message;
            Assert.Equal("Tea expert", Assert.Single(Assert.Single(UserBubbles(host)).SkillChips).Name);
            Assert.Equal(SteerWithdrawal.Taken, await host.ViewModel.WithdrawPendingSteerAsync(steer, PendingSteerAction.Queue));
            Assert.Empty(UserBubbles(host));

            host.MarkRuntimeTerminal();
            host.ApplyDisplayedRuntimeState();
            await host.DrainAsync();

            Assert.Empty(host.ViewModel.QueuedSends);
            Assert.Contains("actually, use tea", rpc.SentMessages[^1].GetProperty("prompt").GetString());
            var bubble = Assert.Single(UserBubbles(host));
            Assert.Same(steer, bubble.Message);
            Assert.Equal("Tea expert", Assert.Single(bubble.SkillChips).Name);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ASteerAnotherChatSent_StillShowsThatChat_WhenTheQueueSendsIt()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            Loc.Load("en");
            using var host = DeferredSendHost.Create();
            // A namesake leaves the sender's id as the only way to find it.
            var manager = new Chat { Title = "PR manager" };
            host.DataStore.Data.Chats.AddRange([manager, new Chat { Title = "PR manager" }]);
            using var rpc = new AbortRpc();
            host.AttachSession(rpc);
            host.MarkRuntimeBusy(turnInProgress: true);
            host.Runtime.PendingSessionUserMessageCount = 1;
            Assert.Equal(ChatViewModel.SteerResult.Submitted, await host.ViewModel.SteerManagedMessageAsync(
                host.Chat, "check the notes", RemoteChatSender.AuthorFor(manager.Title), senderChatId: manager.Id));
            var steer = Assert.Single(host.ViewModel.Messages).Message;
            Assert.Equal(manager.Id, Assert.Single(UserBubbles(host)).Sender!.ChatId);
            Assert.Equal(SteerWithdrawal.Taken, await host.ViewModel.WithdrawPendingSteerAsync(steer, PendingSteerAction.Queue));

            host.MarkRuntimeTerminal();
            host.ApplyDisplayedRuntimeState();
            await host.DrainAsync();

            // The first send steered it; a second can only be the queue's.
            Assert.Equal(2, rpc.SendCount);
            Assert.Contains("check the notes", rpc.SentMessages[^1].GetProperty("prompt").GetString());
            var bubble = Assert.Single(UserBubbles(host));
            Assert.Same(steer, bubble.Message);
            Assert.Equal(manager.Id, bubble.Sender!.ChatId);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ASteerItsAgentTookInItself_IsntOfferedForTakingBack()
    {
        using var host = DeferredSendHost.Create();
        using var rpc = new AbortRpc();
        host.AttachSession(rpc);
        TestCopilot.CacheSession(host.ViewModel, host.Chat.Id, new KeepsSteers(rpc.Agent), displayed: true);
        host.MarkRuntimeBusy(turnInProgress: true);
        host.Runtime.PendingSessionUserMessageCount = 1;
        await host.SendCoreAsync("actually, use tea");

        var steer = Assert.Single(host.ViewModel.Messages);
        Assert.Equal(MessageSteerState.Steering, steer.SteerState);
        Assert.True(steer.CanSendNow);
        Assert.False(steer.CanWithdraw);
        Assert.False(steer.CanEditSteer);
        // A phone hears the same from the PC.
        var row = RemoteProjector.BuildTranscript(host.Chat, [LumiRemoteServer.CloneMessageForRemote(steer.Message)],
                new RemoteChatStatus { ChatId = host.Chat.Id }, showReasoning: true, showToolCalls: true, revision: 1,
                canTakeBackSteers: true)
            .Turns.SelectMany(static turn => turn.Items).Single();
        Assert.True(row.CanSendNow);
        Assert.False(row.CanWithdraw);
        Assert.False(row.CanEditSteer);

        // Asked anyway, it stays with the reply, and the session is never asked for it.
        Assert.Equal(SteerWithdrawal.NotTaken, await host.ViewModel.WithdrawPendingSteerAsync(steer.Message, PendingSteerAction.Cancel));
        Assert.Empty(rpc.Withdrawals);
        Assert.Equal(MessageSteerState.Steering, steer.SteerState);
        Assert.Same(steer.Message, Assert.Single(host.Chat.Messages));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AQuietRun_IsJoinedByTheUsersSteerOnceItCantBeTakenBack(bool keptByAgent)
    {
        using var host = DeferredSendHost.Create();
        host.MarkRuntimeBusy(turnInProgress: true);
        var wake = new ChatMessage { Role = "user", Activity = new ChatActivity { Kind = "update" } };
        host.Chat.Messages.Add(wake);
        host.Runtime.BackgroundTurn = new BackgroundTurnState { Wake = wake };
        host.Chat.Messages.Add(new ChatMessage
        {
            Role = "user", Content = "How many are left?", SteerDelivery = MessageSteerState.Steering, IsSteerKeptByAgent = keptByAgent
        });

        // Until then the run stays as quiet as it was, since the user can still take the steer back.
        Assert.Equal(!keptByAgent, host.ViewModel.IsJobRunQuiet(host.Chat));
    }

    /// <summary>A session that steers, as an agent that takes a steer in itself does, but can't hand one back.</summary>
    private sealed class KeepsSteers(IAgentSession inner) : IAgentSession
    {
        public IAgentService Service => inner.Service;
        public string SessionId => inner.SessionId;
        public bool IsConnected => inner.IsConnected;
        public AgentCapabilities Capabilities { get; } = inner.Capabilities with { CanWithdrawSteer = false };
        public AgentModelOptions? ModelOptions => inner.ModelOptions;
        public Task ValidateAsync(CancellationToken ct) => inner.ValidateAsync(ct);
        public Task SetModelAsync(string? model, SetModelOptions options, CancellationToken cancellationToken = default) =>
            inner.SetModelAsync(model, options, cancellationToken);
        public IDisposable On<T>(Action<T> handler) where T : SessionEvent => inner.On(handler);
        public Task<string> SendAsync(MessageOptions options, CancellationToken cancellationToken = default) =>
            inner.SendAsync(options, cancellationToken);
        public Task AbortAsync(CancellationToken cancellationToken = default) => inner.AbortAsync(cancellationToken);
        public Task<int?> GetExpectedUserMessageCountAsync(int fallback, bool verifyWithLiveEvents, CancellationToken ct) =>
            inner.GetExpectedUserMessageCountAsync(fallback, verifyWithLiveEvents, ct);
        // Asking would still reach the session's queue, where the test sees it.
        public Task<QueueWithdrawMessageResult> WithdrawSteerAsync(string messageId, string prompt) =>
            inner.WithdrawSteerAsync(messageId, prompt);
        public ValueTask DisposeAsync() => default;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditingASteer_WhileTheUserOpensAnotherChat_ReturnsItToItsOwnComposerWithoutQueuingIt(
        bool answeredWhileItOpens)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            Loc.Load("en");
            using var host = DeferredSendHost.Create();
            var other = new Chat { Title = "other" };
            host.DataStore.Data.Chats.Add(other);
            using var rpc = new AbortRpc();
            host.AttachSession(rpc);
            host.MarkRuntimeBusy(turnInProgress: true);
            host.Runtime.PendingSessionUserMessageCount = 1;
            await host.SendCoreAsync("actually, use tea");
            var steer = Assert.Single(host.ViewModel.Messages).Message;
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rpc.WithdrawGate = answer.Task;

            if (answeredWhileItOpens)
            {
                // Run above the rendering step the other chat's load waits at, so the answer comes after the
                // composer's text was put aside for the steer's chat and before the other chat shows.
                Task opening = null!;
                Dispatcher.UIThread.Invoke(() =>
                {
                    var editing = host.ViewModel.WithdrawPendingSteerAsync(steer, PendingSteerAction.Edit);
                    RunSendJobsUntil(() => rpc.WithdrawReceived.Task.IsCompleted);
                    opening = host.ViewModel.LoadChatAsync(other);
                    answer.SetResult();
                    RunSendJobsUntil(() => editing.IsCompleted);
                    Assert.False(opening.IsCompleted);
                    Assert.Equal(SteerWithdrawal.Taken, editing.Result);
                }, DispatcherPriority.Send);
                await opening;
                Assert.Same(other, host.ViewModel.CurrentChat);
                Assert.Equal("", host.ViewModel.PromptText);
            }
            else
            {
                var editing = host.ViewModel.WithdrawPendingSteerAsync(steer, PendingSteerAction.Edit);
                await rpc.WithdrawReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await host.ViewModel.LoadChatAsync(other);
                host.ViewModel.PromptText = "a note for the other chat";
                answer.SetResult();
                Assert.Equal(SteerWithdrawal.Taken, await editing);
                Assert.Equal("a note for the other chat", host.ViewModel.PromptText);
            }

            // Not in its chat's queue, where the reply ending would send it unchanged, nor in the chat on screen.
            Assert.Empty(host.Chat.WaitingSends);
            Assert.DoesNotContain(steer, host.Chat.Messages);
            host.MarkRuntimeTerminal();
            await host.DrainAsync();
            Assert.Equal(1, rpc.SendCount);

            await host.ViewModel.LoadChatAsync(host.Chat);
            Assert.Equal("actually, use tea", host.ViewModel.PromptText);
        }, CancellationToken.None);
    }

    /// <summary>Waits for <paramref name="condition"/> running only Send-priority jobs, so rendering and work
    /// waiting for it stay where they are.</summary>
    private static void RunSendJobsUntil(Func<bool> condition)
    {
        for (var waited = 0; !condition() && waited < 5000; waited += 5)
        {
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Send);
            Thread.Sleep(5);
        }
        Assert.True(condition());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MovingToTheQueueASteerThatStartedATurn_SendsItOnceCopilotRemovedThatTurn(bool abortBeforeAnswer)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            Loc.Load("en");
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "running" } });
            Dispatcher.UIThread.RunJobs();
            Assert.NotEqual(UnfinishedChatTurn.None, host.Chat.UnfinishedTurn);
            await host.SendCoreAsync("actually, use tea");
            var steer = Assert.Single(host.ViewModel.Messages);
            // The steer started a turn the model hasn't answered: Copilot interrupts that turn and removes it.
            rpc.WithdrawReply = (Removed: true, Interrupted: true);
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rpc.WithdrawGate = answer.Task;

            var moving = host.ViewModel.WithdrawPendingSteerAsync(steer.Message, PendingSteerAction.Queue);
            await rpc.WithdrawReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            void Interrupt()
            {
                rpc.Emit(new AbortEvent { Data = new AbortData { Reason = new AbortReason("user_initiated") } });
                rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData { Aborted = true } });
                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData { Aborted = true } });
                Dispatcher.UIThread.RunJobs();
            }

            if (abortBeforeAnswer)
                Interrupt();
            answer.SetResult();
            Assert.Equal(SteerWithdrawal.Taken, await moving);
            if (!abortBeforeAnswer)
                Interrupt();
            Dispatcher.UIThread.RunJobs();
            await host.DrainAsync();
            await rpc.SecondSendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(UnfinishedChatTurn.None, host.Chat.UnfinishedTurn);
            Assert.Empty(host.ViewModel.QueuedSends);
            Assert.Contains("actually, use tea", rpc.SentMessages[^1].GetProperty("prompt").GetString());
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AnAbortOfCopilotsOwnWhileASteerIsTakenBack_TakesTheUsualRecoveryRatherThanAStop()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            Loc.Load("en");
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "running" } });
            Dispatcher.UIThread.RunJobs();
            await host.SendCoreAsync("actually, use tea");
            var steer = Assert.Single(host.ViewModel.Messages);
            // Copilot hands the steer back from its queue without touching the turn...
            rpc.WithdrawReply = (Removed: true, Interrupted: false);
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rpc.WithdrawGate = answer.Task;
            var cancelling = host.ViewModel.WithdrawPendingSteerAsync(steer.Message, PendingSteerAction.Cancel);
            await rpc.WithdrawReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // ...while the turn fails on its own before that answer arrives.
            rpc.Emit(new AbortEvent { Data = new AbortData { Reason = new AbortReason("runtime_failure") } });
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData { Aborted = true } });
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData { Aborted = true } });
            Dispatcher.UIThread.RunJobs();
            answer.SetResult();
            Assert.Equal(SteerWithdrawal.Taken, await cancelling);
            Dispatcher.UIThread.RunJobs();

            Assert.DoesNotContain(steer.Message, host.Chat.Messages);
            // The failure takes the recovery any failure does, not a stop: it says what happened and offers Retry.
            Assert.Contains(host.Runtime.StatusText, new[] { Loc.Status_ConnectionLost, Loc.Status_CopilotStoppedResponding });
            Assert.Contains(host.ViewModel.TranscriptTurns.SelectMany(turn => turn.Items).OfType<ErrorMessageItem>(),
                error => error.ShowRetryButton);
        }, CancellationToken.None);
    }

    private static IEnumerable<UserMessageItem> UserBubbles(DeferredSendHost host)
        => host.ViewModel.TranscriptTurns.SelectMany(turn => turn.Items).OfType<UserMessageItem>();

    private sealed partial class DeferredSendHost : IDisposable
    {
        public DeferredSendHost(ChatViewModel viewModel, Chat chat)
        {
            ViewModel = viewModel;
            Chat = chat;
        }

        public ChatViewModel ViewModel { get; }

        public DataStore DataStore => GetField<DataStore>("_dataStore");

        public ChatEventHub ChatEvents => GetField<ChatEventHub>("_chatEvents");

        public MemoryAgentService MemoryAgent => GetField<MemoryAgentService>("_memoryAgentService");

        public Chat Chat { get; }

        public ChatRuntimeState Runtime => GetRuntimeStates()[Chat.Id];

        public ChatMessage QuestionMessage { get; private set; } = null!;

        public static DeferredSendHost Create(Chat? restoredChat = null, ChatStore? storage = null)
        {
            var chat = restoredChat ?? new Chat { Title = "deferred" };
            var viewModel = new ChatViewModel(CreateStore(chat, storage), TestCopilot.Shared)
            {
                CurrentChat = chat
            };
            return new DeferredSendHost(viewModel, chat);
        }

        public static DataStore CreateStore(Chat chat, ChatStore? storage = null)
        {
            var data = new AppData
            {
                Chats = [chat],
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false,
                    NotificationsEnabled = false
                }
            };
            return storage is null ? new DataStore(data) : new DataStore(data, storage);
        }

        /// <summary>Drives the main window's chat, which the phone's commands reach. The window owns its view model.</summary>
        public static DeferredSendHost ForMainWindow(MainViewModel main, Chat chat) => new(main.ChatVM, chat);

        public void QueuePrompt(string prompt, Guid? chatId = null, string? authorOverride = null)
            => Invoke("QueueBusySendPrompt", chatId ?? Chat.Id, prompt, null, authorOverride, null, ChatRunOptions.None, null, null, null, null);

        public void BeginEdit(ChatMessage message)
            => Invoke("BeginComposerEdit", message);

        public Task DrainAsync(Guid? chatId = null)
            => (Task)Invoke("DrainQueuedBusySendAsync", chatId ?? Chat.Id, false)!;

        public Task SendCoreAsync(string prompt, bool consumeComposerPrompt = false)
            => (Task)Invoke("SendMessageCore", prompt, consumeComposerPrompt, null, false, null)!;

        public Task RetryAfterConnectionLossAsync()
            => (Task)Invoke("RetryAfterConnectionLossAsync")!;

        public AIFunction BuildQuestionTool()
            => (AIFunction)Invoke("BuildAskQuestionTool", Chat.Id)!;

        public Task<object?> AskQuestionAsync(string question, CancellationToken cancellationToken = default)
            => BuildQuestionTool().InvokeAsync(new AIFunctionArguments
            {
                ["question"] = question,
                ["options"] = new[] { "Yes", "No" },
                ["allowFreeText"] = true,
                ["allowMultiSelect"] = false
            }, cancellationToken).AsTask();

        public QuestionItem QuestionCard(string questionId)
            => ViewModel.TranscriptTurns.SelectMany(turn => turn.Items)
                .OfType<QuestionItem>().Single(question => question.QuestionId == questionId);

        public MessageOptions BuildQueuedSendOptions(ChatMessage message)
        {
            var attachments = (IEnumerable<Attachment>)Invoke("ResolveSendAttachments", message)!;
            var options = new MessageOptions { Prompt = message.Content };
            ChatViewModel.ApplyMessageAttachments(options, attachments);
            return options;
        }

        /// <summary>Puts the chat in the exact state from the bug report: the assistant turn has ended
        /// but background work is still in flight, so the chat still shows as running with a Stop
        /// button while having no steerable live turn.</summary>
        public void MarkTurnEndedWithBackgroundWorkPending()
        {
            var runtime = (ChatRuntimeState)Invoke("GetOrCreateRuntimeState", Chat.Id)!;
            runtime.HasPendingBackgroundWork = true;
            var method = typeof(ChatViewModel)
                .GetMethod("MarkRuntimeWaitingForSessionIdle", BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("MarkRuntimeWaitingForSessionIdle was not found.");
            method.Invoke(null, [runtime]);
        }

        public bool IsChatRuntimeActive()
            => (bool)Invoke("IsChatRuntimeActive", Chat.Id)!;

        public void FailQueued()
            => Invoke("FailQueuedBusySends", Chat.Id);

        /// <summary>Reproduces what a chat switch does: every transcript view model is discarded and
        /// rebuilt from the chat's messages.</summary>
        public void RebuildTranscript()
        {
            ViewModel.Messages.Clear();
            foreach (var message in Chat.Messages)
                ViewModel.Messages.Add(new ChatMessageViewModel(message));
        }

        public Task StopAndSendAsync()
            => (Task)Invoke("StopAndSendMessage")!;

        public Task<string?> StopGenerationAsync()
            => (Task<string?>)Invoke("StopGenerationInternal", Chat, true, null)!;

        public bool CanStartTurnOnReadySession()
            => ViewModel.CanStartTurnOnReadySession(Chat);

        public bool ReleasePreviousTurnCancellation()
            => (bool)Invoke("ReleasePreviousTurnCancellation", Chat.Id)!;

        public void SetTurnCancellation(CancellationTokenSource cancellation)
            => GetField<Dictionary<Guid, CancellationTokenSource>>("_ctsSources")[Chat.Id] = cancellation;

        public void QueueSessionRefresh(bool sameSession)
            => GetField<HashSet<Guid>>(sameSession ? "_pendingSessionReconfigurations" : "_pendingSessionInvalidations")
                .Add(Chat.Id);

        public bool HasConfigurationConflict()
            => (bool)Invoke("HasActiveSessionConfigurationConflict", Chat, null)!;

        public bool ConsumeSessionRefresh()
            => ViewModel.ConsumePendingSessionInvalidation(Chat);

        public IAgentSession? SessionPendingResume()
            => GetField<Dictionary<Guid, IAgentSession>>("_sessionsPendingResume").GetValueOrDefault(Chat.Id);

        public IAgentSession? CachedSession => ViewModel.CachedSession(Chat.Id);

        public Task<bool> TryStopManualCompactionAsync()
            => (Task<bool>)Invoke("TryStopManualContextCompactionAsync", Chat)!;

        public bool ManualCompactionCancellationRequested
            => GetField<CancellationTokenSource>("_contextCompactionCts").IsCancellationRequested;

        public void MarkManualCompactionActive()
        {
            var runtime = (ChatRuntimeState)Invoke("GetOrCreateRuntimeState", Chat.Id)!;
            ChatViewModel.MarkRuntimeCompacting(runtime);
            Invoke("ApplyDisplayedRuntimeState", runtime);

            SetField("_contextCompactionChatId", (Guid?)Chat.Id);
            SetField("_contextCompactionCts", new CancellationTokenSource());
            SetField(
                "_contextCompactionCompletion",
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            ViewModel.IsContextOperationRunning = true;
            ViewModel.IsContextCompacting = true;
        }

        public void MarkAutomaticCompactionActive()
        {
            var runtime = (ChatRuntimeState)Invoke("GetOrCreateRuntimeState", Chat.Id)!;
            runtime.TurnInProgress = true;
            ChatViewModel.MarkRuntimeCompacting(runtime);
            Invoke("ApplyDisplayedRuntimeState", runtime);

            SetField("_contextCompactionChatId", (Guid?)Chat.Id);
            ViewModel.IsContextCompacting = true;
        }

        public void ConfirmManualCompactionEnded(Action? beforeCompletion = null)
        {
            Invoke("CompleteContextCompactionLifecycle", Chat, Runtime, true);
            beforeCompletion?.Invoke();
            Invoke("CompleteManualContextCompactionTracking", Chat.Id);
        }

        public void CleanupSession()
            => ViewModel.CleanupSession(Chat.Id);

        /// <summary>Puts an assistant message mid-stream: it lives only in <c>_inProgressMessages</c>,
        /// exactly as it does between the first delta and the turn finalizing.</summary>
        public ChatMessage BeginStreamingAssistantMessage(string content)
        {
            var message = new ChatMessage { Role = "assistant", Content = content, IsStreaming = true };
            GetInProgressMessages()[Chat.Id] = message;
            return message;
        }

        /// <summary>Mirrors what the abort's turn finalization does, via the real production helper.</summary>
        public void FinalizeStreamingAssistantMessage()
        {
            var inProgress = GetInProgressMessages();
            if (!inProgress.Remove(Chat.Id, out var message))
                return;

            var finalize = typeof(ChatViewModel)
                .GetMethod("FinalizeTerminalAssistantMessage", BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("FinalizeTerminalAssistantMessage was not found.");
            finalize.Invoke(null, [Chat, message]);
        }

        private Dictionary<Guid, ChatMessage> GetInProgressMessages()
            => (Dictionary<Guid, ChatMessage>)typeof(ChatViewModel)
                .GetField("_inProgressMessages", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(ViewModel)!;

        public Task TryFlushAsSteer()
            => (Task)Invoke("FlushQueuedBusySendsAsSteerAsync", Chat.Id)!;

        public void PrepareFreshTurn()
            => Invoke("PreparePendingTurnTracking", Chat, 1, 0);

        public Task RecoverStepAsync(RecoveredAssistantMessage message)
            => (Task)Invoke("ApplyRecoveredTurnStateAsync", Chat, new PendingTurnRecoveryAnalysis
            {
                UserMessageObserved = true,
                AssistantTurnEnded = true,
                AssistantMessages = [message]
            }, 0, false, null)!;

        public Task WaitForRecoveredTurnAsync(int userCount, int previousAssistantCount)
            => (Task)Invoke("WaitForRecoveredTurnAsync", CachedSession, Chat, userCount, previousAssistantCount, CancellationToken.None, null)!;

        public void TrackBackgroundShell(string toolCallId)
            => Invoke("TrackBackgroundShell", toolCallId);

        public TerminalPreviewItem TerminalCard(string toolCallId)
        {
            var builder = GetField<object>("_transcriptBuilder");
            var cards = (Dictionary<string, TerminalPreviewItem>)builder.GetType()
                .GetField("_terminalPreviewsByToolCallId", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(builder)!;
            return cards[toolCallId];
        }

        public Task SendNowAsync(ChatMessageViewModel message)
            => (Task)Invoke("SendSteeredNowAsync", message)!;

        public Task SendQueuedNowAfterTurnStartAsync()
            => (Task)Invoke("SendQueuedNowAfterTurnStartAsync", Chat.Id)!;

        public TaskCompletionSource<ChatViewModel.PendingQuestionAnswer> TrackPendingQuestion(string questionId = "q-send-now")
        {
            QuestionMessage = new ChatMessage
            {
                Role = "tool",
                ToolName = "ask_question",
                ToolStatus = "InProgress",
                QuestionId = questionId
            };
            Chat.Messages.Add(QuestionMessage);

            var completion = new TaskCompletionSource<ChatViewModel.PendingQuestionAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
            Invoke("TrackPendingQuestion", Chat.Id, questionId, completion);
            return completion;
        }

        /// <summary>Adds a user message to the chat and its transcript view model, in a steer state.</summary>
        public ChatMessageViewModel AddTranscriptMessage(string content, MessageSteerState steerState)
        {
            var message = new ChatMessage { Role = "user", Content = content };
            Chat.Messages.Add(message);
            var viewModel = new ChatMessageViewModel(message) { SteerState = steerState };
            ViewModel.Messages.Add(viewModel);
            return viewModel;
        }

        public void ReleaseInactiveChat()
            => Invoke("ReleaseInactiveChatState", Chat, false, -1);

        public void ReleaseSessionResources()
            => Invoke("ReleaseSessionResources", Chat.Id, false);

        public void ApplyUnexpectedAbort()
            => Invoke("ApplyUnexpectedAbortState", Chat, "Connection to Copilot was lost.", true);

        public void MarkRuntimeBusy(bool turnInProgress = true)
        {
            var runtime = (ChatRuntimeState)Invoke("GetOrCreateRuntimeState", Chat.Id)!;
            runtime.IsBusy = true;
            runtime.TurnInProgress = turnInProgress;
        }

        public void MarkWorktreeCreationPending()
            => GetField<HashSet<Guid>>("_pendingWorktreeCreations").Add(Chat.Id);

        public void AttachSession(AbortRpc rpc, bool subscribe = false)
        {
            Chat.CopilotSessionId = rpc.Session.SessionId;
            TestCopilot.CacheSession(ViewModel, Chat.Id, rpc.Agent, displayed: true);
            if (subscribe)
                Invoke("SubscribeToSession", rpc.Agent, Chat, Environment.CurrentDirectory, null);
        }

        /// <summary>What setting up another chat's session does to the displayed session pointer until it ends.</summary>
        public void PointDisplayedSessionAt(AbortRpc rpc) => SetField("_activeSession", rpc.Agent);

        public void RestoreDisplayedSession() => Invoke("RestoreDisplayedSessionFromCache");

        /// <summary>Stops the displayed chat's activity polls once none is in flight, so the task list is read only
        /// when a test asks.</summary>
        public async Task StopActivityPollsAsync()
        {
            await WaitUntilAsync(() => !GetField<bool>("_backgroundShellPollInFlight"));
            Invoke("StopBackgroundShellMonitor");
        }

        public void RegisterPendingSteer(ChatMessageViewModel message)
            => Invoke("RegisterPendingSteer", Chat.Id, message);

        public void ConfirmPendingSteer(string? sessionMessageId)
            => Invoke("ConfirmPendingSteer", Chat.Id, sessionMessageId);

        public void FinishTurnBeforeSteerSubmission()
        {
            Invoke("ResolvePendingSteersAsDelivered", Chat.Id);
            MarkRuntimeTerminal();
        }

        public void RecordCatalogState()
        {
            Runtime.ProviderSettingsVersion = GetField<long>("_providerSettingsVersion");
            Runtime.SessionDisableGitHubCapi = DataStore.Data.Settings.UseBYOKOnly;
        }

        public bool IsSessionReadyForUse()
            => ViewModel.IsCachedSessionReadyForUse(Chat.Id);

        public void MarkRuntimeTerminal()
            => typeof(ChatViewModel)
                .GetMethod("MarkRuntimeTerminal", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [Runtime, "Stopped"]);

        public void ApplyDisplayedRuntimeState()
            => Invoke("ApplyDisplayedRuntimeState", Runtime);

        public IReadOnlyList<string> QueuedPrompts(Guid? chatId = null)
        {
            var queue = GetQueue();
            var key = chatId ?? Chat.Id;
            return queue.Contains(key)
                ? ((IEnumerable<ChatMessage>)queue[key]!).Select(message => message.Content).ToList()
                : [];
        }

        public string? Draft(Guid chatId)
            => GetField<Dictionary<Guid, string>>("_chatDrafts").GetValueOrDefault(chatId);

        public void Dispose() => ViewModel.Dispose();

        private System.Collections.IDictionary GetQueue()
            => GetField<System.Collections.IDictionary>("_queuedBusySendPrompts");

        private Dictionary<Guid, ChatRuntimeState> GetRuntimeStates()
            => GetField<Dictionary<Guid, ChatRuntimeState>>("_runtimeStates");

        private T GetField<T>(string name)
            => (T)(typeof(ChatViewModel)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(ViewModel)
                ?? throw new InvalidOperationException($"Field {name} was not found."));

        private void SetField(string name, object? value)
        {
            var field = typeof(ChatViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"Field {name} was not found.");
            field.SetValue(ViewModel, value);
        }

        private object? Invoke(string name, params object?[] args)
        {
            var method = typeof(ChatViewModel)
                .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"Method {name} was not found.");
            return method.Invoke(ViewModel, args);
        }
    }

    private sealed partial class AbortRpc : IDisposable
    {
        private readonly JsonRpc _rpc;
        private readonly IDisposable _sdkRpc;

        public AbortRpc(CopilotClient? client = null, string? sessionId = null)
        {
            // This scripted session has no accounts, even after a loopback test discovered several on this PC.
            TestCopilot.SimulatedConnection.ResetAccountCatalog();
            var requests = new Pipe();
            var responses = new Pipe();
            _rpc = new JsonRpc(new HeaderDelimitedMessageHandler(
                responses.Writer.AsStream(), requests.Reader.AsStream(), new JsonMessageFormatter()));
            _rpc.AddLocalRpcTarget(this);
            _rpc.StartListening();

            var rpcType = typeof(CopilotSession).Assembly.GetType("Microsoft.Copilot.JsonRpc", throwOnError: true)!;
            _sdkRpc = (IDisposable)Activator.CreateInstance(
                rpcType,
                requests.Writer.AsStream(),
                responses.Reader.AsStream(),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    TypeInfoResolver = new DefaultJsonTypeInfoResolver()
                },
                NullLogger.Instance)!;
            rpcType.GetMethod("StartListening")!.Invoke(_sdkRpc, null);
            Session = (CopilotSession)Activator.CreateInstance(
                typeof(CopilotSession),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                args: [sessionId ?? Guid.NewGuid().ToString(), _sdkRpc, NullLogger.Instance, client, null],
                culture: null)!;
            GC.SuppressFinalize(Session);
        }

        public CopilotSession Session { get; }
        private IAgentSession? _agent;
        public IAgentSession Agent => _agent ??= TestCopilot.Shared.AttachSession(Session);
        public AbortResult Result { get; init; } = new() { Success = true };
        public TaskCompletionSource<AbortResult>? AbortReply { get; init; }
        public TaskCompletionSource AbortReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int AbortCount { get; private set; }
        public int SendCount { get; private set; }
        public List<JsonElement> SentMessages { get; } = [];
        public int EmptyBatchCount { get; private set; }
        public int BatchMessageCount { get; private set; }
        public Task? ContinuationReply { get; init; }
        public TaskCompletionSource ContinuationReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool DrainPaused { get; private set; }
        public TaskCompletionSource SendReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondSendReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? FirstSendReply { get; init; }
        public int DestroyCount { get; private set; }
        public string? LastSendMode { get; private set; }
        public string? FleetPrompt { get; private set; }
        public string? ResearchInput { get; private set; }
        public Task? RunPreparation { get; init; }
        public TaskCompletionSource RunPreparationReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HashSet<string> RunningShells { get; } = [];
        public List<string> CancelledShells { get; } = [];
        public List<string> Operations { get; } = [];
        public bool RejectTaskCancellation { get; init; }
        public bool ReportsDetachedShells { get; init; }
        public TaskCompletionSource<object>? TaskListReply { get; init; }
        public TaskCompletionSource TaskListReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _taskListCount;
        public int TaskListCount => Volatile.Read(ref _taskListCount);
        private volatile bool _failTaskLists;
        private int _failedTaskLists;
        /// <summary>While set, every read of the task list fails, as a passing fault in Copilot would.</summary>
        public bool FailTaskLists { get => _failTaskLists; set => _failTaskLists = value; }
        public int FailedTaskLists => Volatile.Read(ref _failedTaskLists);
        private TaskCompletionSource? _heldTaskListAnswer;

        /// <summary>The next read of the task list takes the list when it arrives but answers only once the returned
        /// source completes, as a read Copilot is slow to answer does.</summary>
        public TaskCompletionSource HoldNextTaskList()
        {
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _heldTaskListAnswer, answer);
            return answer;
        }
        public TaskCompletionSource<object>? TaskProgressReply { get; init; }
        public TaskCompletionSource TaskProgressReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<object>? EventsReply { get; init; }
        /// <summary>Released once for every read of the session's events.</summary>
        public SemaphoreSlim EventsRequests { get; } = new(0);

        public TaskCompletionSource CapiDisabled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public double? ReportedCopilotNanoAiu { get; set; }

        [JsonRpcMethod("session.options.update", UseSingleObjectParameterDeserialization = true)]
        public object UpdateOptions(Newtonsoft.Json.Linq.JObject request)
        {
            if ((bool?)request.SelectToken("github.capi.enabled") == false)
                CapiDisabled.TrySetResult();
            if (request.SelectToken("tools.programmaticToolCalling.enabled") is { } enabled)
                Operations.Add($"programmatic:{(bool)enabled}");
            return new { success = true };
        }

        [JsonRpcMethod("session.plan.readSqlTodosWithDependencies", UseSingleObjectParameterDeserialization = true)]
        public object ReadTodos(object request) => new
        {
            rows = new[] { new { id = "race", title = "Fix the race", status = "in_progress" } }, dependencies = Array.Empty<object>()
        };

        [JsonRpcMethod("session.usage.getMetrics", UseSingleObjectParameterDeserialization = true)]
        public object GetUsageMetrics(object request) => new
        {
            modelMetrics = new { },
            providerModelMetrics = ReportedCopilotNanoAiu is { } amount
                ? new[] { new
                {
                    modelId = "gpt-5.4",
                    provider = new { id = "github", label = "GitHub Copilot", kind = "copilot" },
                    metrics = new
                    {
                        totalNanoAiu = amount, aiCreditsStatus = "complete",
                        requests = new { count = 1, cost = 0 },
                        usage = new { inputTokens = 10, outputTokens = 1, cacheReadTokens = 0, cacheWriteTokens = 0 }
                    }
                } } : null,
            lastCallInputTokens = 0,
            lastCallOutputTokens = 0,
            sessionStartTime = DateTimeOffset.UnixEpoch,
            totalApiDurationMs = 0,
            totalPremiumRequestCost = 0,
            totalUserRequests = 0,
            codeChanges = new { filesModified = Array.Empty<string>(), filesModifiedCount = 0, linesAdded = 0, linesRemoved = 0 }
        };

        [JsonRpcMethod("session.abort", UseSingleObjectParameterDeserialization = true)]
        public async Task<AbortResult> Abort(object request)
        {
            AbortCount++;
            AbortReceived.TrySetResult();
            return AbortReply is null ? Result : await AbortReply.Task;
        }

        [JsonRpcMethod("session.detach", UseSingleObjectParameterDeserialization = true)]
        public object Destroy(object request)
        {
            DestroyCount++;
            return new { };
        }

        [JsonRpcMethod("session.getMessages", UseSingleObjectParameterDeserialization = true)]
        public async Task<object> GetEvents(object request)
        {
            EventsRequests.Release();
            if (EventsSource is { } source)
                return source();
            return EventsReply is null ? new { events = Array.Empty<object>() } : await EventsReply.Task;
        }

        /// <summary>The mode of every history rewind asked of the session, in order.</summary>
        public List<string> RewindModes { get; } = [];

        /// <summary>The event every history rewind went back to before, in order.</summary>
        public List<string> RewindEventIds { get; } = [];

        [JsonRpcMethod("session.history.rewind", UseSingleObjectParameterDeserialization = true)]
        public async Task<object> Rewind(Dictionary<string, object> request)
        {
            RewindModes.Add(Assert.IsType<string>(request["mode"]));
            RewindEventIds.Add(Assert.IsType<string>(request["eventId"]));
            if (Interlocked.Exchange(ref _heldRewind, null) is { } held)
            {
                RewindReceived.TrySetResult();
                await held.Task;
            }
            if (Interlocked.Exchange(ref _lostRewindAnswer, null) is { } lose)
                lose();
            return new { outcome = "success", restoredFiles = new[] { "notes.md" }, skippedFiles = Array.Empty<object>() };
        }

        [JsonRpcMethod("session.tasks.list", UseSingleObjectParameterDeserialization = true)]
        public async Task<object> ListTasks(object request)
        {
            Interlocked.Increment(ref _taskListCount);
            TaskListReceived.TrySetResult();
            if (FailTaskLists)
            {
                Interlocked.Increment(ref _failedTaskLists);
                throw new InvalidOperationException("Copilot couldn't list the session's tasks.");
            }
            if (Interlocked.Exchange(ref _heldTaskListAnswer, null) is { } answer)
            {
                var list = BuildTaskList();
                await answer.Task;
                return list;
            }
            return TaskListReply is null ? BuildTaskList() : await TaskListReply.Task;
        }

        public object BuildTaskList() => new
        {
            tasks = RunningShells.Select(id => new
            {
                type = "shell",
                id,
                status = "running",
                attachmentMode = ReportsDetachedShells ? "detached" : "attached",
                pid = ReportsDetachedShells ? 1234.0 : (double?)null,
                executionMode = "background",
                command = "Start-Sleep -Seconds 300",
                description = "Debug process",
                startedAt = DateTimeOffset.UtcNow
            }).ToArray()
        };

        [JsonRpcMethod("session.tasks.cancel", UseSingleObjectParameterDeserialization = true)]
        public TasksCancelResult CancelTask(Dictionary<string, object> request)
        {
            var id = Assert.IsType<string>(request["id"]);
            if (RejectTaskCancellation || !RunningShells.Remove(id))
                return new TasksCancelResult { Cancelled = false };
            CancelledShells.Add(id);
            Operations.Add($"cancel:{id}");
            return new TasksCancelResult { Cancelled = true };
        }

        /// <summary>Newest output per running shell, as the Tasks API's progress read reports it.</summary>
        public Dictionary<string, string> ShellOutputs { get; } = [];

        [JsonRpcMethod("session.tasks.getProgress", UseSingleObjectParameterDeserialization = true)]
        public async Task<object> GetTaskProgress(Dictionary<string, object> request)
        {
            if (TaskProgressReply is { } reply)
            {
                TaskProgressReceived.TrySetResult();
                return await reply.Task;
            }

            var id = Assert.IsType<string>(request["id"]);
            return ShellOutputs.TryGetValue(id, out var output)
                ? new { progress = new { type = "shell", recentOutput = output } }
                : new { progress = (object?)null };
        }

        [JsonRpcMethod("session.send", UseSingleObjectParameterDeserialization = true)]
        public async Task<SendResult> Send(Dictionary<string, object> request)
        {
            Operations.Add("send");
            SendCount++;
            ModelAtSend = LiveModel;
            SentMessages.Add(JsonSerializer.Deserialize<JsonElement>(
                Newtonsoft.Json.JsonConvert.SerializeObject(request)));
            LastSendMode = request.GetValueOrDefault("mode") is { } mode ? Assert.IsType<string>(mode) : null;
            SendReceived.TrySetResult();
            if (Interlocked.Exchange(ref _nextSendFailure, null) is { } failure)
            {
                if (Interlocked.Exchange(ref _sendFailureGate, null) is { } gate)
                    await gate;
                throw new InvalidOperationException(failure);
            }
            if (SendCount == 1 && FirstSendReply is { } reply)
                await reply;
            if (SendCount == 2)
                SecondSendReceived.TrySetResult();
            var messageId = Guid.NewGuid().ToString();
            SentMessageIds.Add(messageId);
            return new SendResult { MessageId = messageId };
        }

        /// <summary>The id the session gave each message sent, in order.</summary>
        public List<string> SentMessageIds { get; } = [];

        /// <summary>
        /// Every request to take a message back. <see cref="WithdrawReply"/> is the session's answer, given once
        /// <see cref="WithdrawGate"/> (when set) completes.
        /// </summary>
        public List<JsonElement> Withdrawals { get; } = [];
        public (bool Removed, bool Interrupted) WithdrawReply { get; set; } = (true, false);
        public Task? WithdrawGate { get; set; }
        public TaskCompletionSource WithdrawReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        [JsonRpcMethod("session.queue.withdrawMessage", UseSingleObjectParameterDeserialization = true)]
        public async Task<object> WithdrawMessage(Dictionary<string, object> request)
        {
            Withdrawals.Add(JsonSerializer.Deserialize<JsonElement>(
                Newtonsoft.Json.JsonConvert.SerializeObject(request)));
            WithdrawReceived.TrySetResult();
            if (WithdrawGate is { } gate)
                await gate;
            return new { removed = WithdrawReply.Removed, interrupted = WithdrawReply.Interrupted };
        }

        [JsonRpcMethod("session.mode.set", UseSingleObjectParameterDeserialization = true)]
        public async Task<object> SetMode(Dictionary<string, object> request)
        {
            Operations.Add($"mode:{request["mode"]}");
            await WaitForRunPreparationAsync();
            return new { modeApplied = true };
        }

        [JsonRpcMethod("session.fleet.start", UseSingleObjectParameterDeserialization = true)]
        public object StartFleet(Dictionary<string, object> request)
        {
            Operations.Add("fleet");
            FleetPrompt = Assert.IsType<string>(request["prompt"]);
            return new { started = true };
        }

        [JsonRpcMethod("session.commands.invoke", UseSingleObjectParameterDeserialization = true)]
        public async Task<object> InvokeCommand(Dictionary<string, object> request)
        {
            if (SkillCommand is { } skill && Equals(request["name"], skill))
            {
                InvokedSkills.Add(skill);
                return new { kind = "agent-prompt", prompt = "Skill directive: " + skill, displayPrompt = skill };
            }
            Assert.Equal("research", request["name"]);
            ResearchInput = Assert.IsType<string>(request["input"]);
            await WaitForRunPreparationAsync();
            return new { kind = "agent-prompt", prompt = "Native research directive: " + ResearchInput, displayPrompt = ResearchInput };
        }

        private Task WaitForRunPreparationAsync()
        {
            RunPreparationReceived.TrySetResult();
            return RunPreparation ?? Task.CompletedTask;
        }

        [JsonRpcMethod("session.sendMessages", UseSingleObjectParameterDeserialization = true)]
        public async Task<SendMessagesResult> SendMessages(Dictionary<string, object> request)
        {
            EmptyBatchCount++;
            BatchMessageCount += JsonSerializer.SerializeToElement(request["messages"]).GetArrayLength();
            if (ContinuationReply is { } reply)
            {
                ContinuationReceived.TrySetResult();
                await reply;
            }
            return new SendMessagesResult { MessageIds = [] };
        }

        [JsonRpcMethod("session.queue.setDrainPaused", UseSingleObjectParameterDeserialization = true)]
        public object SetDrainPaused(Dictionary<string, object> request)
        {
            DrainPaused = JsonSerializer.SerializeToElement(request["paused"]).GetBoolean();
            return new { };
        }

        public List<JsonElement> SamplingDecisions { get; } = [];
        public TaskCompletionSource SamplingDecided { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        [JsonRpcMethod("session.ui.handlePendingSampling", UseSingleObjectParameterDeserialization = true)]
        public object HandlePendingSampling(Dictionary<string, object> request)
        {
            SamplingDecisions.Add(JsonSerializer.Deserialize<JsonElement>(
                Newtonsoft.Json.JsonConvert.SerializeObject(request)));
            SamplingDecided.TrySetResult();
            return new { success = true };
        }

        public void RegisterTool(AIFunction tool)
            => typeof(CopilotSession).GetMethod("RegisterTools", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Session, [new AIFunctionDeclaration[] { tool }]);

        public Task BroadcastAsync(SessionEvent evt)
        {
            Emit(evt);
            return (Task)typeof(CopilotSession)
                .GetMethod("HandleBroadcastEventAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Session, [evt])!;
        }

        public void Emit(SessionEvent evt)
        {
            var subscriptions = (System.Collections.IEnumerable)typeof(CopilotSession)
                .GetField("_eventHandlers", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Session)!;
            foreach (var subscription in subscriptions)
            {
                // Each subscription's own Invoke applies the SDK's event-type and root-agent filtering.
                var invoke = (Action<SessionEvent>)Delegate.CreateDelegate(
                    typeof(Action<SessionEvent>),
                    subscription,
                    subscription.GetType().GetMethod("Invoke", BindingFlags.Instance | BindingFlags.Public)!);
                invoke(evt);
            }
        }

        public void Disconnect() => _rpc.Dispose();

        public void Dispose()
        {
            _sdkRpc.Dispose();
            _rpc.Dispose();
        }
    }
}

#pragma warning restore GHCP001
