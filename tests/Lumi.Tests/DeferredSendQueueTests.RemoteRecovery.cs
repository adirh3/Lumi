using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.ViewModels;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.Services.Storage;
using Lumi.UI;
using Lumi.ViewModels;
using Microsoft.Copilot;
using Xunit;

namespace Lumi.Tests;

public sealed partial class DeferredSendQueueTests
{
    [Theory]
    [InlineData("answer")]
    [InlineData("finished")]
    [InlineData("running")]
    [InlineData("stored")]
    public Task DelayedRetryLeavesNewerWorkAndSavedHistoryAlone(string newer) => WithRemoteChatAsync(async (host, storage, rpc, remote) =>
    {
        AddFailedTurn(host);
        await host.DataStore.SaveChatAsync(host.Chat);
        remote.TryAgain();
        if (newer != "answer")
            host.Chat.Messages.Add(new ChatMessage { Role = "user", Content = "Newer request" });
        if (newer == "running")
        {
            host.MarkRuntimeBusy();
            host.PrepareFreshTurn();
            host.ApplyDisplayedRuntimeState();
        }
        else
            host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Newer answer" });
        await host.DataStore.SaveChatAsync(host.Chat);
        var saved = await storage.ReadAllAsync(host.Chat.Id);
        if (newer == "stored")
        {
            Assert.True(host.DataStore.TryRollTail(host.Chat, 2));
            await host.ViewModel.TranscriptHistory.LoadAsync(host.Chat, null, CancellationToken.None);
            host.RebuildTranscript();
            host.ViewModel.RebuildTranscriptAndHistory();
            Assert.True(host.ViewModel.HasTranscriptHistory);
        }

        var result = await remote.DeliverAsync();
        Assert.False(result.Ok);
        Assert.Equal(0, rpc.AbortCount + rpc.SendCount);
        Assert.Empty(rpc.RewindEventIds);
        Assert.Equal(newer == "running", host.ViewModel.IsBusy);
        await host.DataStore.SaveChatAsync(host.Chat);
        Assert.Equal(saved.Select(m => (m.Id, m.Content)), (await storage.ReadAllAsync(host.Chat.Id)).Select(m => (m.Id, m.Content)));
    });

