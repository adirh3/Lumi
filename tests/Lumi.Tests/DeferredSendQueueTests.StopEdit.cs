using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using StreamJsonRpc;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// Editing the message whose turn Stop interrupted. Lumi sends each message with its own ID (ClientTurnId),
/// which Copilot keeps on the message's <c>user.message</c> event: the edit finds the stopped turn by it, not by
/// counting turns, and goes back in the same session, also after the chat was left and shown again. A message
/// Lumi never handed to Copilot has nothing to go back past; a session that can't confirm the turn, or another
/// chat shown meanwhile, keeps the edit unsent and the chat as it was; and a Stop while the edit reconnects
/// stays a stop.
/// </summary>
public sealed partial class DeferredSendQueueTests
{
    [Fact]
    public async Task EditAfterStopBeforeHandOff_SendsInTheSameSessionWithoutRewinding()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            var preparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var rpc = new AbortRpc { RunPreparation = preparation.Task };
            host.AttachSession(rpc);
            var stopped = await StopResearchBeforeHandOffAsync(host, rpc, preparation, "Compare the sources");

            await SendEditAsync(host, stopped, "Compare the two newest sources");

            var sent = Assert.Single(rpc.SentMessages);
            var prompt = sent.GetProperty("prompt").GetString();
            Assert.Contains("Compare the two newest sources", prompt);
            Assert.DoesNotContain("The user edited an earlier message", prompt);
            var edit = Assert.Single(host.Chat.Messages, message => message.Role == "user");
            Assert.Equal(SentTurn.IdOf(edit.Id), sent.GetProperty("clientTurnId").GetString());
            // The session never had the message, so there is nothing in it to check or go back past.
            Assert.Equal(0, rpc.ListRewindPointsCount);
            Assert.Empty(rpc.RewindEventIds);
            Assert.Equal(0, rpc.DestroyCount);
            Assert.Equal(rpc.Session.SessionId, host.Chat.CopilotSessionId);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EditAfterStopBeforeHandOff_KeepsTheEditAndTheChat_WhenTheSessionCantBeResumed()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            var preparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var rpc = new AbortRpc { RunPreparation = preparation.Task };
            host.AttachSession(rpc);
            var stopped = await StopResearchBeforeHandOffAsync(host, rpc, preparation, "Compare the sources");
            var sessionId = host.Chat.CopilotSessionId;
            // The chat lets go of its session (as a reconnect does), and Copilot can't resume it now.
            host.ReleaseSessionResources();

            await SendEditAsync(host, stopped, "Compare the two newest sources", TimeSpan.FromSeconds(60));

            Assert.Equal(0, rpc.SendCount);
            Assert.Equal([stopped], host.Chat.Messages.Where(static message => message.Role == "user"));
            Assert.Equal("Compare the sources", stopped.Content);
            Assert.True(host.ViewModel.IsEditingMessage);
            Assert.Equal("Compare the two newest sources", host.ViewModel.PromptText);
            Assert.Equal(Loc.Get("Chat_EditHistoryUnconfirmed"), host.ViewModel.StatusText);
            Assert.Equal(sessionId, host.Chat.CopilotSessionId);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EditAfterStop_LeavesTheTurnToTheUsualEdit_WhenTheChatsSessionChangedBeforeTheHandOff()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            var preparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var rpc = new AbortRpc { RunPreparation = preparation.Task };
            host.AttachSession(rpc);
            var stopped = await StopResearchBeforeHandOffAsync(host, rpc, preparation, "Compare the sources");

            // A session set up in place of the chat's before the message was handed off (one that couldn't be
            // resumed, say) holds none of the chat's turns, so sending the edit there alone would lose them.
            using var replacement = new AbortRpc();
            host.AttachSession(replacement);
            Assert.Null(await host.SettleStoppedTurnEditAsync(stopped));

