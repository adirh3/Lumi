using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Capabilities;
using Lumi.Services.Storage;
using Lumi.ViewModels;
using Microsoft.Copilot;
using StreamJsonRpc;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// Editing the message whose turn Stop interrupted. Lumi sends each message with its own ID (ClientTurnId),
/// which Copilot keeps on the message's <c>user.message</c> event: the edit finds the stopped turn by it, not by
/// counting turns, and goes back in the same session, also after the chat was left and shown again. A message
/// Lumi never handed to Copilot has nothing to go back past; a session that can't confirm the turn, or another
/// chat shown meanwhile, keeps the edit unsent and the chat as it was; a rewind whose answer is lost is settled
/// by what the session still records; once the edit is cut into its chat, it is prepared and sent in that chat,
/// its session, its worktree and with its skills whichever chat is shown, as a regeneration is; and while Copilot
/// reconnects, the edit is sent again only while it still owns its request: a Stop, its caller or a newer request
/// ends it, and a newer request keeps its turn's tracking, also when the edit fails, or recovery settles the edit's
/// turn, once the newer request has the chat. Recovery then neither adds anything of the edit's turn after the newer
/// request's message nor ends the newer turn.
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
    public async Task EditAfterStop_LeavesTheTurnToTheUsualEdit_OnAnAgentThatDoesntRewind()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc);
            var (stopped, _) = await SendThenStopAsync(host, rpc, "Draft the plan");

            // The chat's session is an agent's that can't go back in its history (Claude Code, say). The edit goes
            // back as any edit does there: the stopped turn isn't looked for, which such a session can't do.
            TestCopilot.CacheSession(host.ViewModel, host.Chat.Id, new NoRewindSession(rpc.Session.SessionId), displayed: true);

            Assert.Null(await host.SettleStoppedTurnEditAsync(stopped));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ACompanionHandover_IsSentWithoutTheMessagesId_SoItsEditKeepsTheUsualPath()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc);
            host.Chat.Messages.Add(new ChatMessage { Role = "user", Content = "Plan the trip" });
            host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Here is a first plan." });
            host.RebuildTranscript();
            // The chat moved to Copilot from another agent: its first message here replays the latest bubbles.
            host.Chat.NeedsCompanionHandover = true;

            host.ViewModel.PromptText = "Pick up where we were";
            await host.ViewModel.SendMessageCommand.ExecuteAsync(null);
            var message = host.Chat.Messages.Last(static message => message.Role == "user");
            var sent = rpc.SentMessages[^1];
            Assert.Contains("Latest message:", sent.GetProperty("prompt").GetString());
            Assert.True(!sent.TryGetProperty("clientTurnId", out var id) || id.ValueKind == JsonValueKind.Null);
            Assert.Null(await host.StopGenerationAsync());

            Assert.Null(await host.SettleStoppedTurnEditAsync(message));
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
            var (host, rpc, connection, stopped) = await StopBeforeHandOffWithCopilotsClientAsync();
            await using var _ = connection;
            using var __ = host;
            using var ___ = rpc;

            // The edit's send loses the connection, and Copilot comes back only after the Stop.
            rpc.FailNextSendWith(LostConnection);
            Task editing = Task.CompletedTask;
            await WhileCopilotReconnectsAsync(connection, async () =>
            {
                editing = SendEditAsync(host, stopped, "Compare the two newest sources");
                await WaitUntilAsync(() => host.ViewModel.StatusText == Loc.Status_Reconnecting);
                Assert.Null(await host.StopGenerationAsync());
            });
            await editing;

            Assert.Equal(1, rpc.SendCount);
            Assert.DoesNotContain(host.Chat.Messages, message => message.Role == "error");
            Assert.Equal(Loc.Status_Stopped, host.ViewModel.StatusText);
            Assert.False(host.IsChatRuntimeActive());
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EditFromAPhone_TakesNoNewRequest_WhenItsCallerEndsItWhileCopilotReconnects()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var (host, rpc, connection, stopped) = await StopBeforeHandOffWithCopilotsClientAsync();
            await using var _ = connection;
            using var __ = host;
            using var ___ = rpc;
            rpc.FailNextSendWith(LostConnection);
            using var caller = new CancellationTokenSource();

            await WhileCopilotReconnectsAsync(connection, async () =>
            {
                var started = await host.ViewModel.StartExternalMessageEditAsync(
                    host.Chat, stopped.Id, "Compare the two newest sources", "phone", "edit-1", caller.Token);
                Assert.True(started.Accepted);
                await WaitUntilAsync(() => host.ViewModel.StatusText == Loc.Status_Reconnecting);
                caller.Cancel();
            });
            await WaitUntilAsync(() => !host.IsChatRuntimeActive());

            // Nothing takes the ended request's place: no new token, no second send, and the turn ends stopped.
            Assert.Equal(1, rpc.SendCount);
            Assert.Null(host.CurrentRequest);
            Assert.DoesNotContain(host.Chat.Messages, message => message.Role == "error");
            Assert.Equal(Loc.Status_Stopped, host.ViewModel.StatusText);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task EditDuringAReconnect_LeavesTheChatToANewerRequest(bool registersItsToken, bool startsItsTurn)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var (host, rpc, connection, stopped) = await StopBeforeHandOffWithCopilotsClientAsync();
            await using var _ = connection;
            using var __ = host;
            using var ___ = rpc;
            rpc.FailNextSendWith(LostConnection);
            using var newer = new CancellationTokenSource();
            CancellationTokenSource? newerRequest = null;

            Task editing = Task.CompletedTask;
            (long Turn, int SessionUserMessages, int AssistantMessages) newerTracking = default;
            await WhileCopilotReconnectsAsync(connection, async () =>
            {
                editing = SendEditAsync(host, stopped, "Compare the two newest sources");
                await WaitUntilAsync(() => host.ViewModel.StatusText == Loc.Status_Reconnecting);
                host.StartNewerRequest(registersItsToken ? newer : null, startsItsTurn);
                newerRequest = host.CurrentRequest;
                // Just before it sends, the newer request starts its turn's tracking.
                host.PrepareTurnTracking(sessionUserMessages: 7, assistantMessages: 3);
                newerTracking = host.PendingTurnTracking;
            });
            await editing;

            // The edit isn't sent again, and what the chat holds stays as the newer request left it: its token and
            // its turn's tracking.
            Assert.Equal(1, rpc.SendCount);
            Assert.Same(newerRequest, host.CurrentRequest);
            Assert.False(newer.IsCancellationRequested);
            Assert.Equal(newerTracking, host.PendingTurnTracking);
            Assert.DoesNotContain(host.Chat.Messages, message => message.Role == "error");
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("Session not found")]
    [InlineData("The request was rejected")]
    public async Task EditThatFails_LeavesTheChatToANewerRequest(string failure)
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
            // Copilot answers the edit's send only once a newer request has the chat, and then with a failure: a lost
            // session, or any other.
            var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rpc.FailNextSendWith(failure, after: answered.Task);
            using var newer = new CancellationTokenSource();

            var editing = SendEditAsync(host, stopped, "Compare the two newest sources");
            await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            host.StartNewerRequest(newer, beginsTurn: true);
            host.PrepareTurnTracking(sessionUserMessages: 7, assistantMessages: 3);
            var newerTracking = host.PendingTurnTracking;
            answered.TrySetResult();
            await editing;

            // The failure is the edit's alone: nothing is sent again, no error lands in the chat the newer request
            // has, and its token and its turn's tracking stay as it left them.
            Assert.Equal(1, rpc.SendCount);
            Assert.Same(newer, host.CurrentRequest);
            Assert.False(newer.IsCancellationRequested);
            Assert.Equal(newerTracking, host.PendingTurnTracking);
            Assert.DoesNotContain(host.Chat.Messages, message => message.Role == "error");
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EditDuringAReconnect_StillOwnsItsRequest_AfterTheReconnectCancelsItsToken()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var (host, rpc, connection, stopped) = await StopBeforeHandOffWithCopilotsClientAsync();
            await using var _ = connection;
            using var __ = host;
            using var ___ = rpc;
            rpc.FailNextSendWith(LostConnection);

            Task editing = Task.CompletedTask;
            await WhileCopilotReconnectsAsync(connection, async () =>
            {
                editing = SendEditAsync(host, stopped, "Compare the two newest sources");
                await WaitUntilAsync(() => host.ViewModel.StatusText == Loc.Status_Reconnecting);
                // Copilot's reconnect cancels and lets go of every request's token; that doesn't end the edit.
                host.ClearRequestsAsAReconnectDoes();
            });
            await editing;

            // The edit went on to take its session up again. This one can't be resumed, so the failure shows in the
            // chat instead of the edit ending quietly, as one its owner ended does.
            Assert.Contains(host.Chat.Messages, message => message.Role == "error"
                && message.Content.Contains(Loc.Status_OriginalSessionUnavailable, StringComparison.Ordinal));
            Assert.NotEqual(Loc.Status_Stopped, host.ViewModel.StatusText);
            Assert.Equal(1, rpc.SendCount);
            Assert.False(host.IsChatRuntimeActive());
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RecoveryThatWaitsForTheEditsTurn_LeavesTheChatToANewerRequest()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc);
            var editOwnsTheChat = host.BeginTurn();
            // Copilot had the edit when the connection dropped, and has answered it and ended its turn by the time
            // recovery reads the session again.
            rpc.EventsSource = () => new
            {
                events = new object[]
                {
                    RecordedUserMessage(Guid.NewGuid(), "Compare the two newest sources"),
                    new
                    {
                        id = Guid.NewGuid(), type = "assistant.message", timestamp = DateTimeOffset.UtcNow,
                        data = new { messageId = "reply", content = "Here are the two newest sources" }
                    },
                    new { id = Guid.NewGuid(), type = "session.idle", timestamp = DateTimeOffset.UtcNow, data = new { } }
                }
            };
            using var newer = new CancellationTokenSource();

            var recovering = host.WaitForRecoveredTurnAsync(rpc, editOwnsTheChat);
            // While recovery waits, the turn ends and a newer request takes the chat, as a message queued behind the
            // edit does.
            rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
            var newerTracking = host.StartNewerTurn(newer);

            // Recovery leaves the chat to the newer request: it adds nothing, and the newer turn goes on with its
            // tracking and its token.
            Assert.False(await recovering);
            Assert.DoesNotContain(host.Chat.Messages, message => message.Role == "assistant");
            Assert.Equal(newerTracking, host.PendingTurnTracking);
            Assert.True(host.Runtime.IsBusy);
            Assert.Same(newer, host.CurrentRequest);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("Idle", true)]
    [InlineData("Idle", false)]
    [InlineData("Error", false)]
    [InlineData("Abort", false)]
    [InlineData("Shutdown", false)]
    public async Task RecoveryThatSettlesTheEditsTurn_LeavesTheChatToANewerRequestThatStartsFirst(
        string howTheTurnEnded, bool recordedAReply)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            var edit = new ChatMessage { Role = "user", Content = "Compare the two newest sources" };
            host.Chat.Messages.Add(edit);
            host.ViewModel.Messages.Add(new ChatMessageViewModel(edit));
            var editOwnsTheChat = host.BeginTurn();
            using var newer = new CancellationTokenSource();
            var newerMessage = new ChatMessage { Role = "user", Content = "Now summarize the newer one" };
            (long Turn, int SessionUserMessages, int AssistantMessages) newerTracking = default;
            // The session recorded how the edit's turn ended, with or without a reply. A newer request with a message of
            // its own is queued ahead of what recovery dispatches to add the reply or end the turn, so it runs first.
            Dispatcher.UIThread.Post(() => newerTracking = host.StartNewerTurn(newer, newerMessage));

            var ended = Enum.Parse<PendingTurnTerminalState>(howTheTurnEnded);
            var settled = await host.ApplyRecoveredTurnStateAsync(new PendingTurnRecoveryAnalysis
            {
                UserMessageObserved = true,
                TerminalState = ended,
                ErrorMessage = ended == PendingTurnTerminalState.Error ? "Rate limit reached" : null,
                AssistantMessages = recordedAReply ? [new RecoveredAssistantMessage("Here are the two newest sources")] : []
            }, editOwnsTheChat);

            // The turn that ended is no longer the chat's. Nothing of it goes after the newer message, in the chat or on
            // screen, and the newer request's turn goes on, with its tracking.
            Assert.False(settled);
            Assert.Equal(new[] { edit, newerMessage }, host.Chat.Messages);
            Assert.Equal(new[] { edit, newerMessage }, host.ViewModel.Messages.Select(message => message.Message));
            Assert.Equal(newerTracking, host.PendingTurnTracking);
            Assert.True(host.Runtime.IsBusy);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EditAfterStop_IsSentInItsOwnChatAndSession_WhenAnotherChatIsShownWhileItIsPrepared()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc { LiveModel = RunningModel };
            host.AttachSession(rpc);
            host.ViewModel.ApplyModelSelection(RunningModel, reasoningEffort: null);
            host.Chat.LastModelUsed = RunningModel;
            var (stopped, stoppedTurnId) = await SendThenStopAsync(host, rpc, "Draft the plan");
            rpc.EventsSource = () => new
            {
                events = new[] { RecordedUserMessage(Guid.NewGuid(), "Draft the plan", stoppedTurnId) }
            };
            // Another chat with a request of its own in its own session.
            using var otherRpc = new AbortRpc { LiveModel = RunningModel };
            var other = new Chat { Title = "other", LastModelUsed = RunningModel };
            host.DataStore.Data.Chats.Add(other);
            host.AttachSessionTo(other, otherRpc);
            var rewinding = rpc.HoldNextRewind();

            var editing = SendEditAsync(host, stopped, "Draft the plan in two steps");
            await rpc.RewindReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Once the turn is rewound the edit is cut into the chat, and its session is checked for the edit's model.
            var preparing = rpc.HoldNextPlanRead();
            rewinding.TrySetResult();
            await rpc.PlanReadReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await host.ViewModel.LoadChatAsync(other);
            preparing.TrySetResult();
            await editing;

            var edit = host.Chat.Messages[^1];
            Assert.Equal("Draft the plan in two steps", edit.Content);
            Assert.Equal(2, rpc.SendCount);
            var resent = rpc.SentMessages[^1];
            Assert.Contains("Draft the plan in two steps", resent.GetProperty("prompt").GetString());
            Assert.Equal(SentTurn.IdOf(edit.Id), resent.GetProperty("clientTurnId").GetString());
            Assert.Equal(rpc.Session.SessionId, host.Chat.CopilotSessionId);
            // The chat on screen and its session are left alone.
            Assert.Same(other, host.ViewModel.CurrentChat);
            Assert.Equal(0, otherRpc.SendCount);
            Assert.Equal(0, otherRpc.DestroyCount);
            Assert.Empty(other.Messages);
            Assert.Equal(otherRpc.Session.SessionId, other.CopilotSessionId);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditAfterStop_SendsItsOwnChatsWorktreeFilesAndSkills_WhicheverChatIsShownWhileItIsPrepared(
        bool anotherChatIsShown)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            // The chat works in a worktree of its project, whose repo skill Copilot finds there and in no other chat.
            var projectFolder = Directory.CreateDirectory(Path.Combine(TestProfile.Root, $"project-{Guid.NewGuid():N}")).FullName;
            var worktree = Directory.CreateDirectory(Path.Combine(TestProfile.Root, $"worktree-{Guid.NewGuid():N}")).FullName;
            var project = new Project { Name = "app", WorkingDirectory = projectFolder };
            using var host = DeferredSendHost.CreateWithCapabilities(
                new FolderSkills("plan-steps", projectFolder, worktree), out var capabilities, project, worktree);
            using var _ = capabilities;
            // The chat is shown working in its worktree, as the composer has it.
            await host.ViewModel.LoadChatAsync(host.Chat);
            await WaitUntilAsync(() => host.ViewModel.WorktreePath == worktree);
            using var rpc = new AbortRpc { LiveModel = RunningModel, SkillCommand = "plan-steps" };
            host.AttachSession(rpc);
            host.ViewModel.ApplyModelSelection(RunningModel, reasoningEffort: null);
            host.Chat.LastModelUsed = RunningModel;
            var (stopped, stoppedTurnId) = await SendThenStopAsync(host, rpc, "Draft the plan");
            // The message brings a file picked from the project folder, and the repo skill.
            stopped.Attachments = [Path.Combine(projectFolder, "notes.md")];
            stopped.ActiveSkills = [new SkillReference { Name = "plan-steps" }];
            rpc.EventsSource = () => new
            {
                events = new[] { RecordedUserMessage(Guid.NewGuid(), "Draft the plan", stoppedTurnId) }
            };
            using var otherRpc = new AbortRpc { LiveModel = RunningModel };
            var other = new Chat { Title = "other", LastModelUsed = RunningModel };
            host.DataStore.Data.Chats.Add(other);
            host.AttachSessionTo(other, otherRpc);
            // What Copilot offers in each chat's folders is known by then.
            await host.LoadCapabilitiesAsync(host.Chat, capabilities);
            await host.LoadCapabilitiesAsync(other, capabilities);
            var rewinding = rpc.HoldNextRewind();

            var editing = SendEditAsync(host, stopped, "Draft the plan in two steps");
            await rpc.RewindReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // The chat stays on screen, or the other chat is shown, while the edit is prepared after it was cut in.
            var preparing = rpc.HoldNextPlanRead();
            rewinding.TrySetResult();
            await rpc.PlanReadReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (anotherChatIsShown)
                await host.ViewModel.LoadChatAsync(other);
            preparing.TrySetResult();
            await editing;

            // Either way the edit sends the worktree's copy of the file and the chat's repo skill.
            var worktreeCopy = Path.Combine(worktree, "notes.md");
            var edit = host.Chat.Messages[^1];
            Assert.Equal("Draft the plan in two steps", edit.Content);
            Assert.Equal(new[] { worktreeCopy }, edit.Attachments);
            var resent = rpc.SentMessages[^1];
            Assert.Contains(worktreeCopy, StringsIn(resent));
            Assert.DoesNotContain(Path.Combine(projectFolder, "notes.md"), StringsIn(resent));
            Assert.Equal(new[] { "plan-steps" }, rpc.InvokedSkills);
            Assert.StartsWith("Skill directive: plan-steps", resent.GetProperty("prompt").GetString());
            Assert.DoesNotContain(host.Chat.Messages, message => message.Role == "error");
            Assert.Same(anotherChatIsShown ? other : host.Chat, host.ViewModel.CurrentChat);
            Assert.Equal(0, otherRpc.SendCount);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Regenerate_IsSentInItsOwnChatAndSession_WhenAnotherChatIsShownWhileItIsPrepared()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var (host, rpc, storage, question) = await ChatWithStoredHistoryAsync();
            using var _ = storage;
            using var __ = host;
            using var ___ = rpc;
            using var otherRpc = new AbortRpc();
            var other = new Chat { Title = "other" };
            host.DataStore.Data.Chats.Add(other);
            host.AttachSessionTo(other, otherRpc);

            // The regeneration reads the chat's stored widget states before its turn starts; meanwhile another chat
            // is shown and the chats no longer shown are let go.
            var regenerating = host.ViewModel.ResendFromMessageAsync(question, wasEdited: false);
            Assert.False(regenerating.IsCompleted);
            host.ShowAndReleaseOthers(other);
            await regenerating.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, rpc.SendCount);
            Assert.Contains("Plan the week", rpc.SentMessages[^1].GetProperty("prompt").GetString());
            Assert.Equal(rpc.Session.SessionId, host.Chat.CopilotSessionId);
            Assert.DoesNotContain(host.Chat.Messages, message => message.Role == "error");
            Assert.Same(other, host.ViewModel.CurrentChat);
            Assert.Equal(0, otherRpc.SendCount);
            Assert.Empty(other.Messages);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Regenerate_DoesNotStart_WhenAStopFromAPhoneCancelsItWhileItIsPrepared()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var (host, rpc, storage, question) = await ChatWithStoredHistoryAsync();
            using var _ = storage;
            using var __ = host;
            using var ___ = rpc;

            var regenerating = host.ViewModel.ResendFromMessageAsync(question, wasEdited: false);
            Assert.False(regenerating.IsCompleted);
            // What a Stop from a phone or another chat does first: cancel the hold a message start has on the chat.
            Assert.True(host.ViewModel.CancelExternalSendReservation(host.Chat.Id));
            await regenerating.WaitAsync(TimeSpan.FromSeconds(10));

            // Its turn doesn't start, and it ends as a stopped one.
            Assert.Equal(0, rpc.SendCount);
            Assert.Null(host.CurrentRequest);
            Assert.False(host.IsChatRuntimeActive());
            Assert.Equal(Loc.Status_Stopped, host.ViewModel.StatusText);
            Assert.DoesNotContain(host.Chat.Messages, message => message.Role == "error");
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EditAfterStop_GoesBackWithItsSession_WhenTheRewindsAnswerIsLost()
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
            var recorded = true;
            rpc.EventsSource = () => new
            {
                events = recorded
                    ? new[] { RecordedUserMessage(stoppedEvent, "Draft the plan", stoppedTurnId) }
                    : Array.Empty<object>()
            };
            // Copilot goes back past the stopped message, and then its answer is lost.
            rpc.LoseNextRewindAnswer(() => recorded = false);

            await SendEditAsync(host, stopped, "Draft the plan in two steps");

            // The session no longer has the turn, so the chat goes back with it and the edit is sent there.
            Assert.Equal([stoppedEvent.ToString()], rpc.RewindEventIds);
            Assert.Empty(rpc.TruncateEventIds);
            Assert.Equal(2, rpc.SendCount);
            Assert.DoesNotContain(host.Chat.Messages, message => message.Id == stopped.Id || message.Id == partial.Id);
            var edit = host.Chat.Messages[^1];
            Assert.Equal("Draft the plan in two steps", edit.Content);
            Assert.Equal(SentTurn.IdOf(edit.Id), rpc.SentMessages[^1].GetProperty("clientTurnId").GetString());
            Assert.False(host.ViewModel.IsEditingMessage);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RewindStoppedTurn_SettlesAFailedRequestByWhatTheSessionStillRecords()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var turnEvent = Guid.NewGuid().ToString();
            // The owning session is taken up where the chat's sessions live: on the UI thread the edit runs on.
            var calledOnUiThread = new List<bool>();
            Func<Task<CopilotSession?>> Owning(CopilotSession? session) => () =>
            {
                calledOnUiThread.Add(Dispatcher.UIThread.CheckAccess());
                return Task.FromResult(session);
            };

            // The connection goes with the answer after Copilot went back; read again, the session no longer has
            // the turn.
            using (var rpc = new AbortRpc())
            using (var reconnected = new AbortRpc(sessionId: rpc.Session.SessionId))
            {
                reconnected.EventsSource = () => new { events = Array.Empty<object>() };
                rpc.LoseNextRewindAnswer(() => { }, dropConnection: true);
                var files = new RewindFilesPreview([new RewindFile("notes.md", RewindFileChange.Modified)])
                {
                    SessionId = rpc.Session.SessionId,
                    TurnEventId = turnEvent
                };

                var rewound = await SessionRewind.RewindStoppedTurnAsync(rpc.Session, turnEvent, "turn-1", files,
                    Owning(reconnected.Session), TimeSpan.FromSeconds(10));

                Assert.True(rewound.HistoryRewound);
                Assert.Empty(reconnected.TruncateEventIds);
                // Which files were put back before the answer was lost isn't known, so the receipt says so.
                Assert.Equal(RewindFilesStatus.Unconfirmed, rewound.Files?.Status);
            }

            // The rewind failed and the session still has the turn: it falls back to truncation, which goes through.
            using (var rpc = new AbortRpc())
            {
                var recorded = true;
                rpc.EventsSource = () => new
                {
                    events = recorded ? new[] { RecordedUserMessage(Guid.Parse(turnEvent), "Draft the plan", "turn-1") } : Array.Empty<object>()
                };
                rpc.LoseNextRewindAnswer(() => { });
                rpc.OnTruncate = () => recorded = false;

                var truncated = await SessionRewind.RewindStoppedTurnAsync(rpc.Session, turnEvent, "turn-1", null,
                    Owning(rpc.Session), TimeSpan.FromSeconds(10));

                Assert.True(truncated.HistoryRewound);
                Assert.Equal([turnEvent], rpc.TruncateEventIds);
            }

            // The session can't be read again: nothing is taken as cut, and nothing else is asked of it.
            using (var rpc = new AbortRpc())
            {
                rpc.LoseNextRewindAnswer(() => { });

                var unknown = await SessionRewind.RewindStoppedTurnAsync(rpc.Session, turnEvent, "turn-1", null,
                    Owning(null), TimeSpan.FromSeconds(10));

                Assert.False(unknown.HistoryRewound);
                Assert.Empty(rpc.TruncateEventIds);
            }

            Assert.Equal(3, calledOnUiThread.Count);
            Assert.All(calledOnUiThread, Assert.True);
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

    /// <summary>A session of an agent that runs elsewhere and can't go back in its history.</summary>
    private sealed class NoRewindSession(string sessionId) : IAgentSession
    {
        public IAgentService Service { get; } = new AcpAgentTests.Recorder(AgentCapabilities.Unavailable);
        public string SessionId => sessionId;
        public bool IsConnected => true;
        public AgentCapabilities Capabilities => AgentCapabilities.Unavailable;
        public AgentModelOptions? ModelOptions => null;
        public Task ValidateAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SetModelAsync(string? model, SetModelOptions options, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public IDisposable On<T>(Action<T> handler) where T : SessionEvent => new ActionDisposable(static () => { });
        public Task<string> SendAsync(MessageOptions options, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task AbortAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int?> GetExpectedUserMessageCountAsync(int fallback, bool verifyWithLiveEvents, CancellationToken ct) =>
            Task.FromResult<int?>(null);
        public ValueTask DisposeAsync() => default;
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

    private const string LostConnection =
        "The JSON-RPC connection with the remote party was lost before the request could complete.";

    /// <summary>
    /// A chat on Copilot's own client, so an edit still reaches the chat's session before its send fails, whose
    /// research request Stop interrupted before Lumi handed it to Copilot. The caller disposes what it returns.
    /// </summary>
    private static async Task<(DeferredSendHost Host, AbortRpc Rpc, TestCopilot.SimulatedConnection Connection, ChatMessage Stopped)>
        StopBeforeHandOffWithCopilotsClientAsync()
    {
        await TestCopilot.Shared.ConnectAsync();
        var client = (CopilotClient)typeof(CopilotService)
            .GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(TestCopilot.Shared)!;
        var connection = new TestCopilot.SimulatedConnection(client);
        DeferredSendHost? host = null;
        AbortRpc? rpc = null;
        try
        {
            host = DeferredSendHost.Create();
            var preparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rpc = new AbortRpc { RunPreparation = preparation.Task };
            host.AttachSession(rpc);
            var stopped = await StopResearchBeforeHandOffAsync(host, rpc, preparation, "Compare the sources");
            return (host, rpc, connection, stopped);
        }
        catch
        {
            rpc?.Dispose();
            host?.Dispose();
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// A chat whose earlier exchange is in storage, so regenerating its latest question reads the chat's stored
    /// widget states before its turn starts. The caller disposes what it returns.
    /// </summary>
    private static async Task<(DeferredSendHost Host, AbortRpc Rpc, ChatStore Storage, ChatMessage Question)>
        ChatWithStoredHistoryAsync()
    {
        await TestCopilot.Shared.ConnectAsync();
        var storage = new ChatStore(Path.Combine(TestProfile.Root, $"stored-history-{Guid.NewGuid():N}.db"));
        DeferredSendHost? host = null;
        AbortRpc? rpc = null;
        try
        {
            host = DeferredSendHost.Create(storage: storage);
            rpc = new AbortRpc();
            host.AttachSession(rpc);
            var question = new ChatMessage { Role = "user", Content = "Plan the week" };
            host.Chat.Messages.AddRange(
            [
                new ChatMessage { Role = "user", Content = "Draft the plan" },
                new ChatMessage { Role = "assistant", Content = "Here is the plan." },
                question,
                new ChatMessage { Role = "assistant", Content = "Here is the week." }
            ]);
            await host.DataStore.SaveChatAsync(host.Chat);
            Assert.True(host.DataStore.TryRollTail(host.Chat, 2));
            host.RebuildTranscript();
            return (host, rpc, storage, question);
        }
        catch
        {
            rpc?.Dispose();
            host?.Dispose();
            storage.Dispose();
            throw;
        }
    }

    /// <summary>Holds Copilot's reconnect while <paramref name="meanwhile"/> runs, then lets it end as one another
    /// surface already made does.</summary>
    private static async Task WhileCopilotReconnectsAsync(TestCopilot.SimulatedConnection connection, Func<Task> meanwhile)
    {
        var gate = (SemaphoreSlim)typeof(CopilotService)
            .GetField("_connectGate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(TestCopilot.Shared)!;
        await gate.WaitAsync();
        try
        {
            await meanwhile();
            connection.AdvanceGeneration();
        }
        finally
        {
            gate.Release();
        }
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

    /// <summary>Every string in <paramref name="element"/>, at any depth.</summary>
    private static IEnumerable<string> StringsIn(JsonElement element)
        => element.ValueKind switch
        {
            JsonValueKind.String => [element.GetString()!],
            JsonValueKind.Object => element.EnumerateObject().SelectMany(property => StringsIn(property.Value)),
            JsonValueKind.Array => element.EnumerateArray().SelectMany(StringsIn),
            _ => []
        };

    /// <summary>Copilot's skills as folders offer them: <paramref name="skill"/> in <paramref name="folders"/>, none
    /// anywhere else.</summary>
    private sealed class FolderSkills(string skill, params string[] folders) : ICapabilityProvider
    {
        public string Id => "folder-skills";

        public Task<CapabilityProviderResult> LoadAsync(CapabilityQuery query, CancellationToken cancellationToken)
        {
            CapabilityDescriptor[] found = query.WorkingDirectories.Any(directory => folders.Any(folder => string.Equals(
                    Path.GetFullPath(directory).TrimEnd('\\', '/'), Path.GetFullPath(folder).TrimEnd('\\', '/'),
                    StringComparison.OrdinalIgnoreCase)))
                ? [new CapabilityDescriptor { Kind = CapabilityKind.Skill, Name = skill, Origin = CapabilityOrigin.Project }]
                : [];
            return Task.FromResult(new CapabilityProviderResult(found));
        }
    }

    private sealed partial class DeferredSendHost
    {
        /// <summary>A host whose chats find Copilot's skills through <paramref name="copilotCapabilities"/>, its chat
        /// working in <paramref name="worktreePath"/> of <paramref name="project"/> when given. The caller disposes the
        /// catalog it returns.</summary>
        public static DeferredSendHost CreateWithCapabilities(
            ICapabilityProvider copilotCapabilities,
            out CapabilityCatalog catalog,
            Project? project = null,
            string? worktreePath = null)
        {
            var chat = new Chat { Title = "deferred", ProjectId = project?.Id, WorktreePath = worktreePath };
            var store = CreateStore(chat);
            if (project is not null)
                store.Data.Projects.Add(project);
            catalog = new CapabilityCatalog(new LumiCapabilityProvider(store), copilotCapabilities);
            return new DeferredSendHost(
                new ChatViewModel(store, TestCopilot.Shared, capabilityCatalog: catalog) { CurrentChat = chat }, chat);
        }

        /// <summary>Loads what Copilot offers in <paramref name="chat"/>'s folders, as the chat's skills come to be known.</summary>
        public Task LoadCapabilitiesAsync(Chat chat, CapabilityCatalog catalog)
        {
            var query = (CapabilityQuery)typeof(ChatViewModel)
                .GetMethod("BuildCapabilityQuery", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(Chat), typeof(string)])!
                .Invoke(ViewModel, [chat, null])!;
            return catalog.LoadAsync(query);
        }

        /// <summary>What a request does just before it sends: starts its pending turn's tracking.</summary>
        public void PrepareTurnTracking(int sessionUserMessages, int assistantMessages)
            => Invoke("PreparePendingTurnTracking", Chat, sessionUserMessages, assistantMessages);

        /// <summary>Starts a turn in the chat, as a send does. The result says whether it is still the chat's turn: no
        /// newer turn has started since.</summary>
        public Func<bool> BeginTurn()
        {
            ViewModel.BeginChatLifecycleTurn(Chat);
            var runtime = Runtime;
            long turn;
            lock (runtime)
                turn = runtime.LifecycleTurnSequence;
            return () =>
            {
                lock (runtime)
                    return runtime.LifecycleTurnSequence == turn;
            };
        }

        /// <summary>A newer request taking the chat: its message when it brings one, added as a send adds it, its token,
        /// its turn under way and that turn's tracking, which it returns.</summary>
        public (long Turn, int SessionUserMessages, int AssistantMessages) StartNewerTurn(
            CancellationTokenSource token, ChatMessage? message = null)
        {
            if (message is not null)
            {
                Chat.Messages.Add(message);
                ViewModel.Messages.Add(new ChatMessageViewModel(message));
            }
            StartNewerRequest(token, beginsTurn: true);
            Runtime.IsBusy = true;
            PrepareTurnTracking(sessionUserMessages: 7, assistantMessages: 3);
            return PendingTurnTracking;
        }

        /// <summary>What recovery does once Copilot is back with the edit and its turn is still going: waits for the
        /// turn and settles it as the session records it, while <paramref name="ownsRequest"/> says the edit has the
        /// chat.</summary>
        public Task<bool> WaitForRecoveredTurnAsync(AbortRpc rpc, Func<bool> ownsRequest)
            => (Task<bool>)Invoke(
                "WaitForRecoveredTurnAsync", rpc.Agent, Chat, 1, 0, CancellationToken.None, ownsRequest)!;

        /// <summary>What recovery does with a turn the session recorded: settles it as recorded, while
        /// <paramref name="ownsRequest"/> says the edit has the chat.</summary>
        public Task<bool> ApplyRecoveredTurnStateAsync(PendingTurnRecoveryAnalysis analysis, Func<bool> ownsRequest)
            => (Task<bool>)Invoke("ApplyRecoveredTurnStateAsync", Chat, analysis, 0, false, ownsRequest)!;

        /// <summary>The chat's pending-turn tracking: which pending turn it is, and the counts that turn expects.</summary>
        public (long Turn, int SessionUserMessages, int AssistantMessages) PendingTurnTracking
        {
            get
            {
                var runtime = Runtime;
                lock (runtime)
                    return (runtime.PendingTurnSequence, runtime.PendingSessionUserMessageCount, runtime.PendingAssistantMessageCount);
            }
        }
        /// <summary>What an edit of <paramref name="message"/> finds of its stopped turn before it changes anything.</summary>
        public Task<(StoppedTurnRewind Outcome, RewindFilesOutcome? Files)?> SettleStoppedTurnEditAsync(ChatMessage message)
            => (Task<(StoppedTurnRewind Outcome, RewindFilesOutcome? Files)?>)Invoke(
                "SettleStoppedTurnEditAsync", Chat, message, null, null, CancellationToken.None)!;

        /// <summary>Gives <paramref name="chat"/> a session of its own.</summary>
        public void AttachSessionTo(Chat chat, AbortRpc rpc)
        {
            chat.CopilotSessionId = rpc.Session.SessionId;
            TestCopilot.CacheSession(ViewModel, chat.Id, rpc.Agent);
        }

        /// <summary>Shows <paramref name="chat"/> and lets go of the chats no longer shown, as showing a chat does once
        /// it has loaded.</summary>
        public void ShowAndReleaseOthers(Chat chat)
        {
            ViewModel.CurrentChat = chat;
            Invoke("SweepInactiveChatStates");
        }

        /// <summary>The token of the chat's current request, if it has one.</summary>
        public CancellationTokenSource? CurrentRequest
            => GetField<Dictionary<Guid, CancellationTokenSource>>("_ctsSources").GetValueOrDefault(Chat.Id);

        /// <summary>What a newer request in the chat does: registers its token, starts its turn, or both.</summary>
        public void StartNewerRequest(CancellationTokenSource? token, bool beginsTurn)
        {
            if (token is not null)
                GetField<Dictionary<Guid, CancellationTokenSource>>("_ctsSources")[Chat.Id] = token;
            if (beginsTurn)
                ViewModel.BeginChatLifecycleTurn(Chat);
        }

        /// <summary>What Copilot's reconnect does to every request's token: cancels it and lets go of it.</summary>
        public void ClearRequestsAsAReconnectDoes()
        {
            var sources = GetField<Dictionary<Guid, CancellationTokenSource>>("_ctsSources");
            foreach (var source in sources.Values)
            {
                source.Cancel();
                source.Dispose();
            }
            sources.Clear();
        }
    }

    private sealed partial class AbortRpc
    {
        private string? _nextSendFailure;
        private Task? _sendFailureGate;
        private TaskCompletionSource? _heldRewind;
        private Action? _lostRewindAnswer;
        private TaskCompletionSource? _heldPlanRead;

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

        public TaskCompletionSource PlanReadReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The event every history truncation cut from, in order.</summary>
        public List<string> TruncateEventIds { get; } = [];

        /// <summary>What a truncation does to the session; without it, the session refuses truncations.</summary>
        public Action? OnTruncate { get; set; }

        /// <summary>The next send fails with <paramref name="message"/>, as a lost connection does; with
        /// <paramref name="after"/>, only once that completes.</summary>
        public void FailNextSendWith(string message, Task? after = null)
        {
            Volatile.Write(ref _sendFailureGate, after);
            Volatile.Write(ref _nextSendFailure, message);
        }

        /// <summary>A skill the session offers as a command: invoking it answers with that skill's directive.</summary>
        public string? SkillCommand { get; init; }

        /// <summary>Every skill command invoked, in order.</summary>
        public List<string> InvokedSkills { get; } = [];

        /// <summary>Holds the next history rewind until the returned source is completed.</summary>
        public TaskCompletionSource HoldNextRewind()
        {
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _heldRewind, held);
            return held;
        }

        /// <summary>
        /// The next history rewind goes through (<paramref name="apply"/>), and then its answer is lost: it arrives as
        /// an error, or, with <paramref name="dropConnection"/>, never, as the connection goes with it.
        /// </summary>
        public void LoseNextRewindAnswer(Action apply, bool dropConnection = false)
            => Volatile.Write(ref _lostRewindAnswer, () =>
            {
                apply();
                if (dropConnection)
                    _sdkRpc.Dispose();
                else
                    throw new LocalRpcException(
                        "The JSON-RPC connection with the remote party was lost before the request could complete.");
            });

        /// <summary>Holds the next read of the session's plan (checking a cached session reads it) until the returned
        /// source is completed.</summary>
        public TaskCompletionSource HoldNextPlanRead()
        {
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _heldPlanRead, held);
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

        [JsonRpcMethod("session.history.truncate", UseSingleObjectParameterDeserialization = true)]
        public object Truncate(Dictionary<string, object> request)
        {
            TruncateEventIds.Add(Assert.IsType<string>(request["eventId"]));
            if (OnTruncate is not { } truncate)
                throw new LocalRpcException("The event was not found.");
            truncate();
            return new { eventsRemoved = 1 };
        }
    }
}
