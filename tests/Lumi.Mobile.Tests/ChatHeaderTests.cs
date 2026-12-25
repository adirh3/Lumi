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

    [Fact]
    public async Task TheContextIsAskedForAgainOnlyWhileThePcIsStillReadingIt()
    {
        var pc = new Pc { Context = new() { IsBusy = true } };
        var chat = Open(pc);
        chat.IsContextSheetOpen = true;
        await Until(() => pc.Asked.Count >= 2);
        Assert.True(chat.Header.IsContextPanelBusy);

        pc.Context = new() { CurrentTokens = 50, TokenLimit = 200, ConversationTokens = 50 };
        await Until(() => chat.Header.HasContextBreakdown);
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

    private sealed class Pc : IRemoteCommandSink, IRemoteChatDetailsSink
    {
        /// <summary>Each part that was asked for, with the tasks shown open.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<(string Part, string Open)> Asked { get; } = [];
        public RemoteContextWindow? Context { get; set; }
        public TaskCompletionSource? Late { get; set; }
        public bool IsHeld { get; private set; }
        public bool SupportsChatHeader => true;

        public async Task<RemoteChatDetails?> GetChatDetailsAsync(
            Guid chatId, string part, bool refresh, IReadOnlyCollection<string> openTasks, CancellationToken cancellationToken)
        {
            Asked.Enqueue((part, string.Join(',', openTasks)));
            if (Late is { } late)
            {
                IsHeld = true;
                await late.Task;
            }
            return new RemoteChatDetails
            {
                ChatId = chatId,
                Context = Context,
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

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) => Task.FromResult(new RemoteCommandResult { Ok = true });
        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) => throw new NotSupportedException();
    }
}