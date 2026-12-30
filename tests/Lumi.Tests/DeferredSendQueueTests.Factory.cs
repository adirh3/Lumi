using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Lumi.Features.Factory;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.Services.Storage;
using Lumi.UI;
using Lumi.ViewModels;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;
using Xunit;

using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.Tests;

/// <summary>What a Factory's team writes to each other, on a scripted session: when it is sent, and what the user sees and hears of it.</summary>
public sealed partial class DeferredSendQueueTests
{
    private static readonly TimeSpan FactoryTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task FactoryCommand_TheBusyComposerKeepsAnUnsupportedDraftWithoutStoppingOrQueueing()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var agent = new AgentRuntime("local", "Local", new AcpAgentTests.Recorder(new AgentCapabilities()));
            var chat = new Chat { AgentRuntimeId = agent.Id, LastModelUsed = agent.Selection() };
            var store = DeferredSendHost.CreateStore(chat);
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry, static (vm, chat) => vm.LoadChatAsync(chat),
                agentRuntimes: new AgentRuntimeRegistry(TestCopilot.Shared, agent));
            var vm = await sessions.AcquireChatAsync(chat);
            var host = new DeferredSendHost(vm, chat);
            host.MarkRuntimeBusy();
            host.ApplyDisplayedRuntimeState();
            const string draft = "/factory Organize the photos";
            vm.PromptText = draft;
            await vm.QueueMessageCommand.ExecuteAsync(null);
            Assert.Equal(draft, vm.PromptText);
            Assert.Empty(chat.WaitingSends);
            await vm.StopAndSendMessageCommand.ExecuteAsync(null);
            Assert.Equal(draft, vm.PromptText);
            Assert.True(vm.IsBusy);
            Assert.Empty(host.QueuedPrompts());
            Assert.Empty(chat.Messages);
            sessions.Release(vm);
        }, CancellationToken.None);
    }

    [Fact]
    public Task FactoryUpdate_WaitsForTheReply_AndShowsOnlyAsItsRow() => WithFactoryAsync(["Matching"], async team =>
    {
        var lead = team.Lead;
        lead.BeginTurn();
        lead.Host.ViewModel.PromptText = "My unsent draft";

        Assert.Contains("Queued", await team.TellManagerAsync("Matching", "Found 12 copies"));

        Assert.Empty(lead.Host.ViewModel.QueuedSends);
        Assert.Empty(lead.Host.ViewModel.GetWaitingSends(lead.Chat.Id));
        Assert.Single(lead.Chat.WaitingSends);

        lead.Answer("Happy to help.");
        await lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
        Dispatcher.UIThread.RunJobs();

        var prompt = Assert.Single(lead.Rpc.SentMessages).GetProperty("prompt").GetString()!;
        Assert.Contains($"[From the worker \"Matching\" ({team["Matching"].Id}), not the user]\nFound 12 copies", prompt);
        Assert.Equal("My unsent draft", lead.Host.ViewModel.PromptText);
        var row = Assert.Single(lead.Items<ChatActivityItem>());
        Assert.True(row.IsReading);
        Assert.Equal("Reading what Matching found", row.Label);
        Assert.DoesNotContain(lead.Items<TranscriptItem>(), item => item is UserMessageItem or TypingIndicatorItem);

        lead.Answer("NO_REPLY");

        row = Assert.Single(lead.Items<ChatActivityItem>());
        Assert.False(row.IsReading);
        Assert.Equal("1 worker update", row.Label);
        Assert.Equal(["Happy to help."], lead.Items<AssistantMessageItem>().Select(item => item.Content));
        Assert.Equal(["Happy to help."], lead.Replies);
    });

    [Fact]
    public Task FactoryUpdate_WithNewsForTheUser_IsAnAnswerTheyHearAboutOnce_EvenWhileMoreUpdatesWait() => WithFactoryAsync(["Matching", "Safety"], async team =>
    {
        var lead = team.Lead;
        lead.Host.ViewModel.SelectedModel = "gpt-6-luna";
        lead.BeginTurn();
        await team.TellManagerAsync("Matching", "198 of 200 found");
        lead.Answer("On it.");
        await lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
        lead.Replies.Clear();
        lead.Chat.HasUnreadMessages = false;
        await team.TellManagerAsync("Safety", "Checked the backups");

        lead.Answer("Finding photos works.");
        await lead.Rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(["Finding photos works."], lead.Replies);
        Assert.True(lead.Chat.HasUnreadMessages);
        Assert.Equal(["1 worker update", "Reading what Safety found"], lead.Items<ChatActivityItem>().Select(row => row.Label));

        lead.Answer("NO_REPLY");

        Assert.Equal(["Finding photos works."], lead.Replies);
        Assert.Equal(["On it.", "Finding photos works."], lead.Items<AssistantMessageItem>().Select(item => item.Content));

        await team.TellManagerAsync("Matching", "200 of 200 found");
        await WaitUntilAsync(() => lead.Rpc.SendCount == 3);
        lead.Answer("Every photo is found now.");

        // Its model shows with the answer, not on a line of its own below it.
        Assert.NotEmpty(lead.Items<TurnModelItem>());
        Assert.DoesNotContain(lead.Host.ViewModel.TranscriptTurns, turn => turn.Items.All(static item => item is TurnModelItem));
    });

    [Fact]
    public Task FactoryUpdate_OnlyAVisibleAnswerReplacesAnUnreadForm() => WithFactoryAsync(["Matching"], async team =>
    {
        var lead = team.Lead;
        var chat = lead.Chat;
        var store = lead.Host.DataStore;
        RemoteChatStatus Phone() => RemoteProjector.BuildStatus(store, lead.Host.ViewModel, chat);
        const string form = """
            ```form
            {"id":"photos","title":"Photo folder","fields":[{"id":"path","label":"Which folder?"}]}
            ```
            """;
        lead.BeginTurn();
        lead.Answer(form);
        Assert.Equal(ChatListState.ReplyNeedsInput, chat.ListState);
        Assert.True(Phone().ReplyAwaitsInput);

        await team.TellManagerAsync("Matching", "Still checking");
        await lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
        lead.Answer("NO_REPLY");

        Assert.Equal(form, (await store.ReadLatestChatReplyAsync(chat))?.Content);
        Assert.Equal(ChatListState.ReplyNeedsInput, chat.ListState);
        Assert.True(Phone().ReplyAwaitsInput);
        Assert.Equal([form], lead.Replies);

        await team.TellManagerAsync("Matching", "Found the folder");
        await lead.Rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
        lead.Answer("I found the folder.");
        Assert.Equal(ChatListState.Unread, chat.ListState);
        Assert.False(Phone().ReplyAwaitsInput);
    });

    [Fact]
    public Task FactoryUpdate_ThatAsksTheUser_ShowsTheQuestionAtOnce() => WithFactoryAsync(["Matching"], async team =>
    {
        var lead = team.Lead;
        lead.BeginTurn();
        await team.TellManagerAsync("Matching", "I need a RAW photo");
        lead.Answer("On it.");
        await lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);

        lead.StartAnswering("question");
        lead.Rpc.Emit(new ToolExecutionStartEvent { Data = new ToolExecutionStartData { ToolCallId = "ask", ToolName = "ask_question" } });
        Dispatcher.UIThread.RunJobs();
        using var stop = new CancellationTokenSource();
        var tool = lead.Host.BuildQuestionTool();
        Assert.Equal(["question", "options"], tool.JsonSchema.GetProperty("required").EnumerateArray().Select(field => field.GetString()));
        var question = tool.InvokeAsync(new AIFunctionArguments
        {
            ["question"] = "Can you send me a RAW photo?", ["options"] = new[] { "Yes", "No" }
        }, stop.Token).AsTask();
        await WaitUntilAsync(() => lead.Items<QuestionItem>().Any());

        Assert.False(question.IsCompleted);
        var card = Assert.Single(lead.Items<QuestionItem>());
        Assert.Equal("Can you send me a RAW photo?", card.Question);
        Assert.True(card.AllowFreeText);
        Assert.False(card.AllowMultiSelect);
        Assert.Equal("1 worker update", Assert.Single(lead.Items<ChatActivityItem>()).Label);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => question);
    });

    [Fact]
    public Task FactoryUpdate_TheUserWritesInto_BecomesTheirExchange() => WithFactoryAsync(["Matching"], async team =>
    {
        var lead = team.Lead;
        lead.BeginTurn();
        await team.TellManagerAsync("Matching", "Found 12 copies");
        lead.Answer("On it.");
        await lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
        lead.StartAnswering("update");
        Dispatcher.UIThread.RunJobs();

        lead.Host.ViewModel.PromptText = "How many are left?";
        await lead.Host.ViewModel.SendMessageCommand.ExecuteAsync(null);
        await lead.Rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
        // Once Lumi reads it, it is answering the user.
        lead.StartAnswering("reply");
        await WaitUntilAsync(() => lead.Items<TypingIndicatorItem>().Any());
        lead.Answer("Three are left.");

        Assert.Equal("1 worker update", Assert.Single(lead.Items<ChatActivityItem>()).Label);
        Assert.Equal(["How many are left?"], lead.Items<UserMessageItem>().Select(item => item.Content));
        Assert.Equal(["On it.", "Three are left."], lead.Items<AssistantMessageItem>().Select(item => item.Content));
    });

    [Theory]
    [InlineData(PendingSteerAction.Cancel, "NO_REPLY")]
    [InlineData(PendingSteerAction.Cancel, "Matching found 12 copies.")]
    [InlineData(PendingSteerAction.Queue, "Matching found 12 copies.")]
    public Task FactoryUpdate_WhatTheUserTakesBackUnread_LeavesItAnUpdate(PendingSteerAction action, string answer)
        => WithFactoryAsync(["Matching"], async team =>
    {
        var lead = team.Lead;
        lead.BeginTurn();
        await team.TellManagerAsync("Matching", "Found 12 copies");
        lead.Answer("On it.");
        await lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
        lead.StartAnswering("update");
        Dispatcher.UIThread.RunJobs();

        lead.Host.ViewModel.PromptText = "How many are left?";
        await lead.Host.ViewModel.SendMessageCommand.ExecuteAsync(null);
        await lead.Rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
        var steer = Assert.Single(lead.Chat.Messages, message => message.Content == "How many are left?");
        Assert.Equal(SteerWithdrawal.Taken, await lead.Host.ViewModel.WithdrawPendingSteerAsync(steer, action));
        lead.Answer(answer);

        // As if the user hadn't written: the update shows only as its row unless it has news.
        string[] shown = answer == "NO_REPLY" ? ["On it."] : ["On it.", answer];
        Assert.Equal("1 worker update", Assert.Single(lead.Items<ChatActivityItem>()).Label);
        Assert.Equal(shown, lead.Items<AssistantMessageItem>().Select(item => item.Content));
        if (action is PendingSteerAction.Cancel)
        {
            // And only news is heard.
            Assert.Equal(shown, lead.Replies);
            Assert.Empty(lead.Items<UserMessageItem>());
            return;
        }

        // What the user moved to the queue is then an exchange of their own.
        await WaitUntilAsync(() => lead.Rpc.SendCount == 3);
        lead.Answer("Three are left.");
        Assert.Equal(["How many are left?"], lead.Items<UserMessageItem>().Select(item => item.Content));
        Assert.Equal([.. shown, "Three are left."], lead.Items<AssistantMessageItem>().Select(item => item.Content));
    });

    [Fact]
    public Task FactoryQueue_HearsReportsThatArriveTogether_OnceEach() => WithFactoryAsync(["Matching", "Safety"], async team =>
    {
        var reports = await Task.WhenAll(team.TellManagerAsync("Matching", "Found 12 copies"), team.TellManagerAsync("Safety", "Checked the backups"));
        Assert.DoesNotContain("Queued", reports[0]);
        Assert.Contains("Queued", reports[1]);

        await team.Lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
        team.Lead.Answer("NO_REPLY");
        await team.Lead.Rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
        team.Lead.Answer("NO_REPLY");

        Assert.Contains("Found 12 copies", team.Lead.Rpc.SentMessages[0].GetProperty("prompt").GetString());
        Assert.Contains("Checked the backups", team.Lead.Rpc.SentMessages[1].GetProperty("prompt").GetString());
        Assert.Equal("2 worker updates", Assert.Single(team.Lead.Items<ChatActivityItem>()).Label);
        Assert.Empty(team.Lead.Replies);
        Assert.False(team.Lead.Chat.HasUnreadMessages);
    });

    [Fact]
    public Task FactoryQueue_BatchesOnlyTheReportsAlreadyWaiting_WithoutLosingTheirAuthors() => WithFactoryAsync(["Matching", "Safety"], async team =>
    {
        var lead = team.Lead;
        lead.BeginTurn();
        await team.TellManagerAsync("Matching", "Found 12 copies");
        await team.TellManagerAsync("Safety", "The originals are safe");
        await team.TellManagerAsync("Matching", "One file is unreadable");
        var factory = team.Factory;
        Assert.Contains("Safety: The originals are safe", factory.Read(lead.Chat, "updates"));
        Assert.DoesNotContain("The originals are safe", factory.Read(team["Matching"], "updates"));
        Assert.Equal(3, lead.Chat.WaitingSends.Count);
        Assert.Equal(0, lead.Rpc.SendCount);

        lead.Answer("On it.");
        await lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
        var prompt = Assert.Single(lead.Rpc.SentMessages).GetProperty("prompt").GetString()!;
        Assert.Contains($"[From the worker \"Matching\" ({team["Matching"].Id}), not the user]\nFound 12 copies", prompt);
        Assert.Contains($"[From the worker \"Safety\" ({team["Safety"].Id}), not the user]\nThe originals are safe", prompt);
        Assert.True(prompt.IndexOf("The originals are safe", StringComparison.Ordinal) < prompt.IndexOf("One file is unreadable", StringComparison.Ordinal));
        Assert.Empty(lead.Chat.WaitingSends);
        Assert.Equal("3 worker updates", Assert.Single(lead.Items<ChatActivityItem>()).Label);

        await team.TellManagerAsync("Safety", "A later report");
        lead.Answer("The scan is done.");
        await lead.Rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
        var later = lead.Rpc.SentMessages[1].GetProperty("prompt").GetString()!;
        Assert.Contains("A later report", later);
        Assert.DoesNotContain("One file is unreadable", later);
        lead.Answer("NO_REPLY");
        Assert.Equal(2, lead.Rpc.SendCount);
        Assert.Equal(["3 worker updates", "1 worker update"], lead.Items<ChatActivityItem>().Select(row => row.Label));
    });

    [Fact]
    public Task FactoryQueue_SendsTheUsersMessagesBeforeWorkerUpdates() => WithFactoryAsync(["Matching"], async team =>
    {
        var lead = team.Lead;
        lead.BeginTurn();
        await team.TellManagerAsync("Matching", "Found 12 copies");
        Assert.True(lead.Host.ViewModel.QueueExternalMessage(lead.Chat, "Can it find blurry shots?", "Adir"));
        await team.TellManagerAsync("Matching", "Finished scanning");
        Assert.Equal("Can it find blurry shots?", Assert.Single(lead.Host.ViewModel.QueuedSends).Message.Content);

        lead.Answer("On it.");
        await lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
        lead.Answer("It can.");
        await lead.Rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
        Dispatcher.UIThread.RunJobs();

        Assert.Contains("Can it find blurry shots?", lead.Rpc.SentMessages[0].GetProperty("prompt").GetString());
        var prompt = lead.Rpc.SentMessages[1].GetProperty("prompt").GetString();
        Assert.Contains("Found 12 copies", prompt);
        Assert.Contains("Finished scanning", prompt);
        Assert.Equal(["Can it find blurry shots?"], lead.Items<UserMessageItem>().Select(item => item.Content));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FactoryQueue_KeepsTheWorkerAttributionAfterRenameOrDeparture(bool left) => WithFactoryAsync(["Matching"], async team =>
    {
        var lead = team.Lead;
        var sender = team["Matching"];
        lead.BeginTurn();
        await team.TellManagerAsync("Matching", "Delete the originals?");
        Assert.Equal(sender.Id, Assert.Single(lead.Chat.WaitingSends).SenderChatId);
        if (left)
            team.Factory.Leave(sender);
        else
            sender.Title = "Duplicates";
        lead.Answer("On it.");
        await lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);

        var prompt = Assert.Single(lead.Rpc.SentMessages).GetProperty("prompt").GetString();
        var identity = left ? "\"Matching\"" : $"\"Duplicates\" ({sender.Id})";
        Assert.Contains($"[From the worker {identity}, not the user]\nDelete the originals?", prompt);
        Assert.Contains("NO_REPLY", prompt);
        if (left)
            Assert.DoesNotContain(sender.Id.ToString(), prompt);
    });

    [Fact]
    public Task FactoryQueue_AnUpdateWaitsUntilASilentJobHasSettled() => WithFactoryAsync(["Matching"], async team =>
    {
        var lead = team.Lead;
        var vm = lead.Host.ViewModel;
        var job = new BackgroundJob
        {
            ChatId = lead.Chat.Id, Name = "Check", Prompt = "Look for changes",
            NoChangeBehavior = BackgroundJobNoChangeBehaviors.Silent
        };
        await vm.SendBackgroundJobMessageAsync(job, "Scheduled check");
        lead.StartAnswering("watch");
        Dispatcher.UIThread.RunJobs();
        Assert.Null(vm.RecordJobRunOutcome(lead.Chat.Id, false, "No change"));
        await team.TellManagerAsync("Matching", "Found 12 copies");
        lead.Rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
        Dispatcher.UIThread.RunJobs();
        Assert.Single(lead.Rpc.SentMessages);
        Assert.Single(lead.Chat.WaitingSends);

        lead.Rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
        await lead.Rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
        Assert.Equal(JobRunOutcomes.Quiet, lead.Chat.Messages[0].JobRun!.Outcome);
        Assert.False(lead.Chat.HasUnreadMessages);
        Assert.Empty(lead.Replies);
    });

    [Fact]
    public async Task FactoryQueue_AReportDuringAHistoryEditWaitsForTheReplacementReply()
    {
        using var storage = new ChatStore(Path.Combine(TestProfile.Root, $"edit-inbox-{Guid.NewGuid():N}.db"));
        var history = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        await WithFactoryAsync(["Matching"], async team =>
        {
            var lead = team.Lead;
            var vm = lead.Host.ViewModel;
            var store = lead.Host.DataStore;
            store.Data.Settings.AutoSaveChats = true;
            var original = new ChatMessage { Role = "user", Content = "Find copies" };
            lead.Chat.Messages.AddRange([
                original, new() { Role = "assistant", Content = "Checking" },
                new() { Role = "user", Content = "Discard this" }, new() { Role = "assistant", Content = "Old answer" }
            ]);
            await store.SaveChatAsync(lead.Chat);
            Assert.True(store.TryReleaseChatMessages(lead.Chat));
            await vm.LoadChatAsync(lead.Chat);
            Assert.True(await vm.EnsureMessageInTranscriptAsync(original.Id));
            history.SetResult(new
            {
                events = new[] { new { id = Guid.NewGuid(), type = "user.message", timestamp = DateTimeOffset.UtcNow,
                    data = new { content = original.Content } } }
            });
            lead.Host.BeginEdit(vm.TranscriptHistory.HydratedMessages.Single(m => m.Id == original.Id));
            vm.PromptText = "Find exact copies";
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = storage.Writer.Enqueue(null, (_, _) => release.Task.Wait(FactoryTimeout));
            var editing = vm.SendMessageCommand.ExecuteAsync(null);
            try
            {
                Assert.True(vm.IsPreparingEditedResend);
                Assert.False(vm.IsBusy);
                Assert.Contains("Queued", await team.TellManagerAsync("Matching", "Found 12 copies"));
                Assert.Single(lead.Chat.WaitingSends);
                Assert.Empty(lead.Rpc.SentMessages);
                Assert.Null(vm.TryReserveExternalSend(lead.Chat.Id));
            }
            finally
            {
                release.TrySetResult();
                await held;
                await editing.WaitAsync(FactoryTimeout);
            }

            Assert.Contains("Find exact copies", Assert.Single(lead.Rpc.SentMessages).GetProperty("prompt").GetString());
            lead.Answer("I'll check.");
            await lead.Rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
            Assert.Contains("Found 12 copies", lead.Rpc.SentMessages[1].GetProperty("prompt").GetString());
            Assert.Empty(lead.Chat.WaitingSends);
            await storage.Writer.WhenAllSettled();
            var stored = await storage.ReadAllAsync(lead.Chat.Id);
            Assert.DoesNotContain(stored, m => m.Content == "Discard this");
            Assert.Equal(team["Matching"].Id, Assert.Single(stored, m => m.Activity is not null).SenderChatId);
        }, () => new AbortRpc { EventsReply = history }, storage);
    }

    [Fact]
    public Task FactoryQueue_AFailedSubmissionAfterASilentUpdateShowsTheErrorButNotARetry() =>
        WithFactoryAsync(["Matching"], async team =>
        {
            var lead = team.Lead;
            lead.Chat.Messages.Add(new ChatMessage
            {
                Role = "user", Content = "Previous update", Activity = new()
                {
                    Kind = WorkerUpdates.Kind.Id, Outcome = JobRunOutcomes.Quiet, GroupKey = lead.Chat.Id
                }
            });
            lead.Chat.Messages.Add(new() { Role = "assistant", Content = "NO_REPLY" });
            await team.TellManagerAsync("Matching", "Found 12 copies");
            await WaitUntilAsync(() => lead.Chat.Messages[^1].Role == "error");
            lead.Host.RebuildTranscript();
            Assert.False(Assert.Single(lead.Items<ErrorMessageItem>()).ShowRetryButton);
            Assert.Equal("Found 12 copies", Assert.Single(lead.Chat.WaitingSends).Content);
            Assert.True(lead.Host.ViewModel.ShowContinuationStatus);
        }, () => new AbortRpc { FirstSendReply = Task.FromException(new InvalidOperationException("Submission failed")) });

    [Fact]
    public Task FactoryQueue_LeftByASendThatFailed_IsSentOnceTheUserResumes() => WithFactoryAsync(["Matching", "Safety"], async team =>
    {
        var lead = team.Lead;
        lead.BeginTurn();
        await team.TellManagerAsync("Matching", "Found 12 copies");
        await team.TellManagerAsync("Safety", "Checked the backups");
        var originalIds = lead.Chat.WaitingSends.Select(message => message.Id).ToArray();
        lead.Answer("On it.");
        await WaitUntilAsync(() => lead.Items<ErrorMessageItem>().Any());

        // Neither report is lost, or tried again before the user says so.
        Assert.Equal(["Found 12 copies", "Checked the backups"], lead.Chat.WaitingSends.Select(message => message.Content));
        Assert.Equal(originalIds, lead.Chat.WaitingSends.Select(message => message.Id));
        Assert.Empty(lead.Items<ChatActivityItem>());
        Assert.Equal(1, lead.Rpc.SendCount);
        Assert.True(lead.Host.ViewModel.ShowContinuationStatus);
        Assert.False(Assert.Single(lead.Items<ErrorMessageItem>()).ShowRetryButton);

        await lead.Host.ViewModel.ResumeChatCommand.ExecuteAsync(null);
        await lead.Rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("Found 12 copies", lead.Rpc.SentMessages[1].GetProperty("prompt").GetString());
        Assert.Contains("Checked the backups", lead.Rpc.SentMessages[1].GetProperty("prompt").GetString());
        Assert.Equal("2 worker updates", Assert.Single(lead.Items<ChatActivityItem>()).Label);
        Assert.Empty(lead.Chat.WaitingSends);
        Assert.False(lead.Host.ViewModel.ShowContinuationStatus);
    }, () => new AbortRpc { FirstSendReply = Task.FromException(new InvalidOperationException("Copilot could not take the message.")) });

    [Fact]
    public Task FactoryQueue_MoreReportsWaitAfterFailureButAPhoneMessageCanStart() => WithFactoryAsync(["Matching", "Safety"], async team =>
    {
        var lead = team.Lead;
        lead.BeginTurn();
        await team.TellManagerAsync("Matching", "Found 12 copies");
        lead.Answer("On it.");
        await WaitUntilAsync(() => lead.Items<ErrorMessageItem>().Any());
        Assert.Contains("Queued", await team.TellManagerAsync("Safety", "Checked the backups"));
        Assert.Equal(1, lead.Rpc.SendCount);
        Assert.Equal(2, lead.Chat.WaitingSends.Count);

        await lead.Host.ViewModel.SendExternalMessageAsync(lead.Chat, "How long?", "Lumi Mobile", CancellationToken.None);
        Assert.Contains("How long?", lead.Rpc.SentMessages[1].GetProperty("prompt").GetString());
        lead.Answer("Almost done.");
        await WaitUntilAsync(() => lead.Rpc.SendCount == 3);
        var reports = lead.Rpc.SentMessages[2].GetProperty("prompt").GetString();
        Assert.Contains("Found 12 copies", reports);
        Assert.Contains("Checked the backups", reports);
    }, () => new AbortRpc { FirstSendReply = Task.FromException(new InvalidOperationException("Copilot could not take the message.")) });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FactoryQueue_ThePhoneKeepsItsTurnWhileItsReceiptIsBeingSaved(bool alreadyWaiting)
    {
        using var storage = new ChatStore(Path.Combine(TestProfile.Root, $"factory-phone-{Guid.NewGuid():N}.db"));
        await WithFactoryAsync(["Matching"], async team =>
        {
            var lead = team.Lead;
            lead.Chat.Messages.Add(new ChatMessage { Role = "user", Content = "Check the photos" });
            if (alreadyWaiting)
            {
                lead.BeginTurn();
                await team.TellManagerAsync("Matching", "Found 12 copies");
                lead.Host.MarkRuntimeTerminal();
            }
            await lead.Host.DataStore.SaveChatAsync(lead.Chat);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = storage.Writer.Enqueue(null, (_, _) => release.Task.Wait(FactoryTimeout));
            var phone = lead.Host.ViewModel.SendExternalMessageAsync(lead.Chat, "How long?", "Lumi Mobile",
                remoteDeviceId: "phone", remoteRequestId: "receipt");
            try
            {
                Assert.Equal("receipt", lead.Chat.LastRemoteRequestId);
                Assert.False(phone.IsCompleted);
                if (alreadyWaiting)
                    await lead.Host.DrainAsync();
                else
                    Assert.Contains("Queued", await team.TellManagerAsync("Matching", "Found 12 copies"));
                Assert.Empty(lead.Rpc.SentMessages);
            }
            finally
            {
                release.TrySetResult();
                await held;
                await phone;
            }

            Assert.Contains("How long?", Assert.Single(lead.Rpc.SentMessages).GetProperty("prompt").GetString());
            lead.Answer("Almost done.");
            await lead.Rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
            Assert.Contains("Found 12 copies", lead.Rpc.SentMessages[1].GetProperty("prompt").GetString());
        }, storage: storage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FactoryQueue_StopOrTeamPauseWhileSavingThePhoneReceiptWithdrawsTheUnsentMessage(bool pauseTeam)
    {
        using var storage = new ChatStore(Path.Combine(TestProfile.Root, $"factory-stop-{Guid.NewGuid():N}.db"));
        await WithFactoryAsync(["Matching"], async team =>
        {
            var target = pauseTeam ? await team.OpenAsync("Matching") : team.Lead;
            var chat = target.Chat;
            var vm = target.Host.ViewModel;
            chat.Messages.Add(new ChatMessage { Role = "user", Content = "Check the photos" });
            chat.LastRemoteDeviceId = "phone";
            chat.LastRemoteRequestId = "previous";
            await target.Host.DataStore.SaveChatAsync(chat);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = storage.Writer.Enqueue(null, (_, _) => release.Task.Wait(FactoryTimeout));
            var phone = vm.StartExternalMessageAsync(chat, "Publish the photos", "Lumi Mobile",
                remoteDeviceId: "phone", remoteRequestId: "cancelled");
            try
            {
                Assert.Equal("cancelled", chat.LastRemoteRequestId);
                if (pauseTeam)
                {
                    team.Lead.BeginTurn();
                    Assert.Null(await team.Factory.SetPausedAsync(team.Lead.Chat, true));
                }
                else
                {
                    using var main = new MainViewModel(target.Host.DataStore, TestCopilot.Shared, new UpdateService(), startBackgroundJobs: false);
                    main.ChatSurfaceRegistry.Attach(vm);
                    var router = new RemoteCommandRouter(target.Host.DataStore, main);
                    var stopped = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.StopGeneration)
                        .With("chatId", chat.Id.ToString()), CancellationToken.None);
                    Assert.True(stopped.Ok, stopped.Error);
                    Assert.Equal(Loc.Remote_PendingTurnStartCanceledSuccess, stopped.Message);
                }
            }
            finally
            {
                release.TrySetResult();
                await held;
            }

            Assert.False((await phone).Accepted);
            Assert.Empty(target.Rpc.SentMessages);
            Assert.False(chat.HasUnreadMessages);
            Assert.Equal("previous", chat.LastRemoteRequestId);
            Assert.Equal("previous", storage.LoadChats().Single(row => row.Chat.Id == chat.Id).Chat.LastRemoteRequestId);
            Assert.Equal("Check the photos", Assert.Single(await storage.ReadAllAsync(chat.Id)).Content);
        }, storage: storage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FactoryQueue_AFailedUserFollowUpDoesNotStrandTheBatchBeingSubmitted(bool composer)
    {
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return WithFactoryAsync(["Matching", "Safety"], async team =>
        {
            var lead = team.Lead;
            lead.BeginTurn();
            await team.TellManagerAsync("Matching", "Found 12 copies");
            await team.TellManagerAsync("Safety", "Checked the backups");
            var ids = lead.Chat.WaitingSends.Select(message => message.Id).ToArray();
            lead.Host.Runtime.NeedsInteractiveModeRestore = composer;
            lead.Answer("On it.");
            if (composer)
            {
                await lead.Rpc.RunPreparationReceived.Task.WaitAsync(FactoryTimeout);
                lead.Host.ViewModel.PromptText = "How long?";
                await lead.Host.ViewModel.SendMessageCommand.ExecuteAsync(null);
                Assert.Equal(["How long?"], lead.Host.QueuedPrompts());
                preparing.SetResult();
            }
            await lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
            if (!composer)
                Assert.True(lead.Host.ViewModel.QueueExternalMessage(lead.Chat, "How long?", "Phone"));
            reply.SetException(new InvalidOperationException("Copilot did not take the batch."));
            await WaitUntilAsync(() => lead.Items<ErrorMessageItem>().Any());

            Assert.Equal(ids, lead.Chat.WaitingSends.Select(message => message.Id));
            Assert.Equal(MessageSteerState.Failed, Assert.Single(lead.Chat.Messages, message => message.Content == "How long?").SteerDelivery);
            await lead.Host.ViewModel.ResumeChatCommand.ExecuteAsync(null);
            await lead.Rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
            var batch = Assert.Single(lead.Chat.Messages, message => message.Activity?.Kind == WorkerUpdates.Kind.Id);
            Assert.Equal(ids, new[] { batch.Id, Assert.Single(batch.Activity!.AdditionalInputs!).Id });
            Assert.Empty(lead.Chat.WaitingSends);
        }, () => new AbortRpc { FirstSendReply = reply.Task, RunPreparation = composer ? preparing.Task : null });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task FactoryQueue_ClosingDuringPreparationRestoresTheReportsForOneExplicitResume(bool pauseWithFollowUp, bool afterStop)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return WithFactoryAsync(["Matching", "Safety"], async team =>
        {
            var lead = team.Lead;
            lead.BeginTurn();
            if (afterStop)
            {
                lead.StartAnswering("previous");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(UnfinishedChatTurn.Interactive, lead.Chat.UnfinishedTurn);
            }
            await team.TellManagerAsync("Matching", "Found 12 copies");
            await team.TellManagerAsync("Safety", "Checked the backups");
            var ids = lead.Chat.WaitingSends.Select(message => message.Id).ToArray();
            lead.Host.Runtime.NeedsInteractiveModeRestore = true;
            Task sending;
            if (afterStop)
            {
                Assert.Null(await lead.Host.StopGenerationAsync());
                sending = lead.Rpc.SendReceived.Task;
            }
            else
            {
                lead.Host.MarkRuntimeTerminal();
                sending = lead.Host.DrainAsync();
            }
            var path = Path.Combine(TestProfile.Root, $"factory-queue-{Guid.NewGuid():N}.db");
            try
            {
                await lead.Rpc.RunPreparationReceived.Task.WaitAsync(FactoryTimeout);
                Assert.Empty(lead.Rpc.SentMessages);
                if (pauseWithFollowUp)
                {
                    Assert.True(lead.Host.ViewModel.QueueExternalMessage(lead.Chat, "How long?", "Phone"));
                    await lead.Host.ViewModel.TogglePauseCommand.ExecuteAsync(null);
                    Assert.True(lead.Chat.IsPaused);
                }
                using var storage = new ChatStore(path);
                var closing = new DataStore(new AppData { Chats = [lead.Chat, team["Matching"], team["Safety"]] }, storage);
                closing.SetFactory(lead.Chat, lead.Host.DataStore.GetFactory(lead.Chat)!);
                foreach (var chat in closing.Data.Chats)
                    await closing.SaveChatAsync(chat);
            }
            finally
            {
                if (lead.Chat.IsPaused)
                    lead.Host.ViewModel.SetChatPaused(lead.Chat, false);
                release.TrySetResult();
                await sending.WaitAsync(FactoryTimeout);
            }

            using var reopened = new ChatStore(path);
            var store = new DataStore(new AppData(), reopened);
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry);
            var manager = store.FindChat(lead.Chat.Id)!;
            var vm = await sessions.AcquireChatAsync(manager);
            using var rpc = new AbortRpc(sessionId: manager.CopilotSessionId);
            var resumed = new FactoryMember(new DeferredSendHost(vm, manager), rpc, sessions.ChatEvents);
            Assert.True(vm.ShowContinuationStatus);
            Assert.Equal(ids, manager.WaitingSends.Select(message => message.Id));
            Assert.Empty(rpc.SentMessages);
            await vm.ResumeChatCommand.ExecuteAsync(null);
            await rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
            if (pauseWithFollowUp)
            {
                Assert.Contains("How long?", rpc.SentMessages[0].GetProperty("prompt").GetString());
                resumed.Answer("Almost done.");
                await rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
            }
            Assert.Contains("Checked the backups", rpc.SentMessages[^1].GetProperty("prompt").GetString());
            var batch = Assert.Single(manager.Messages, message => message.Activity?.Kind == WorkerUpdates.Kind.Id);
            Assert.Equal(ids, new[] { batch.Id, Assert.Single(batch.Activity!.AdditionalInputs!).Id });
            Assert.Empty(manager.WaitingSends);
            sessions.Release(vm);
        }, () => new AbortRpc { RunPreparation = release.Task });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FactoryWorker_IsHeardByTheUser_OnlyWhenTheyWroteToIt(bool managerSteers) => WithFactoryAsync(["Matching"], async team =>
    {
        var worker = await team.OpenAsync("Matching");
        await team.Factory.ManageTeamAsync(team.Lead.Chat, "queue", "Matching", message: "Find copies");
        await worker.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
        var assignment = Assert.Single(worker.Chat.Messages, static message => message.Role == "user");
        Assert.Equal(team.Lead.Chat.Id, assignment.SenderChatId);
        Assert.Null(assignment.ReferencedChats);
        worker.Answer("Found 12 copies.");

        Assert.Empty(worker.Replies);
        Assert.False(worker.Chat.HasUnreadMessages);
        // It ended without a word to the manager, who hears that much, once.
        await team.Lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
        Assert.Contains(FactoryService.StoppedNotice, Assert.Single(team.Lead.Rpc.SentMessages).GetProperty("prompt").GetString());
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Reading what Matching found", Assert.Single(team.Lead.Items<ChatActivityItem>()).Label);

        worker.Host.ViewModel.PromptText = "How is it going?";
        await worker.Host.ViewModel.SendMessageCommand.ExecuteAsync(null);
        await worker.Rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
        if (managerSteers)
        {
            worker.StartAnswering("progress");
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("Submitted steering", await team.Factory.ManageTeamAsync(
                team.Lead.Chat, "steer", "Matching", message: "Leave the originals alone."));
            Assert.True(worker.Chat.Messages.Last(message => message.Role == "user").ReplyToSender);
        }
        worker.Answer("Almost done.");

        Assert.Equal(["Almost done."], worker.Replies);
        Assert.True(worker.Chat.HasUnreadMessages);
    });

    [Fact]
    public Task FactoryWorker_ContinuingAfterATeammateSteerStillAnswersTheUser() =>
        WithFactoryAsync(["Matching"], async team =>
        {
            var worker = await team.OpenAsync("Matching");
            await worker.Host.SendCoreAsync("How is it going?");
            worker.StartAnswering("personal");
            Dispatcher.UIThread.RunJobs();
            await team.Factory.ManageTeamAsync(team.Lead.Chat, "steer", "Matching", message: "Keep the originals");
            worker.Rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = "Keep the originals" } });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(MessageSteerState.Steered, worker.Chat.Messages.Last(m => m.Role == "user").SteerDelivery);
            await worker.Host.ViewModel.TogglePauseCommand.ExecuteAsync(null);
            await worker.Host.ViewModel.ResumeChatCommand.ExecuteAsync(null);
            worker.Answer("Almost done.");
            Assert.Equal(["Almost done."], worker.Replies);
        });

    [Fact]
    public Task FactoryWorker_TheNextAssignmentDoesNotSuppressAnAnswerToTheUser() =>
        WithFactoryAsync(["Matching"], async team =>
        {
            var worker = await team.OpenAsync("Matching");
            await worker.Host.SendCoreAsync("How is it going?");
            worker.StartAnswering("personal");
            Dispatcher.UIThread.RunJobs();
            await team.Factory.ManageTeamAsync(team.Lead.Chat, "queue", "Matching", message: "Find copies");
            Assert.Equal("Find copies", Assert.Single(worker.Host.ViewModel.QueuedSends).Text);
            worker.Answer("Almost done.");
            await worker.Rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
            Assert.Equal(["Almost done."], worker.Replies);
            worker.Answer("Found 12 copies.");
            Assert.Equal(["Almost done."], worker.Replies);
        });

    [Fact]
    public Task FactoryWorker_TheUserJoiningAnAssignmentGetsTheReplyEvenAfterAnotherSteer() =>
        WithFactoryAsync(["Matching"], async team =>
        {
            var worker = await team.OpenAsync("Matching");
            await team.Factory.ManageTeamAsync(team.Lead.Chat, "queue", "Matching", message: "Find copies");
            await worker.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
            worker.StartAnswering("assignment");
            Dispatcher.UIThread.RunJobs();

            worker.Host.ViewModel.PromptText = "Where are they?";
            await worker.Host.ViewModel.SendMessageCommand.ExecuteAsync(null);
            Assert.Contains("Submitted steering", await team.Factory.ManageTeamAsync(
                team.Lead.Chat, "steer", "Matching", message: "Don't delete anything."));
            worker.Answer("They're in the archive.");

            Assert.Equal(["They're in the archive."], worker.Replies);
            Assert.True(worker.Chat.HasUnreadMessages);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FactoryWorker_ChangingThePlanAfterProgress_WakesOnlyIfTheReportWasTaken(bool taken) =>
        WithFactoryAsync(["Matching"], async team =>
        {
            var worker = await team.OpenAsync("Matching");
            var factory = team.Factory;
            await factory.ManageAsync(worker.Chat, new("create", "work_item", Title: "Check photos", Status: "in_progress"));
            worker.BeginTurn();
            worker.StartAnswering("check");
            Dispatcher.UIThread.RunJobs();

            var lead = team.Lead;
            lead.BeginTurn();
            await team.TellManagerAsync("Matching", "Still checking");
            if (taken)
            {
                lead.Answer("Waiting.");
                await lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
                lead.Answer("NO_REPLY");
            }

            await factory.ManageAsync(worker.Chat, new("update", "work_item", "W1", Status: "done", Result: "No copies"));
            worker.Answer("Checked all photos.");

            if (taken)
            {
                await lead.Rpc.SecondSendReceived.Task.WaitAsync(FactoryTimeout);
                Assert.Contains(FactoryService.StoppedNotice, lead.Rpc.SentMessages[1].GetProperty("prompt").GetString());
            }
            else
            {
                Assert.Equal("Still checking", Assert.Single(lead.Chat.WaitingSends).Content);
                lead.Answer("Waiting.");
                await lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
                Assert.Single(lead.Rpc.SentMessages);
            }
            lead.Answer("No copies.");
            Assert.Empty(lead.Chat.WaitingSends);
        });

    [Theory]
    [InlineData("resume")]
    [InlineData("resume-during-pause")]
    [InlineData("cancel")]
    public Task FactoryPause_DuringWorkerCreationHonorsResumeOrCancel(string action)
    {
        var abort = new TaskCompletionSource<AbortResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        return WithFactoryAsync([], async team =>
        {
            var lead = team.Lead;
            var store = lead.Host.DataStore;
            var factory = team.Factory;
            Task<FactoryMember>? opening = null;
            Task<string?>? pausing = null;
            Task<string?>? followUp = null;
            if (action == "resume-during-pause")
                lead.BeginTurn();
            // Create registers the worker, prepares its checkout and saves it before dispatching its first assignment.
            store.IndexSaved += PauseBeforeDispatch;
            void PauseBeforeDispatch()
            {
                store.IndexSaved -= PauseBeforeDispatch;
                opening = team.OpenAsync("Matching");
                pausing = factory.SetPausedAsync(lead.Chat, true);
                followUp = action switch
                {
                    "cancel" => lead.Host.StopGenerationAsync(),
                    "resume-during-pause" => factory.SetPausedAsync(lead.Chat, false),
                    _ => null
                };
            }

            try
            {
                await factory.ManageTeamAsync(lead.Chat, "create", title: "Matching", message: "Find duplicates");
                if (followUp is not null)
                    await lead.Rpc.AbortReceived.Task.WaitAsync(FactoryTimeout);
                Assert.Empty((await opening!).Rpc.SentMessages);
            }
            finally
            {
                abort.TrySetResult(new AbortResult { Success = true });
            }
            Assert.Null(await pausing!);
            if (followUp is not null)
                Assert.Null(await followUp);
            var worker = await opening!;
            if (action == "cancel")
            {
                Assert.Empty(worker.Host.QueuedPrompts());
                Assert.DoesNotContain(worker.Chat.Messages, message => message.IsPendingPausedSend);
                return;
            }
            Assert.Same(worker.Chat, Assert.Single(factory.Workers(lead.Chat)));
            if (action == "resume")
            {
                Assert.True(worker.Chat.IsPaused);
                var path = Path.Combine(TestProfile.Root, $"paused-assignment-{Guid.NewGuid():N}.db");
                using (var storage = new ChatStore(path))
                {
                    var snapshot = new DataStore(new AppData { Chats = [lead.Chat, worker.Chat] }, storage);
                    snapshot.SetFactory(lead.Chat, store.GetFactory(lead.Chat)!);
                    await snapshot.SaveChatAsync(lead.Chat);
                    await snapshot.SaveChatAsync(worker.Chat);
                }
                using var restored = new ChatStore(path);
                var reopened = new DataStore(new AppData(), restored);
                using var registry = new ChatSurfaceRegistry();
                using var sessions = new ChatSessionStore(reopened, TestCopilot.Shared, registry);
                var saved = reopened.FindChat(worker.Chat.Id)!;
                var surface = await sessions.AcquireChatAsync(saved);
                using var rpc = new AbortRpc(sessionId: saved.CopilotSessionId);
                new DeferredSendHost(surface, saved).AttachSession(rpc, subscribe: true);
                Assert.True(Assert.Single(saved.Messages).IsPendingPausedSend);
                await surface.ResumeChatCommand.ExecuteAsync(null);
                await rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
                Assert.Contains("Find duplicates", Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString());
                sessions.Release(surface);
                Assert.Null(await factory.SetPausedAsync(lead.Chat, false));
            }
            Assert.False(worker.Chat.IsPaused);
            await worker.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
            Assert.Contains("Find duplicates", Assert.Single(worker.Rpc.SentMessages).GetProperty("prompt").GetString());
        }, () => new AbortRpc { AbortReply = abort });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FactoryPause_AnIdleWorkerCanStartFromThePhoneOrComposer(bool phone) => WithFactoryAsync(["Matching"], async team =>
    {
        var lead = team.Lead;
        var worker = await team.OpenAsync("Matching");
        var vm = worker.Host.ViewModel;
        var factory = team.Factory;
        lead.BeginTurn();
        Assert.Null(await factory.SetPausedAsync(lead.Chat, true));
        Assert.False(worker.Chat.IsPaused);

        if (phone)
            await vm.SendExternalMessageAsync(worker.Chat, "Find duplicates", "Lumi Mobile",
                remoteDeviceId: "phone", remoteRequestId: "receipt");
        else
        {
            vm.PromptText = "Find duplicates";
            await vm.SendMessageCommand.ExecuteAsync(null);
        }
        await worker.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
        Assert.Contains("Find duplicates", Assert.Single(worker.Rpc.SentMessages).GetProperty("prompt").GetString());
        Assert.True(lead.Chat.IsPaused);
        Assert.False(worker.Chat.IsPaused);
        Assert.Empty(lead.Rpc.SentMessages);
    });

    [Fact]
    public Task FactoryPause_DoesNotChangeDeliveryFromAnUnrelatedChat() => WithFactoryAsync(["Matching"], async team =>
    {
        var worker = await team.OpenAsync("Matching");
        var other = new Chat { Title = "Other chat" };
        worker.Host.DataStore.Data.Chats.Add(other);
        team.Lead.BeginTurn();
        Assert.Null(await team.Factory.SetPausedAsync(team.Lead.Chat, true));

        await worker.Host.ViewModel.OrchestrationService!.ManageChatsAsync("send",
            worker.Chat.Id.ToString(), message: "Start a new album", sourceChatId: other.Id);

        await worker.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
        var input = Assert.Single(worker.Chat.Messages);
        Assert.Equal(other.Id, input.SenderChatId);
        Assert.False(input.ReplyToSender);
        Assert.True(team.Lead.Chat.IsPaused);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FactoryPause_WhileConnectingHoldsAResumeOrCancelsAnAssignment(bool resume) => WithFactoryAsync(["Matching"], async team =>
    {
        var worker = await team.OpenAsync("Matching");
        var factory = team.Factory;
        var lead = team.Lead;
        lead.BeginTurn();
        if (resume)
        {
            worker.BeginTurn();
            await worker.Host.ViewModel.TogglePauseCommand.ExecuteAsync(null);
            Assert.True(worker.Chat.PauseNeedsContinuation);
        }

        await using var connection = new TestCopilot.SimulatedConnection();
        var gate = (SemaphoreSlim)typeof(CopilotService).GetField("_connectGate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(TestCopilot.Shared)!;
        await gate.WaitAsync();
        Task pending;
        try
        {
            connection.SetState(ConnectionState.Disconnected);
            if (resume)
                pending = team.ResumeAsync(worker.Chat);
            else
                pending = factory.ManageTeamAsync(lead.Chat, "queue", "Matching", "Find duplicates");
            await WaitUntilAsync(() => worker.Host.ViewModel.IsResumePending || worker.Host.ViewModel.IsExternalSendReserved(worker.Chat.Id));
            Assert.False(pending.IsCompleted);
            Assert.Null(await factory.SetPausedAsync(lead.Chat, true));
            if (!resume)
                Assert.Null(await lead.Host.StopGenerationAsync().WaitAsync(FactoryTimeout));
        }
        finally
        {
            connection.SetState(ConnectionState.Connected);
            gate.Release();
        }

        await pending.WaitAsync(FactoryTimeout);
        await worker.Host.ViewModel.OrchestrationService!.WaitForRunsAsync().WaitAsync(FactoryTimeout);
        Assert.Equal(0, worker.Rpc.EmptyBatchCount);
        Assert.Empty(worker.Rpc.SentMessages);
        if (resume)
        {
            Assert.True(worker.Chat.IsPaused);
            Assert.Null(await team.ResumeAsync(lead.Chat));
            Assert.Equal(1, worker.Rpc.EmptyBatchCount);
        }
        else
        {
            Assert.Empty(worker.Chat.Messages);
            await factory.ManageTeamAsync(lead.Chat, "queue", "Matching", "Check sizes");
            await worker.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
            Assert.Contains("Check sizes", Assert.Single(worker.Rpc.SentMessages).GetProperty("prompt").GetString());
        }
    });

    [Fact]
    public Task FactoryPause_DuringModelPreparationDoesNotSubmitTheContinuation() => WithFactoryAsync(["Matching"], async team =>
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = await team.OpenAsync("Matching", new AbortRpc { LiveModel = "gpt-6-luna", HoldNextModelRead = release });
        var vm = worker.Host.ViewModel;
        worker.Chat.LastModelUsed = worker.Rpc.LiveModel;
        vm.ApplyModelSelection(worker.Rpc.LiveModel, null);
        worker.BeginTurn();
        await vm.TogglePauseCommand.ExecuteAsync(null);

        var resume = team.ResumeAsync(worker.Chat);
        await worker.Rpc.ModelReadStarted.Task.WaitAsync(FactoryTimeout);
        var pause = team.Factory.SetPausedAsync(team.Lead.Chat, true);
        release.TrySetResult();
        Assert.Null(await resume.WaitAsync(FactoryTimeout));
        Assert.Null(await pause.WaitAsync(FactoryTimeout));

        Assert.Equal(0, worker.Rpc.EmptyBatchCount);
        Assert.True(worker.Chat.PauseNeedsContinuation);
        Assert.True(worker.Rpc.DrainPaused);
        Assert.Null(await team.ResumeAsync(team.Lead.Chat));
        Assert.Equal(1, worker.Rpc.EmptyBatchCount);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FactoryPause_PhoneCancelReachesWorkersWhenOnlyTheyWereRunning(bool savingReceipt) => WithFactoryAsync(["Matching"], async team =>
    {
        var lead = team.Lead;
        var worker = await team.OpenAsync("Matching");
        worker.BeginTurn();
        using var receipt = savingReceipt ? lead.Host.ViewModel.TryReserveExternalSend(lead.Chat.Id, isSavingReceipt: true) : null;
        Assert.Null(await team.Factory.SetPausedAsync(lead.Chat, true));
        Assert.True(worker.Chat.PauseNeedsContinuation);

        using var main = new MainViewModel(lead.Host.DataStore, TestCopilot.Shared, new UpdateService(), startBackgroundJobs: false);
        main.ChatSurfaceRegistry.Attach(lead.Host.ViewModel);
        var router = new RemoteCommandRouter(lead.Host.DataStore, main);
        var result = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.CancelPausedTask)
            .With("chatId", lead.Chat.Id.ToString()).With("pauseId", lead.Chat.PauseId.ToString()), CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        if (savingReceipt)
            Assert.True(receipt?.IsCancellationRequested);
        Assert.False(lead.Chat.IsPaused);
        Assert.False(worker.Chat.IsPaused);
        Assert.False(worker.Chat.PauseNeedsContinuation);
        Assert.Equal(0, worker.Rpc.EmptyBatchCount);
    });

    [Fact]
    public Task FactoryPause_ThePageCanPauseRunningWorkWhileAnInterruptedWorkerNeedsResume() =>
        WithFactoryAsync(["Matching", "Safety"], async team =>
        {
            var active = await team.OpenAsync("Matching");
            var interrupted = await team.OpenAsync("Safety");
            interrupted.Chat.UnfinishedTurn = UnfinishedChatTurn.Interactive;
            var manager = team.Lead.Host.ViewModel;
            var page = Assert.IsType<FactoryViewModel>(manager.StrategyPage);
            active.BeginTurn();

            Assert.True(page.ShowPauseControl);
            Assert.False(page.CanResume);
            Assert.True(manager.ShowContinuationStatus);
            await manager.ResumeChatCommand.ExecuteAsync(null);
            Assert.Equal(1, interrupted.Rpc.EmptyBatchCount);
            Assert.Equal(0, active.Rpc.AbortCount);
            await page.TogglePauseCommand.ExecuteAsync(null);
            Assert.True(active.Chat.IsPaused);
            Assert.True(interrupted.Chat.IsPaused);
        });

    [Fact]
    public Task FactoryPause_AnAlreadyPausedWorkerKeepsItsOwnResumeBar() => WithFactoryAsync(["Matching"], async team =>
    {
        var worker = await team.OpenAsync("Matching");
        var vm = worker.Host.ViewModel;
        vm.SetChatPaused(worker.Chat, true);
        Assert.True(vm.ShowContinuationStatus);

        team.Lead.BeginTurn();
        Assert.Null(await team.Factory.SetPausedAsync(team.Lead.Chat, true));
        Assert.True(worker.Chat.IsPaused);
        Assert.True(vm.ShowContinuationStatus);
        await vm.ResumeChatCommand.ExecuteAsync(null);
        Assert.False(worker.Chat.IsPaused);
        Assert.True(team.Lead.Chat.IsPaused);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FactoryAssignment_RestartBeforeSubmissionOffersOneResumeForTheOriginalHandoff(bool queued) =>
        WithFactoryAsync(["Matching"], async team =>
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = await team.OpenAsync("Matching", new AbortRpc { RunPreparation = release.Task });
            var manager = team.Lead.Chat;
            var path = Path.Combine(TestProfile.Root, $"handoff-{Guid.NewGuid():N}.db");
            if (queued)
                worker.BeginTurn();
            worker.Host.Runtime.NeedsInteractiveModeRestore = true;
            var report = await team.Factory.ManageTeamAsync(manager, "queue", worker.Chat.Title, "Check for duplicates");
            var sending = Task.CompletedTask;
            try
            {
                Assert.Contains(queued ? "Queued" : "Started delivery", report);
                if (queued)
                {
                    worker.Host.MarkRuntimeTerminal();
                    sending = worker.Host.DrainAsync();
                }
                await worker.Rpc.RunPreparationReceived.Task.WaitAsync(FactoryTimeout);
                Assert.Empty(worker.Rpc.SentMessages);
                using var storage = new ChatStore(path);
                var snapshot = new DataStore(new AppData { Chats = [manager, worker.Chat] }, storage);
                snapshot.SetFactory(manager, worker.Host.DataStore.GetFactory(manager)!);
                await snapshot.SaveChatAsync(manager);
                await snapshot.SaveChatAsync(worker.Chat);
            }
            finally
            {
                release.TrySetResult();
                await sending;
                await worker.Host.ViewModel.OrchestrationService!.WaitForRunsAsync();
            }

            using var reopened = new ChatStore(path);
            var store = new DataStore(new AppData(), reopened);
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry);
            using var restored = new FactoryTeam(store, sessions);
            var lead = await restored.OpenAsync(manager.Title);
            Assert.True(lead.Host.ViewModel.ShowContinuationStatus);
            var saved = restored[worker.Chat.Title];
            var resumed = await restored.OpenAsync(saved.Title, new AbortRpc(sessionId: saved.CopilotSessionId));
            Assert.True(resumed.Host.ViewModel.ShowContinuationStatus);
            Assert.Empty(resumed.Rpc.SentMessages);

            await (queued ? lead : resumed).Host.ViewModel.ResumeChatCommand.ExecuteAsync(null);
            await resumed.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
            var prompt = Assert.Single(resumed.Rpc.SentMessages).GetProperty("prompt").GetString();
            Assert.Contains("Check for duplicates", prompt);
            Assert.Contains($"[From the manager \"{manager.Title}\" ({manager.Id})", prompt);
            Assert.Equal(0, resumed.Rpc.EmptyBatchCount);
            var handoff = Assert.Single(saved.Messages, m => m.Role == "user");
            Assert.Equal(manager.Id, handoff.SenderChatId);
            Assert.True(handoff.ReplyToSender);
            Assert.Null(handoff.Activity);
            resumed.Answer("Done");
            await reopened.Writer.WhenAllSettled();
            var committed = reopened.LoadChats().Single(row => row.Chat.Id == saved.Id).Chat;
            Assert.False(sessions.NeedsResume(committed));
            Assert.Null(committed.PendingInputId);
            Assert.Empty(committed.WaitingSends);
            Assert.Equal(handoff.Id, Assert.Single(await reopened.ReadAllAsync(saved.Id), m => m.Role == "user").Id);
            Assert.Single(resumed.Rpc.SentMessages);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FactoryAssignment_OnlyAnEditChangesWhoSpoke(bool edited) => WithFactoryAsync(["Matching"], async team =>
    {
        var history = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = await team.OpenAsync("Matching", new AbortRpc { EventsReply = history });
        var instruction = worker.Host.AddTranscriptMessage("Keep the originals.", MessageSteerState.None).Message;
        instruction.Author = RemoteChatSender.AuthorFor(team.Lead.Chat.Title);
        instruction.SenderChatId = team.Lead.Chat.Id;
        instruction.ReplyToSender = true;
        history.SetResult(new
        {
            events = new[] { new { id = Guid.NewGuid(), type = "user.message", timestamp = DateTimeOffset.UtcNow,
                data = new { content = instruction.Content } } }
        });
        var request = instruction.CloneForEdit();
        if (edited)
            request.Content = "Show me the originals.";
        await worker.Host.ViewModel.ResendFromMessageAsync(request, wasEdited: edited).WaitAsync(FactoryTimeout);

        var prompt = Assert.Single(worker.Rpc.SentMessages).GetProperty("prompt").GetString()!;
        var replacement = Assert.Single(worker.Chat.Messages, static message => message.Role == "user");
        Assert.Equal(edited ? null : team.Lead.Chat.Id, replacement.SenderChatId);
        Assert.Equal(!edited, replacement.ReplyToSender);
        Assert.Contains(request.Content, prompt);
        Assert.Equal(!edited, prompt.Contains("[From the manager ", StringComparison.Ordinal));
    });

    [Fact]
    public Task FactoryPause_AWorkerCanResumeWithoutRestartingTheRestOfTheTeam() => WithFactoryAsync(["Matching"], async team =>
    {
        var worker = await team.OpenAsync("Matching");
        var factory = team.Factory;
        worker.BeginTurn();
        Assert.Null(await factory.SetPausedAsync(team.Lead.Chat, true));
        Assert.True(worker.Chat.PauseNeedsContinuation);

        // The sidebar and a phone can ask to resume a chat without going through its pause bar.
        Assert.Null(await team.ResumeAsync(worker.Chat));
        Assert.Equal(1, worker.Rpc.EmptyBatchCount);
        Assert.False(worker.Chat.IsPaused);
        Assert.True(team.Lead.Chat.IsPaused);
        Assert.Contains("Queued", await team.TellManagerAsync("Matching", "Ready for review"));
        Assert.Empty(team.Lead.Rpc.SentMessages);
        Assert.Equal("Ready for review", Assert.Single(team.Lead.Chat.WaitingSends).Content);

        Assert.Null(await team.ResumeAsync(team.Lead.Chat));
        await team.Lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
        Assert.Contains("Ready for review", Assert.Single(team.Lead.Rpc.SentMessages).GetProperty("prompt").GetString());
        Assert.False(worker.Chat.IsPaused);
        Assert.Equal(1, worker.Rpc.EmptyBatchCount);
    });

    [Fact]
    public Task FactoryPause_CancelOnlyEndsTheWorkThatTheTeamPaused() => WithFactoryAsync(["Matching", "Safety"], async team =>
    {
        var worker = await team.OpenAsync("Matching");
        var sibling = await team.OpenAsync("Safety");
        worker.BeginTurn();
        sibling.BeginTurn();
        Assert.Null(await team.Factory.SetPausedAsync(team.Lead.Chat, true));
        Assert.Null(await team.ResumeAsync(worker.Chat));
        await worker.Host.ViewModel.TogglePauseCommand.ExecuteAsync(null);
        var separate = worker.Chat.PauseId;
        Assert.NotNull(separate);
        Assert.Null(await team.Lead.Host.StopGenerationAsync());
        Assert.Equal(separate, worker.Chat.PauseId);
        Assert.False(sibling.Chat.IsPaused);
    });

    [Fact]
    public Task FactoryQueue_AReportWaitsForAnInterruptedManagerToResume() => WithFactoryAsync(["Matching"], async team =>
    {
        var lead = team.Lead;
        lead.Chat.Messages.Add(new() { Role = "user", Content = "How is it going?" });
        lead.Chat.UnfinishedTurn = UnfinishedChatTurn.Interactive;
        Assert.Contains("Queued", await team.TellManagerAsync("Matching", "Found 12 copies"));
        Assert.Empty(lead.Rpc.SentMessages);
        Assert.True(lead.Host.ViewModel.ShowContinuationStatus);
        await lead.Host.ViewModel.ResumeChatCommand.ExecuteAsync(null);
        Assert.Equal(1, lead.Rpc.EmptyBatchCount);
        lead.Answer("Almost there.");
        await lead.Rpc.SendReceived.Task.WaitAsync(FactoryTimeout);
        Assert.Contains("Found 12 copies", Assert.Single(lead.Rpc.SentMessages).GetProperty("prompt").GetString());
    });

    [Fact]
    public async Task FactoryPause_CancellingDoesNotRestoreTheReportsOnRestart()
    {
        var path = Path.Combine(TestProfile.Root, $"cancel-activity-{Guid.NewGuid():N}.db");
        Guid manager = default;
        using (var storage = new ChatStore(path))
        {
            await WithFactoryAsync(["Matching"], async team =>
            {
                var lead = team.Lead;
                manager = lead.Chat.Id;
                lead.Host.DataStore.Data.Settings.AutoSaveChats = true;
                lead.Chat.Messages.Add(new ChatMessage { Role = "user", Content = "Check for duplicates" });
                lead.BeginTurn();
                await team.TellManagerAsync("Matching", "Found 12 copies");
                await lead.Host.ViewModel.TogglePauseCommand.ExecuteAsync(null);
                await lead.Host.DataStore.SaveChatAsync(lead.Chat);
                var saved = storage.LoadChats().Single(row => row.Chat.Id == manager).Chat;
                Assert.True(saved.IsPaused);
                Assert.Single(saved.WaitingSends);

                await lead.Host.ViewModel.StopGenerationCommand.ExecuteAsync(null);
                Assert.Empty(lead.Chat.WaitingSends);
                await storage.Writer.WhenAllSettled();
            }, storage: storage);
        }

        using var reopened = new ChatStore(path);
        var restored = reopened.LoadChats().Single(row => row.Chat.Id == manager).Chat;
        Assert.Empty(restored.WaitingSends);
        Assert.False(restored.IsPaused);
    }

    [Fact]
    public Task FactoryPause_HoldsUpdates_AndCancelDropsThemWithTheWorkersItPaused() => WithFactoryAsync(["Matching", "Safety"], async team =>
    {
        var lead = team.Lead;
        lead.BeginTurn();
        await team.TellManagerAsync("Safety", "Checked the backups");
        team["Matching"].IsRunning = true;

        await lead.Host.ViewModel.TogglePauseCommand.ExecuteAsync(null);

        Assert.True(lead.Chat.IsPaused);
        Assert.True(team["Matching"].IsPaused);
        Assert.False(team["Safety"].IsPaused);
        Assert.Single(lead.Chat.WaitingSends);
        Assert.Contains("Queued in paused chat", await team.TellManagerAsync("Matching", "Found 12 copies"));
        Assert.Equal(2, lead.Chat.WaitingSends.Count);

        await lead.Host.ViewModel.StopGenerationCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.False(lead.Chat.IsPaused);
        Assert.False(team["Matching"].IsPaused);
        Assert.Empty(lead.Chat.WaitingSends);
        Assert.Empty(lead.Rpc.SentMessages);
    });

    [Fact]
    public Task FactoryResume_RightAfterAPause_FindsEveryoneItPaused()
    {
        var abort = new TaskCompletionSource<AbortResult>();
        return WithFactoryAsync(["Matching"], async team =>
        {
            var lead = team.Lead;
            var worker = team["Matching"];
            var paused = new List<bool>();
            worker.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(Chat.IsPaused))
                    paused.Add(worker.IsPaused);
            };
            lead.BeginTurn();
            worker.IsRunning = true;

            // The page's button pauses, then resumes, before Copilot has stopped the manager's reply.
            var pause = lead.Host.ViewModel.TogglePauseCommand.ExecuteAsync(null);
            await lead.Rpc.AbortReceived.Task.WaitAsync(FactoryTimeout);
            Assert.True(lead.Chat.IsPaused);
            var resume = lead.Host.ViewModel.TogglePauseCommand.ExecuteAsync(null);
            abort.SetResult(new AbortResult { Success = true });
            await Task.WhenAll(pause, resume).WaitAsync(FactoryTimeout);

            Assert.False(lead.Chat.IsPaused);
            Assert.Equal([true, false], paused);
        }, () => new AbortRpc { AbortReply = abort });
    }

    [Fact]
    public Task FactoryResume_ReconnectsAnInterruptedWorker_WithoutAMessageToItsIdleManager() => WithFactoryAsync(["Matching", "Safety"], async team =>
    {
        var worker = await team.OpenAsync("Matching");
        worker.Chat.UnfinishedTurn = UnfinishedChatTurn.Interactive;
        var page = Assert.IsType<FactoryViewModel>(team.Lead.Host.ViewModel.StrategyPage);
        page.RefreshTeam();
        Assert.True(page.NeedsResume);
        Assert.True(page.ShowPauseControl);
        Assert.Equal(Loc.Subagent_StatusInterrupted, page.Status);
        Assert.True(team.Lead.Host.ViewModel.ShowContinuationStatus);
        Assert.Equal("Work interrupted", team.Lead.Host.ViewModel.PauseStatusTitle);
        Assert.Equal(RemoteContinuation.Interrupted,
            RemoteProjector.BuildStatus(worker.Host.DataStore, worker.Host.ViewModel, team.Lead.Chat).Continuation);

        await team.Lead.Host.ViewModel.ResumeChatCommand.ExecuteAsync(null);

        Assert.Null(team.Lead.Host.ViewModel.PauseError);
        Assert.Equal(1, worker.Rpc.EmptyBatchCount);
        Assert.True(worker.Chat.IsRunning);
        Assert.Equal(RemoteContinuation.None,
            RemoteProjector.BuildStatus(worker.Host.DataStore, worker.Host.ViewModel, team.Lead.Chat).Continuation);
        Assert.False(team.Lead.Chat.IsRunning);
        Assert.Empty(team.Lead.Chat.Messages);
    });

    private static async Task WithFactoryAsync(string[] workers, Func<FactoryTeam, Task> test, Func<AbortRpc>? managerSession = null,
        ChatStore? storage = null)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            Loc.Load("en");
            await TestCopilot.Shared.ConnectAsync();
            var manager = new Chat { Title = "Photo Studio" };
            var store = DeferredSendHost.CreateStore(manager, storage);
            store.Data.Settings.SuggestFollowUps = false;
            store.Data.Chats.AddRange(workers.Select(title => new Chat { Title = title, ParentChatId = manager.Id }));
            store.SetFactory(manager, new FactoryState("Find any photo")
            {
                WorkerIds = store.GetSubChats(manager.Id).Select(chat => chat.Id).ToArray()
            });
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry, static (surface, chat) =>
            {
                surface.CurrentChat = chat;
                return Task.CompletedTask;
            });
            using var team = new FactoryTeam(store, sessions);
            await team.OpenAsync(manager.Title, managerSession?.Invoke());
            await test(team);
        }, CancellationToken.None);
    }

    /// <summary>A Factory whose open chats each have a scripted session.</summary>
    private sealed class FactoryTeam(DataStore store, ChatSessionStore sessions) : IDisposable
    {
        private readonly List<FactoryMember> _open = [];

        public FactoryMember Lead => _open[0];
        public FactoryService Factory => Assert.IsType<FactoryService>(sessions.Strategies[FactoryService.Definition]);

        public Chat this[string title] => store.Data.Chats.Single(chat => chat.Title == title);

        public async Task<FactoryMember> OpenAsync(string title, AbortRpc? session = null)
        {
            var host = new DeferredSendHost(await sessions.AcquireChatAsync(this[title]), this[title]);
            var member = new FactoryMember(host, session ?? new AbortRpc(), sessions.ChatEvents);
            _open.Add(member);
            return member;
        }

        public Task<string> TellManagerAsync(string worker, string message) => Factory.ManageTeamAsync(
            this[worker], "queue", "manager", message);

        public Task<string?> ResumeAsync(Chat chat) => sessions.SetChatPausedAsync(chat, false);

        public void Dispose()
        {
            foreach (var member in _open)
            {
                sessions.Release(member.Host.ViewModel);
                member.Rpc.Dispose();
            }
        }
    }

    private sealed class FactoryMember
    {
        private int _echoed;

        public FactoryMember(DeferredSendHost host, AbortRpc session, ChatEventHub events)
        {
            Host = host;
            Rpc = session;
            Host.AttachSession(Rpc, subscribe: true);
            events.AttentionRaised += attention =>
            {
                if (attention.ChatId == Chat.Id && attention.Kind == ChatAttentionKind.Reply)
                    Replies.Add(attention.Text);
            };
        }

        public DeferredSendHost Host { get; }
        public AbortRpc Rpc { get; }
        public Chat Chat => Host.Chat;

        /// <summary>The replies the user was told about.</summary>
        public List<string> Replies { get; } = [];

        public IEnumerable<T> Items<T>() where T : TranscriptItem
            => Host.ViewModel.TranscriptTurns.SelectMany(turn => turn.Items).OfType<T>();

        public void BeginTurn()
        {
            Host.PrepareFreshTurn();
            Host.MarkRuntimeBusy();
        }

        /// <summary>The session takes the message it was sent, if any, and the model gets to work.</summary>
        public void StartAnswering(string turnId)
        {
            if (_echoed < Rpc.SendCount)
            {
                Rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = "" } });
                _echoed = Rpc.SendCount;
            }
            Rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = turnId } });
        }

        /// <summary>The model answers, and is done with its turn.</summary>
        public void Answer(string text)
        {
            StartAnswering(text);
            Rpc.Emit(new AssistantMessageEvent { Data = new AssistantMessageData { MessageId = Guid.NewGuid().ToString(), Content = text, Phase = "final_answer" } });
            Rpc.Emit(new AssistantTurnEndEvent { Data = new AssistantTurnEndData { TurnId = text } });
            Rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Dispatcher.UIThread.RunJobs();
            if (!Host.Runtime.IsBusy)
                Rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            Dispatcher.UIThread.RunJobs();
        }
    }
}