    [Fact]
    public Task CurrentRemoteRetryUsesTheSameSessionWithoutEditingThePartialAnswer() => WithRemoteChatAsync(async (host, storage, rpc, remote) =>
    {
        AddFailedTurn(host, partial: true);
        host.ViewModel.PromptText = "An unsent draft";
        await host.DataStore.SaveChatAsync(host.Chat);
        var ids = host.Chat.Messages.Select(m => m.Id).ToList();
        remote.TryAgain();
        var result = await remote.DeliverAsync();
        Assert.True(result.Ok, result.Error);
        await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, rpc.AbortCount);
        Assert.Empty(rpc.RewindEventIds);
        Assert.Contains("Try again", Assert.Single(rpc.SentMessages).GetProperty("prompt").GetString());
        Assert.Equal(ids, host.Chat.Messages.Select(m => m.Id));
        Assert.Equal(ids, (await storage.ReadAllAsync(host.Chat.Id)).Select(m => m.Id));
        Assert.Equal("An unsent draft", host.ViewModel.PromptText);

        rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = "Try again" } });
        rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "retry" } });
        rpc.Emit(new AssistantMessageEvent { Data = new AssistantMessageData { MessageId = "answer", Content = "Continued" } });
        rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
        rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
        Dispatcher.UIThread.RunJobs();
        Assert.False(host.ViewModel.IsBusy);
        Assert.Equal("Continued", host.Chat.Messages.Last().Content);
        Assert.Equal(ids, host.Chat.Messages.Take(ids.Count).Select(m => m.Id));
    });

    [Fact]
    public Task ASecondDevicesLateRetryCannotRestartAStoppedAttempt() => WithRemoteChatAsync(async (host, storage, rpc, remote) =>
    {
        AddFailedTurn(host);
        var failure = host.Chat.Messages[^1];
        var delayed = remote.AnotherClient();
        remote.TryAgain();
        delayed.TryAgain();

        Assert.True((await remote.DeliverAsync()).Ok);
        await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(await host.StopGenerationAsync());
        Assert.False(host.ViewModel.IsChatBusyForSend(host.Chat.Id));
        Assert.Same(failure, host.Chat.Messages[^1]);
        Assert.False(Assert.Single(remote.Open().Turns.SelectMany(t => t.Items).OfType<ErrorItemViewModel>()).ShowRetryButton);
        Assert.False((await delayed.DeliverAsync()).Ok);
        Assert.Equal(1, rpc.SendCount);
        await host.DataStore.SaveChatAsync(host.Chat);
        Assert.Equal(failure.Id, Assert.Single(storage.LoadChats()).Chat.LastRetriedErrorId);
    });

    [Fact]
    public async Task RemoteRetryAcknowledgesTheTurnBeforeTheRuntimeAnswers()
    {
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await WithRemoteChatAsync(async (host, _, rpc, remote) =>
        {
            AddFailedTurn(host);
            remote.TryAgain();
            var delivery = remote.DeliverAsync();
            try
            {
                await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True((await delivery.WaitAsync(TimeSpan.FromSeconds(5))).Ok);
                Assert.True(host.ViewModel.IsBusy);
            }
            finally
            {
                reply.TrySetResult();
            }
        }, firstSendReply: reply.Task);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CancelTaskDiscardsASettledPauseWithoutResumingIt(bool restored) => WithRemoteChatAsync(async (host, storage, rpc, remote) =>
    {
        if (!restored)
            await PauseAsync(host);
        Assert.False(host.ViewModel.IsChatBusy(host.Chat.Id));
        Assert.True(host.Chat.IsPaused && host.Chat.PauseNeedsContinuation);
        var cancel = remote.CancelTask();
        var result = await remote.DeliverAsync();
        await cancel;
        Assert.True(result.Ok, result.Error);
        Assert.False(host.Chat.IsPaused || host.Chat.PauseNeedsContinuation || host.ViewModel.ShowContinuationStatus);
        Assert.False(rpc.DrainPaused);
        Assert.Equal(0, rpc.EmptyBatchCount + rpc.SendCount);
        await host.DataStore.SaveChatAsync(host.Chat);
        var saved = Assert.Single(storage.LoadChats()).Chat;
        Assert.False(saved.IsPaused || saved.PauseNeedsContinuation);
    }, restored);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DelayedCancelCannotStopAnotherTurnOrALaterPause(bool pauseAgain) => WithRemoteChatAsync(async (host, _, rpc, remote) =>
    {
        await PauseAsync(host);
        var cancel = remote.CancelTask();
        await host.ViewModel.StopGenerationCommand.ExecuteAsync(null);
        await host.SendCoreAsync("Different work");
        if (pauseAgain)
            Assert.Null(await host.ViewModel.TrySetChatPausedAsync(host.Chat, true));
        var aborts = rpc.AbortCount;
        var result = await remote.DeliverAsync();
        await cancel;
        Assert.False(result.Ok);
        Assert.Equal(aborts, rpc.AbortCount);
        Assert.Equal(pauseAgain, host.Chat.IsPaused);
        Assert.Equal(!pauseAgain, host.ViewModel.IsBusy);
    });

    private static void AddFailedTurn(DeferredSendHost host, bool partial = false)
    {
        host.Chat.Messages.Add(new ChatMessage { Role = "user", Content = "First prompt" });
        if (partial)
            host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Partial answer" });
        var error = new ChatMessage { Role = "error", Content = "Interrupted", FailureDisposition = SessionFailureDisposition.RetrySameSession };
        host.Chat.Messages.Add(error);
        host.RebuildTranscript();
    }

    private static async Task PauseAsync(DeferredSendHost host)
    {
        host.Chat.Messages.Add(new ChatMessage { Role = "user", Content = "Pause this" });
        host.MarkRuntimeBusy();
        host.PrepareFreshTurn();
        host.ApplyDisplayedRuntimeState();
        Assert.Null(await host.ViewModel.TrySetChatPausedAsync(host.Chat, true));
        Assert.False(host.Chat.IsPausePending);
    }

    private static async Task WithRemoteChatAsync(Func<DeferredSendHost, ChatStore, AbortRpc, HeldAction, Task> exercise,
        bool restored = false, Task? firstSendReply = null)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            var path = Path.Combine(TestProfile.Root, $"remote-recovery-{Guid.NewGuid():N}.db");
            if (restored)
            {
                using var original = new ChatStore(path);
                using var previous = DeferredSendHost.Create(storage: original);
                using var session = new AbortRpc();
                previous.AttachSession(session);
                previous.DataStore.Data.Settings.AutoSaveChats = true;
                await PauseAsync(previous);
                await previous.DataStore.SaveChatAsync(previous.Chat);
            }
            using var storage = new ChatStore(path);
            using var host = DeferredSendHost.Create(restored ? Assert.Single(storage.LoadChats()).Chat : null, storage);
            host.DataStore.Data.Settings.AutoSaveChats = true;
            if (restored)
                await host.ViewModel.LoadChatAsync(host.Chat);
            using var rpc = new AbortRpc(sessionId: host.Chat.CopilotSessionId) { FirstSendReply = firstSendReply };
            host.AttachSession(rpc, subscribe: true);
            using var main = new MainViewModel(host.DataStore, TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            main.ChatSurfaceRegistry.Attach(host.ViewModel);
            await exercise(host, storage, rpc, new HeldAction(host, new RemoteCommandRouter(host.DataStore, main)));
        }, CancellationToken.None);
    }

    private sealed class HeldAction(DeferredSendHost host, RemoteCommandRouter router) : IRemoteCommandSink
    {
        private readonly TaskCompletionSource<RemoteCommandResult> _reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private RemoteCommand? _command;
        public bool SupportsMessageEditing => true;

        public HeldAction AnotherClient() => new(host, router);

        public MobileChatViewModel Open()
        {
            var chat = host.Chat;
            var client = new MobileChatViewModel(this);
            client.Reset(chat.Id, chat.Title);
            var transcript = RemoteProjector.BuildTranscript(chat, chat.Messages,
                RemoteProjector.BuildStatus(host.DataStore, host.ViewModel, chat), true, true, 1,
                compact: true, workCards: new RemoteWorkCards(host.DataStore));
            var type = RemoteJsonContext.Default.RemoteTranscript;
            client.ApplyTranscript(JsonSerializer.Deserialize(JsonSerializer.Serialize(transcript, type), type)!);
            return client;
        }

        public void TryAgain()
        {
            var item = Assert.Single(Open().Turns.SelectMany(t => t.Items).OfType<ErrorItemViewModel>());
            Assert.True(item.ShowRetryButton);
            item.RetryCommand!.Execute(null);
        }

        public Task CancelTask()
        {
            IContinuation bar = Open();
            Assert.True(bar.ShowContinuationStatus && bar.IsPaused);
            return ((IAsyncRelayCommand)bar.StopGenerationCommand).ExecuteAsync(null);
        }

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            _command = command;
            return _reply.Task;
        }

        public async Task<RemoteCommandResult> DeliverAsync()
        {
            var response = await router.ExecuteAsync(Assert.IsType<RemoteCommand>(_command), CancellationToken.None);
            _reply.SetResult(response);
            return response;
        }

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) => throw new NotSupportedException();
    }
}
