using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>What a chat's header asks of the PC, and when: only for what is open, and only for the chat that is.</summary>
[Collection("Headless mobile UI")]
public sealed class ChatHeaderTests : IDisposable
{
    private readonly TimeSpan _askAgainAfter = ChatHeaderViewModel.AskAgainAfter;

    public ChatHeaderTests() => ChatHeaderViewModel.AskAgainAfter = TimeSpan.FromMilliseconds(10);

    public void Dispose() => ChatHeaderViewModel.AskAgainAfter = _askAgainAfter;

    [Fact]
    public async Task WhatRunsIsAskedForOnlyWhileItsCardIsOpen()
    {
        var pc = new Pc();
        var chat = Open(pc);
        Assert.Empty(pc.Asked);

        chat.IsRunningSheetOpen = true;
        await Until(() => pc.Asked.Count >= 3);
        Assert.All(pc.Asked, static asked => Assert.Equal((RemoteChatDetails.RunningPart, ""), asked));
        // A command's output comes once its row is open, and no longer than that.
        var command = chat.Header.RunningSessionActivities[0];
        command.ActivateCommand.Execute(null);
        await Until(() => command.Output is not null);
        command.ActivateCommand.Execute(null);
        pc.Asked.Clear();
        await Until(() => pc.Asked.Count >= 2);
        Assert.All(pc.Asked, static asked => Assert.Equal("", asked.Open));

        chat.IsRunningSheetOpen = false;
        pc.Asked.Clear();
        await Task.Delay(100);
        Assert.Empty(pc.Asked);
    }

    /// <summary>With the phone locked or another app in front nobody sees the card, so it asks for nothing until the app is back.</summary>
    [Fact]
    public async Task AnOpenCardRestsWhileTheAppIsAway()
    {
        var pc = new Pc();
        var chat = Open(pc);
        chat.IsRunningSheetOpen = true;
        await Until(() => pc.Asked.Count >= 2);

        chat.Header.SetAppActive(false);
        pc.Asked.Clear();
        await Task.Delay(100);
        Assert.Empty(pc.Asked);
        chat.Header.SetAppActive(true);
        await Until(() => pc.Asked.Count >= 2);

        // Closed while the app was away, it stays quiet.
        chat.Header.SetAppActive(false);
        chat.IsRunningSheetOpen = false;
        chat.Header.SetAppActive(true);
        pc.Asked.Clear();
        await Task.Delay(100);
        Assert.Empty(pc.Asked);
    }

    /// <summary>A connection that starts anew takes what was being read with it. The card is still open, so it asks again.</summary>
    [Fact]
    public async Task ACardWhoseReadWasLostAsksAgain()
    {
        var pc = new Pc();
        var chat = Open(pc);
        chat.IsRunningSheetOpen = true;
        await Until(() => pc.Asked.Count >= 2);

        await FailAsync(new OperationCanceledException());
        pc.Asked.Clear();
        await Until(() => pc.Asked.Count >= 2);

        // Once the app closes there is nobody left to ask.
        await FailAsync(new ObjectDisposedException("shell"));
        pc.Asked.Clear();
        await Task.Delay(100);
        Assert.Empty(pc.Asked);

        async Task FailAsync(Exception failure)
        {
            pc.Failure = failure;
            await Until(() => pc.Failure is null);
        }
    }