            host.AttachSession(rpc);
            Assert.Equal(StoppedTurnRewind.Unrecorded, (await host.SettleStoppedTurnEditAsync(stopped))?.Outcome);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EditAfterStop_RewindsTheStoppedTurnByItsId_InASessionRebuiltFromAReplay()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc { BusyRewindPointLists = 1 };
            host.AttachSession(rpc);
            for (var turn = 1; turn <= 3; turn++)
            {
                host.Chat.Messages.Add(new ChatMessage { Role = "user", Content = $"Earlier request {turn}" });
                host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = $"Earlier answer {turn}" });
            }
            host.RebuildTranscript();
            var (stopped, stoppedTurnId) = await SendThenStopAsync(host, rpc, "Draft the plan");

            // The session was rebuilt from a replay, so it holds the three earlier turns as one message and
            // counting turns can't find the stopped one; its ID can.
            var stoppedEvent = Guid.NewGuid();
            rpc.EventsSource = () => new
            {
                events = new[]
                {
                    RecordedUserMessage(Guid.NewGuid(), "Earlier request 1 ... Earlier answer 3"),
                    RecordedUserMessage(stoppedEvent, "Draft the plan", stoppedTurnId),
                }
            };

            await SendEditAsync(host, stopped, "Draft the plan in two steps");

            Assert.Equal([stoppedEvent.ToString()], rpc.RewindEventIds);
            Assert.Equal(2, rpc.ListRewindPointsCount);
            Assert.Equal(2, rpc.SendCount);
            var edit = host.Chat.Messages[^1];
            Assert.Equal("Draft the plan in two steps", edit.Content);
            Assert.Equal(7, host.Chat.Messages.Count);
            var resent = rpc.SentMessages[1];
            Assert.Contains("Draft the plan in two steps", resent.GetProperty("prompt").GetString());
            Assert.DoesNotContain("Earlier request", resent.GetProperty("prompt").GetString());
            Assert.Equal(SentTurn.IdOf(edit.Id), resent.GetProperty("clientTurnId").GetString());
            Assert.Equal(0, rpc.DestroyCount);
            Assert.Equal(rpc.Session.SessionId, host.Chat.CopilotSessionId);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EditAfterStop_FindsTheStoppedTurnByItsId_AfterAnotherChatWasShown()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc);
            host.Chat.Messages.Add(new ChatMessage { Role = "user", Content = "Earlier request" });
            host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Earlier answer" });
            host.RebuildTranscript();
            var (stopped, stoppedTurnId) = await SendThenStopAsync(host, rpc, "Draft the plan");

            // Showing another chat lets go of this idle chat's state and its session.
            var other = new Chat { Title = "other" };
            host.DataStore.Data.Chats.Add(other);
            await host.ViewModel.LoadChatAsync(other);
            await host.ViewModel.LoadChatAsync(host.Chat);
            Assert.Null(host.CachedSession);

            // The session comes back as Copilot kept it, with a silent "Try again" the chat doesn't show, so
            // counting turns would land on that instead of the stopped message.
            using var resumed = new AbortRpc(sessionId: rpc.Session.SessionId);
            var stoppedEvent = Guid.NewGuid();
            resumed.EventsSource = () => new
            {
                events = new[]
                {
                    RecordedUserMessage(Guid.NewGuid(), "Earlier request"),
                    RecordedUserMessage(Guid.NewGuid(), "Try again"),
                    RecordedUserMessage(stoppedEvent, "Draft the plan", stoppedTurnId),
                }
            };
            host.AttachSession(resumed);

            await SendEditAsync(host, stopped, "Draft the plan in two steps");

            Assert.Equal([stoppedEvent.ToString()], resumed.RewindEventIds);
            var resent = Assert.Single(resumed.SentMessages);
            Assert.Contains("Draft the plan in two steps", resent.GetProperty("prompt").GetString());
            Assert.Equal(rpc.Session.SessionId, host.Chat.CopilotSessionId);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditAfterStop_KeepsTheEditAndTheChat_WhenTheSessionCantConfirmTheStoppedTurn(bool recordedTwice)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc);
            var (stopped, stoppedTurnId) = await SendThenStopAsync(host, rpc, "Draft the plan");
            var partial = new ChatMessage { Role = "assistant", Content = "A partial answer" };
            host.Chat.Messages.Add(partial);
            host.RebuildTranscript();
            rpc.EventsSource = recordedTwice
                ? () => new
                {
                    events = new[]
                    {
                        RecordedUserMessage(Guid.NewGuid(), "Draft the plan", stoppedTurnId),
                        RecordedUserMessage(Guid.NewGuid(), "Draft the plan", stoppedTurnId),
                    }
                }
                : () => throw new InvalidOperationException("Copilot couldn't read the session.");

            await SendEditAsync(host, stopped, "Draft the plan in two steps");

            Assert.Empty(rpc.RewindEventIds);
            Assert.Equal(1, rpc.SendCount);
            Assert.Equal([stopped, partial], host.Chat.Messages);
            // The edit was made in a copy, so the chat's message says what was sent.
            Assert.Equal("Draft the plan", stopped.Content);
            Assert.True(host.ViewModel.IsEditingMessage);
            Assert.Equal("Draft the plan in two steps", host.ViewModel.PromptText);
            Assert.Equal(Loc.Get("Chat_EditHistoryUnconfirmed"), host.ViewModel.StatusText);
            Assert.False(host.ViewModel.IsPreparingEditedResend);
            Assert.Equal(rpc.Session.SessionId, host.Chat.CopilotSessionId);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EditAfterStop_KeepsTheEditAsTheChatsDraft_WhenAnotherChatIsShownBeforeTheSessionSettles()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc);
            var (stopped, stoppedTurnId) = await SendThenStopAsync(host, rpc, "Draft the plan");
            rpc.EventsSource = () => new
            {
                events = new[] { RecordedUserMessage(Guid.NewGuid(), "Draft the plan", stoppedTurnId) }
            };
            rpc.BusyRewindPointLists = int.MaxValue;
            var other = new Chat { Title = "other" };
            host.DataStore.Data.Chats.Add(other);

            var editing = SendEditAsync(host, stopped, "Draft the plan in two steps");
            await WaitUntilAsync(() => rpc.ListRewindPointsCount > 0);
            // Work Copilot keeps running (a background agent, say) keeps the chat's session while another is shown.
            host.Runtime.HasPendingBackgroundWork = true;
            await host.ViewModel.LoadChatAsync(other);
            rpc.BusyRewindPointLists = 0;
            await editing;

            Assert.Empty(rpc.RewindEventIds);
            Assert.Equal(1, rpc.SendCount);
            Assert.Equal([stopped], host.Chat.Messages.Where(static message => message.Role == "user"));
            Assert.Equal("Draft the plan", stopped.Content);
            Assert.Equal("Draft the plan in two steps", host.Draft(host.Chat.Id));

            await host.ViewModel.LoadChatAsync(host.Chat);
            Assert.Equal("Draft the plan in two steps", host.ViewModel.PromptText);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EditAfterStop_CutsTheChatToMatchItsSession_WhenAnotherChatIsShownWhileTheTurnIsRewound()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc);
            var (stopped, stoppedTurnId) = await SendThenStopAsync(host, rpc, "Draft the plan");
            var partial = new ChatMessage { Role = "assistant", Content = "A partial answer" };
            host.Chat.Messages.Add(partial);
            host.RebuildTranscript();
            var stoppedEvent = Guid.NewGuid();
            rpc.EventsSource = () => new
            {
                events = new[] { RecordedUserMessage(stoppedEvent, "Draft the plan", stoppedTurnId) }
            };
            var rewinding = rpc.HoldNextRewind();
            var other = new Chat { Title = "other" };
            host.DataStore.Data.Chats.Add(other);

            var editing = SendEditAsync(host, stopped, "Draft the plan in two steps");
            await rpc.RewindReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await host.ViewModel.LoadChatAsync(other);
            rewinding.TrySetResult();
            await editing;

            // The session went back past the stopped message, so the chat did too; the edit waits as its draft.
            Assert.Equal([stoppedEvent.ToString()], rpc.RewindEventIds);
            Assert.Equal(1, rpc.SendCount);
            Assert.DoesNotContain(host.Chat.Messages, message => message.Id == stopped.Id || message.Id == partial.Id);
            Assert.Equal("Draft the plan in two steps", host.Draft(host.Chat.Id));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task StopWhileAnEditReconnects_DoesNotStartTheEditAgain()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            // Copilot's own client, so the edit still reaches the chat's session before its send fails.
            await TestCopilot.Shared.ConnectAsync();
            var client = (Microsoft.Copilot.CopilotClient)typeof(CopilotService)
                .GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(TestCopilot.Shared)!;
            await using var connection = new TestCopilot.SimulatedConnection(client);
            using var host = DeferredSendHost.Create();
            var preparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var rpc = new AbortRpc { RunPreparation = preparation.Task };
            host.AttachSession(rpc);
            var stopped = await StopResearchBeforeHandOffAsync(host, rpc, preparation, "Compare the sources");

            // The edit's send loses the connection, and Copilot takes a while to come back.
            rpc.FailNextSendWith("The JSON-RPC connection with the remote party was lost before the request could complete.");
            var gate = (SemaphoreSlim)typeof(CopilotService)
                .GetField("_connectGate", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(TestCopilot.Shared)!;
            await gate.WaitAsync();
            var holdingGate = true;
            try
            {
                var editing = SendEditAsync(host, stopped, "Compare the two newest sources");
                await WaitUntilAsync(() => host.ViewModel.StatusText == Loc.Status_Reconnecting);

                Assert.Null(await host.StopGenerationAsync());
                // Copilot comes back after the Stop.
                connection.AdvanceGeneration();
                gate.Release();
                holdingGate = false;
                await editing;
            }
            finally
            {
                if (holdingGate)
                    gate.Release();
            }

            Assert.Equal(1, rpc.SendCount);
            Assert.DoesNotContain(host.Chat.Messages, message => message.Role == "error");
            Assert.Equal(Loc.Status_Stopped, host.ViewModel.StatusText);
            Assert.False(host.IsChatRuntimeActive());
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FindRecordedTurn_ConfirmsNothingWhileTheSessionIsBusy_AndFindsTheTurnByItsIdOnceItSettles()
    {
        using var rpc = new AbortRpc { BusyRewindPointLists = int.MaxValue };
        var turnEvent = Guid.NewGuid();
        rpc.EventsSource = () => new { events = new[] { RecordedUserMessage(turnEvent, "Draft the plan", "turn-1") } };

        var busy = await SessionRewind.FindRecordedTurnAsync(
            rpc.Session, "turn-1", TimeSpan.FromMilliseconds(300), CancellationToken.None);
        Assert.False(busy.Confirmed);

        // A prompt hook still holding the message keeps the session busy until it lets go.
        rpc.BusyRewindPointLists = 2;
        var settled = await SessionRewind.FindRecordedTurnAsync(
            rpc.Session, "turn-1", TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(settled.Confirmed);
        Assert.Equal(turnEvent.ToString(), settled.EventId);

        var unrecorded = await SessionRewind.FindRecordedTurnAsync(
            rpc.Session, "turn-2", TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(unrecorded.Confirmed);
        Assert.Null(unrecorded.EventId);
        Assert.Empty(rpc.RewindEventIds);
    }

    [Fact]
    public async Task FindRecordedTurn_WaitsForAMessageStillStartingItsTurn_InASessionThatDoesntTrackFiles()
    {
        // Such a session never reports itself busy, but its queue shows a message that hasn't been recorded yet.
        using var rpc = new AbortRpc { TracksFileChanges = false, StartingTurnMessageReads = 2 };
        var turnEvent = Guid.NewGuid();
        rpc.EventsSource = () => new
        {
            events = rpc.StartingTurnMessageReads > 0
                ? Array.Empty<object>()
                : [RecordedUserMessage(turnEvent, "Draft the plan", "turn-1")]
        };

        var recorded = await SessionRewind.FindRecordedTurnAsync(
            rpc.Session, "turn-1", TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(recorded.Confirmed);
        Assert.Equal(turnEvent.ToString(), recorded.EventId);

        rpc.StartingTurnMessageReads = int.MaxValue;
        Assert.False((await SessionRewind.FindRecordedTurnAsync(
            rpc.Session, "turn-2", TimeSpan.FromMilliseconds(300), CancellationToken.None)).Confirmed);
    }

    /// <summary>Sends <paramref name="prompt"/> as a turn Copilot takes, then stops it.</summary>
    private static async Task<(ChatMessage Message, string ClientTurnId)> SendThenStopAsync(
        DeferredSendHost host, AbortRpc rpc, string prompt)
    {
        host.ViewModel.PromptText = prompt;
        await host.ViewModel.SendMessageCommand.ExecuteAsync(null);
        var message = host.Chat.Messages.Last(static message => message.Role == "user");
        var clientTurnId = rpc.SentMessages[^1].GetProperty("clientTurnId").GetString()!;
        Assert.Equal(SentTurn.IdOf(message.Id), clientTurnId);
        Assert.Null(await host.StopGenerationAsync());
        return (message, clientTurnId);
    }

    /// <summary>
    /// Sends a research request and stops it while the request is prepared: Lumi hasn't handed the message to
    /// Copilot yet.
    /// </summary>
    private static async Task<ChatMessage> StopResearchBeforeHandOffAsync(
        DeferredSendHost host, AbortRpc rpc, TaskCompletionSource preparation, string prompt)
    {
        host.Chat.DraftRunOptions = ChatRunOptions.Research;
        host.ViewModel.PromptText = prompt;
        var sending = host.ViewModel.SendMessageCommand.ExecuteAsync(null);
        await rpc.RunPreparationReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(await host.StopGenerationAsync());
        preparation.TrySetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, rpc.SendCount);
        return Assert.Single(host.Chat.Messages, static message => message.Role == "user");
    }

    private static async Task SendEditAsync(DeferredSendHost host, ChatMessage message, string text, TimeSpan? timeout = null)
    {
        host.BeginEdit(message);
        Assert.True(host.ViewModel.IsEditingMessage);
        host.ViewModel.PromptText = text;
        await host.ViewModel.SendMessageCommand.ExecuteAsync(null).WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
    }

    /// <summary>A user message as the session records it, with the ID it was sent with.</summary>
    private static object RecordedUserMessage(Guid eventId, string content, string? clientTurnId = null)
        => new
        {
            id = eventId,
            type = "user.message",
            timestamp = DateTimeOffset.UtcNow,
            data = new { content, clientTurnId }
        };

    private sealed partial class DeferredSendHost
    {
        /// <summary>What an edit of <paramref name="message"/> finds of its stopped turn before it changes anything.</summary>
        public Task<(StoppedTurnRewind Outcome, RewindFilesOutcome? Files)?> SettleStoppedTurnEditAsync(ChatMessage message)
            => (Task<(StoppedTurnRewind Outcome, RewindFilesOutcome? Files)?>)Invoke(
                "SettleStoppedTurnEditAsync", Chat, message, null, null, CancellationToken.None)!;
    }

    private sealed partial class AbortRpc
    {
        private string? _nextSendFailure;
        private TaskCompletionSource? _heldRewind;

        /// <summary>The session's events, read when they are asked for.</summary>
        public Func<object>? EventsSource { get; set; }

        /// <summary>How many more reads of the rewind points answer that the session is busy.</summary>
        public int BusyRewindPointLists { get; set; }

        public int ListRewindPointsCount { get; private set; }

        /// <summary>False for a session that doesn't track file changes, which never reports itself busy.</summary>
        public bool TracksFileChanges { get; set; } = true;

        /// <summary>How many more reads of the queue show a message still starting its turn, not yet recorded.</summary>
        public int StartingTurnMessageReads { get; set; }

        public TaskCompletionSource RewindReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The next send fails with <paramref name="message"/>, as a lost connection does.</summary>
        public void FailNextSendWith(string message) => Volatile.Write(ref _nextSendFailure, message);

        /// <summary>Holds the next history rewind until the returned source is completed.</summary>
        public TaskCompletionSource HoldNextRewind()
        {
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _heldRewind, held);
            return held;
        }

        private string? TakeStartingTurnMessage()
            => StartingTurnMessageReads-- > 0 ? "starting-turn-message" : null;

        [JsonRpcMethod("session.history.listRewindPoints", UseSingleObjectParameterDeserialization = true)]
        public object ListRewindPoints(object request)
        {
            ListRewindPointsCount++;
            return TracksFileChanges && BusyRewindPointLists-- > 0
                ? new { points = Array.Empty<object>(), fileChangeTrackingEnabled = true, unavailableReason = "session-busy" }
                : new { points = Array.Empty<object>(), fileChangeTrackingEnabled = TracksFileChanges };
        }
    }
}
