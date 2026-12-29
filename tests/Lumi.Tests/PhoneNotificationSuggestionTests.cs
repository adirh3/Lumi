using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// A finished reply takes Lumi's follow-up suggestions to the phone: it waits a moment for them, goes
/// with them, and goes without them once the wait is over or none are coming.
/// </summary>
[Collection("Headless UI")]
public sealed class PhoneNotificationSuggestionTests
{
    private static readonly Guid ChatId = Guid.Parse("3f2a1b4c-5d6e-4f70-8a9b-0c1d2e3f4a5b");

    [Fact]
    public Task AFinishedReplyWaitsForItsSuggestionsAndTakesThemAlong() => RunAsync((rig, _) =>
    {
        rig.Events.PublishAttention(new ChatAttention(ChatId, ChatAttentionKind.Reply, "Done."));
        Assert.Empty(rig.Center.Delivered);
        Assert.Equal(1, rig.Center.WaitingCount);

        // One too long to show whole is left out rather than cut, since it is sent as written.
        var tooLong = new string('x', RemoteProtocol.MobileNotificationSuggestionLimit + 1);
        rig.Events.PublishSuggestions(ChatId, ["Run the tests", "  ", "Show me the diff", "Run the tests", tooLong, "Ship it", "More"]);

        var reply = Assert.Single(rig.Center.Delivered);
        Assert.Equal(["Run the tests", "Show me the diff", "Ship it"], reply.Suggestions);
    });

    [Fact]
    public Task WithoutSuggestionsInTimeAReplyGoesAsItIs() => RunAsync((rig, time) =>
    {
        rig.Events.PublishAttention(new ChatAttention(ChatId, ChatAttentionKind.Reply, "Done."));
        time.Advance(PhoneNotificationCenter.SuggestionWait - TimeSpan.FromSeconds(1));
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(rig.Center.Delivered);

        time.Advance(TimeSpan.FromSeconds(1));
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(Assert.Single(rig.Center.Delivered).Suggestions);

        // Suggestions written after it went leave it as the phone shows it.
        rig.Events.PublishSuggestions(ChatId, ["Too late"]);
        Assert.Empty(Assert.Single(rig.Center.Delivered).Suggestions);
    });

    [Fact]
    public Task AReplyGoesAtOnceWhenNoSuggestionsAreComing() => RunAsync((rig, _) =>
    {
        rig.Events.PublishAttention(new ChatAttention(ChatId, ChatAttentionKind.Reply, "Done."));
        rig.Events.PublishSuggestions(ChatId, []);
        Assert.Single(rig.Center.Delivered);

        // Questions never wait for suggestions.
        rig.Events.PublishAttention(new ChatAttention(ChatId, ChatAttentionKind.Question, "Which city?", "question-1"));
        Assert.Equal(["Done.", "Which city?"], rig.Center.Delivered.Select(static item => item.Text).Order());

        // With suggestions turned off, replies don't wait either.
        rig.Data.Settings.SuggestFollowUps = false;
        rig.Events.PublishAttention(new ChatAttention(ChatId, ChatAttentionKind.Reply, "Done again."));
        Assert.Equal(["Done again.", "Which city?"], rig.Center.Delivered.Select(static item => item.Text).Order());
    });

    [Fact]
    public Task SuggestionsJoinAReplyWaitingForTheUserToLeave() => RunAsync((rig, _) =>
    {
        rig.Presence.State = new DesktopPresenceState(TimeSpan.Zero, false);
        rig.Events.PublishAttention(new ChatAttention(ChatId, ChatAttentionKind.Reply, "Done."));
        rig.Events.PublishSuggestions(ChatId, ["Run the tests"]);
        // A later settle for the chat, such as another idle with nothing new to suggest, leaves them.
        rig.Events.PublishSuggestions(ChatId, []);
        Assert.Empty(rig.Center.Delivered);

        rig.Presence.State = Away;
        rig.Center.Evaluate();
        Assert.Equal(["Run the tests"], Assert.Single(rig.Center.Delivered).Suggestions);
    });

    [Fact]
    public Task UnfinishedChat_DoesNotDeliverReplyNotification_WhileQuestionsStillNotify() => RunAsync((rig, time) =>
    {
        var chat = Assert.Single(rig.Data.Chats);
        rig.Data.Settings.SuggestFollowUps = false;

        // Background work keeping the session active suppresses reply notifications.
        chat.IsSessionActive = true;
        rig.Events.PublishAttention(new ChatAttention(ChatId, ChatAttentionKind.Reply, "Started background process."));
        Assert.Empty(rig.Center.Delivered);
        Assert.Equal(0, rig.Center.WaitingCount);

        // Blocking questions still notify while the chat is active.
        rig.Events.PublishAttention(new ChatAttention(ChatId, ChatAttentionKind.Question, "Continue?", "q-1"));
        Assert.Equal("Continue?", Assert.Single(rig.Center.Delivered).Text);
        rig.Events.ResolveAttention(ChatId, "q-1");
        Assert.Empty(rig.Center.Delivered);

        // Paused or queued chats also suppress reply notifications.
        chat.IsSessionActive = false;
        chat.IsPaused = true;
        rig.Events.PublishAttention(new ChatAttention(ChatId, ChatAttentionKind.Reply, "Paused."));
        Assert.Empty(rig.Center.Delivered);

        chat.IsPaused = false;
        chat.WaitingSends.Add(new ChatMessage { Role = "user", Content = "Next step" });
        rig.Events.PublishAttention(new ChatAttention(ChatId, ChatAttentionKind.Reply, "Intermediate."));
        Assert.Empty(rig.Center.Delivered);

        // A pending reply waiting for suggestions is dropped if the chat resumes working before delivery.
        chat.WaitingSends.Clear();
        rig.Data.Settings.SuggestFollowUps = true;
        rig.Events.PublishAttention(new ChatAttention(ChatId, ChatAttentionKind.Reply, "Maybe done."));
        Assert.Equal(1, rig.Center.WaitingCount);

        chat.IsSessionActive = true;
        time.Advance(PhoneNotificationCenter.SuggestionWait);
        Dispatcher.UIThread.RunJobs();
        rig.Events.PublishSuggestions(ChatId, ["Next"]);
        Assert.Empty(rig.Center.Delivered);
        Assert.Equal(0, rig.Center.WaitingCount);
    });