    /// <summary>
    /// What was asked before the connection went may never have come, and files may have changed since. Each status says that
    /// the chat works in a repository, but only the first asks.
    /// </summary>
    [Fact]
    public async Task ADesktopsWindowAsksAgainWhereAChatWorksOnceThePcIsBack()
    {
        var project = Guid.NewGuid();
        var pc = new Pc { ShowsLikePc = true, Failure = new OperationCanceledException() };
        var chat = new MobileChatViewModel(pc) { IsConnected = true };
        chat.ApplyLibraryCatalogs(new RemoteLibrary { Projects = [new() { Id = project, Name = "Lumi", IsCodingProject = true }] });
        chat.Reset(Guid.NewGuid(), "Chat");
        Tell();
        Tell();
        await Until(() => pc.Failure is null);
        Assert.Single(pc.Asked);
        Assert.False(chat.Header.ShowHeaderCheckout);

        chat.IsConnected = false;
        chat.IsConnected = true;
        Tell();
        Tell();
        await Until(() => chat.Header.ShowHeaderCheckout);
        Assert.Equal("main", chat.Header.GitBranchLabel);
        Assert.Equal(2, pc.Asked.Count);

        void Tell() => chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId, ProjectId = project, ProjectName = "Lumi" });
    }

    [Fact]
    public async Task MovingAnOpenChatReplacesItsCheckoutAndIgnoresTheOldRead()
    {
        var first = new RemoteProject { Id = Guid.NewGuid(), Name = "First", IsCodingProject = true };
        var second = new RemoteProject { Id = Guid.NewGuid(), Name = "Second", IsCodingProject = true };
        var pc = new Pc { ShowsLikePc = true };
        var chat = new MobileChatViewModel(pc) { IsConnected = true };
        chat.ApplyLibraryCatalogs(new RemoteLibrary { Projects = [first, second] });
        chat.Reset(Guid.NewGuid(), "Chat");
        Tell(first);
        Assert.Equal("main", chat.Header.GitBranchLabel);
        var late = pc.Late = new TaskCompletionSource();
        var oldRead = chat.Header.RefreshGitStatusAsync();
        pc.Late = null;
        pc.Branch = "feature";
        Tell(second);
        Tell(second);
        late.SetResult();
        await oldRead;
        Assert.Equal("feature", chat.Header.GitBranchLabel);
        Assert.Equal(3, pc.Asked.Count);

        Tell(null);
        Assert.False(chat.Header.ShowHeaderCheckout);
        Assert.Equal(3, pc.Asked.Count);

        void Tell(RemoteProject? project) => chat.ApplyStatus(new RemoteChatStatus
        {
            ChatId = chat.ChatId, ProjectId = project?.Id, ProjectName = project?.Name
        });
    }

    [Fact]
    public async Task TheContextIsAskedForAgainOnlyWhileThePcIsStillReadingIt()
    {
        var pc = new Pc { Context = new() { IsBusy = true } };
        var chat = Open(pc);
        chat.IsContextSheetOpen = true;
        await Until(() => pc.Asked.Count >= 2);
        Assert.True(chat.Header.IsContextPanelBusy);

        pc.Context = new() { CurrentTokens = 50, TokenLimit = 200, ConversationTokens = 50 };
        await Until(() => chat.Header is { HasContextBreakdown: true, IsContextPanelBusy: false });
        Assert.Equal(25, chat.Header.ContextUsagePercent);
        pc.Asked.Clear();
        await Task.Delay(100);
        Assert.Empty(pc.Asked);
    }

    [Fact]
    public async Task AnotherChatShowsNothingOfTheLastOne()
    {
        var pc = new Pc { Context = new() { CurrentTokens = 50, TokenLimit = 200, ConversationTokens = 50 } };
        var chat = Open(pc);
        chat.IsContextSheetOpen = true;
        chat.IsRunningSheetOpen = true;
        await Until(() => chat.Header is { HasContextBreakdown: true, HasRunningSessionActivities: true });

        // An answer about the last chat can still be on its way when another opens.
        var late = pc.Late = new TaskCompletionSource();
        await Until(() => pc.IsHeld);
        chat.Reset(Guid.NewGuid(), "Another");
        late.SetResult();
        await Task.Delay(50);

        Assert.False(chat.Header.HasContextBreakdown);
        Assert.False(chat.Header.HasRunningSessionActivities);
        Assert.False(chat.Header.ShowHeaderRunning);
    }

    [Fact]
    public async Task AnOpenContextCardReadsTheNewCountsAfterCompaction()
    {
        var pc = new Pc { Context = new() { CanCompact = true }, Compaction = new() };
        var chat = Open(pc);
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId });
        chat.IsContextSheetOpen = true;
        var compacting = chat.Header.CompactContextCommand.ExecuteAsync(null);
        pc.Context = new() { CurrentTokens = 20, TokenLimit = 100 };
        pc.Compaction.SetResult(new RemoteCommandResult { Ok = true });
        await compacting;
        await Until(() => chat.Header.ContextUsagePercent == 20);
        Assert.False(chat.Header.IsContextPanelBusy);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ALateCompactionLeavesAClosedCardAndTheNextChatAlone(bool changeChat, bool accepted)
    {
        var pc = new Pc { Context = new() { CanCompact = true }, Compaction = new() };
        var chat = Open(pc);
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId });
        chat.IsContextSheetOpen = true;
        Assert.True(chat.Header.CanCompactContext);
        var compacting = chat.Header.CompactContextCommand.ExecuteAsync(null);
        Assert.True(chat.Header.IsContextPanelBusy);
        chat.IsContextSheetOpen = false;
        if (changeChat)
            chat.Reset(Guid.NewGuid(), "Another");
        pc.Asked.Clear();
        pc.Compaction.SetResult(new RemoteCommandResult { Ok = accepted, Error = accepted ? null : "Too late" });
        await compacting;
        await Task.Delay(100);

        Assert.Empty(pc.Asked);
        Assert.Null(chat.Header.ContextDetailsError);
    }

    [Fact]
    public void PauseFollowsTheRuntimeOfTheWorkingChat()
    {
        var chat = Open(new Pc());
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId, IsBusy = true, Model = "gpt-6-luna" });
        Assert.True(chat.CanPauseChat);
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId, IsBusy = true, Model = "agent:local:pro" });
        Assert.True(chat.IsWorking);
        Assert.False(chat.CanPauseChat);
        // A change to My Lumi's model is for the next message.
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId, IsBusy = true, Model = "gpt-6-luna", RuntimeCanPause = false });
        Assert.False(chat.CanPauseChat);
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId, IsBusy = true, Model = "agent:local:pro", RuntimeCanPause = true });
        Assert.True(chat.CanPauseChat);
    }

    /// <summary>A pause holds the work on the PC: nothing is on its way, so nothing says so and there is nothing to stop.</summary>
    [Theory]
    [InlineData(RemoteContinuation.Pausing, true)]
    [InlineData(RemoteContinuation.Paused, true)]
    [InlineData(RemoteContinuation.Resuming, false)]
    public void AHeldChatIsNotWorking(RemoteContinuation held, bool isPaused)
    {
        var chat = Open(new Pc());
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId, IsBusy = true, IsStreaming = true });
        Assert.True(chat.IsWorking);

        chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId, IsBusy = true, IsPaused = isPaused, Continuation = held });
        Assert.False(chat.IsWorking);
        Assert.False(chat.ShowThinking);
        Assert.True(chat.ShowContinuationStatus);

        // Moving to another model pauses the turn for a moment, and Lumi keeps working through it.
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId, IsPaused = true, ModelSwitch = RemoteModelSwitchState.Switching });
        Assert.True(chat.IsWorking);
    }

    private static MobileChatViewModel Open(Pc pc)
    {
        var chat = new MobileChatViewModel(pc);
        chat.Reset(Guid.NewGuid(), "Chat");
        chat.ApplyStatus(new RemoteChatStatus
        {
            ChatId = chat.ChatId, IsSessionActive = true, Running = new(TaskCount: 1, AgentCount: 0, HasCommands: true, Faces: null)
        });
        return chat;
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(10); !condition(); await Task.Delay(5))
            Assert.True(DateTime.UtcNow < deadline, "It never happened.");
    }

    private sealed class Pc : IRemoteCommandSink, IRemoteChatDetailsSink, IRemoteActivityDetailSink
    {
        public Task<RemoteActivityDetails?> GetActivityDetailsAsync(Guid chatId, string cardId, string? stepId) =>
            Task.FromResult<RemoteActivityDetails?>(null);

        /// <summary>Each part that was asked for, with the tasks shown open.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<(string Part, string Open)> Asked { get; } = [];
        public RemoteContextWindow? Context { get; set; }
        public TaskCompletionSource<RemoteCommandResult>? Compaction { get; init; }
        public TaskCompletionSource? Late { get; set; }
        public bool IsHeld { get; private set; }

        /// <summary>What the next read ends with.</summary>
        public Exception? Failure { get; set; }
        public bool ShowsLikePc { get; init; }
        public string Branch { get; set; } = "main";
        public bool SupportsChatHeader => true;

        public async Task<RemoteChatDetails?> GetChatDetailsAsync(
            Guid chatId, string part, bool refresh, IReadOnlyCollection<string> openTasks, CancellationToken cancellationToken)
        {
            Asked.Enqueue((part, string.Join(',', openTasks)));
            if (Failure is { } failure)
            {
                Failure = null;
                throw failure;
            }
            var branch = Branch;
            if (Late is { } late)
            {
                IsHeld = true;
                await late.Task;
            }
            return new RemoteChatDetails
            {
                ChatId = chatId,
                Context = Context,
                Checkout = part == RemoteChatDetails.CheckoutPart ? new() { Branch = branch } : null,
                Running =
                [
                    new()
                    {
                        Id = "server", Title = "Preview", HasOutput = true, StartedAt = DateTimeOffset.UtcNow,
                        Output = openTasks.Contains("server") ? "Listening" : null
                    }
                ]
            };
        }

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            command.Action == RemoteProtocol.Actions.CompactContext && Compaction is not null
                ? Compaction.Task : Task.FromResult(new RemoteCommandResult { Ok = true });
        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) => throw new NotSupportedException();
    }
}