    [Fact]
    public Task AnAnswer_WaitsForSessionIdle_ButNotQueuedInternalActivities() => RunAsync((rig, _) =>
    {
        var chat = Assert.Single(rig.Data.Chats);
        rig.Data.Settings.SuggestFollowUps = false;
        chat.IsSessionActive = true;
        chat.WaitingSends.Add(new ChatMessage
        {
            Role = "user", Content = "Found 12 copies", Activity = new() { Kind = "scan" }
        });
        chat.WaitingSends.Add(new ChatMessage { Role = "user", Content = "Check sizes", ReplyToSender = true });

        rig.Events.PublishAttention(new ChatAttention(ChatId, ChatAttentionKind.Reply, "Still working."));
        Assert.Empty(rig.Center.Delivered);

        chat.IsSessionActive = false;
        rig.Events.PublishAttention(new ChatAttention(ChatId, ChatAttentionKind.Reply, "Finding photos works."));
        Assert.Equal("Finding photos works.", Assert.Single(rig.Center.Delivered).Text);
    });

    [Fact]
    public Task QuietJobRunDoesNotDropEarlierPendingReply_AndKeptDetachedShellStillNotifies() => RunAsync((rig, _) =>
    {
        var chat = Assert.Single(rig.Data.Chats);
        rig.Data.Settings.SuggestFollowUps = false;
        var getRuntime = typeof(ChatViewModel).GetMethod(
            "GetOrCreateRuntimeState",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var runtime = (ChatRuntimeState)getRuntime.Invoke(rig.Main.ChatVM, [chat.Id])!;

        // A reply waits while the user is active at the PC; a silent job waking the chat must not drop it.
        rig.Presence.State = new DesktopPresenceState(TimeSpan.Zero, false);
        rig.Events.PublishAttention(new ChatAttention(ChatId, ChatAttentionKind.Reply, "Earlier finished reply."));
        Assert.Equal(1, rig.Center.WaitingCount);

        var wake = new ChatMessage
        {
            Role = "user", Content = "Quiet check",
            JobRun = new() { JobId = Guid.NewGuid(), Delivery = BackgroundJobNoChangeBehaviors.Silent }
        };
        chat.Messages.Add(wake);
        runtime.BackgroundTurn = new BackgroundTurnState
        {
            Wake = wake
        };
        runtime.IsBusy = true;

        rig.Presence.State = Away;
        rig.Center.Evaluate();
        Assert.Equal("Earlier finished reply.", Assert.Single(rig.Center.Delivered).Text);

        // Once settled with only a detached shell kept from an earlier Stop, finished replies still deliver.
        runtime.BackgroundTurn = null;
        runtime.IsBusy = false;
        runtime.KeptDetachedShellIds.Add("dev-server");
        runtime.IsSessionActive = true;
        rig.Events.PublishAttention(new ChatAttention(ChatId, ChatAttentionKind.Reply, "Done alongside server."));
        Assert.Equal("Done alongside server.", Assert.Single(rig.Center.Delivered).Text);
    });

    private static readonly DesktopPresenceState Away = new(TimeSpan.FromHours(1), false);

    private sealed record Rig(PhoneNotificationCenter Center, ChatEventHub Events, AppData Data, FakePresence Presence, MainViewModel Main);

    private sealed class FakePresence : IDesktopPresenceProbe
    {
        public DesktopPresenceState State { get; set; } = Away;

        public DesktopPresenceState Read() => State;
    }

    private static async Task RunAsync(Action<Rig, ManualTimeProvider> body)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var data = new AppData
            {
                Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false },
                Chats = [new Chat { Id = ChatId, Title = "Trip plan", UpdatedAt = DateTimeOffset.Now }]
            };
            var dataStore = new DataStore(data);
            using var main = new MainViewModel(dataStore, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
            var time = new ManualTimeProvider();
            var presence = new FakePresence();
            using var center = new PhoneNotificationCenter(dataStore, main, () => null, presence, time, () => false);
            center.Attach("run-1");
            body(new Rig(center, main.ChatEvents, data, presence, main), time);
        }, CancellationToken.None);
    }
}
