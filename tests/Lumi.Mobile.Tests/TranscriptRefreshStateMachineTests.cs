using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Mobile.Tests;

public sealed class TranscriptRefreshStateMachineTests
{
    private const string BaseUrl = "http://lumi.test:47653";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task PairingBootstrap_UsesOneSseZeroSnapshotGetsAndOneTranscriptGet()
    {
        var chatId = Guid.NewGuid();
        var snapshot = Snapshot(chatId, "Paired active");
        var handler = new ControlledRemoteHandler
        {
            Snapshot = snapshot,
            TranscriptResponder = (_, _) => Task.FromResult(
                Transcript(chatId, "Paired transcript", revision: 1, 0, 1, 1, ["paired"]))
        };

        await using var shell = CreateShell(handler);
        shell.Connect.ManualAddress = BaseUrl;
        shell.Connect.AllowInsecureLanDiscovery = true;
        await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
        shell.Connect.PairingCode = "123456";
        await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);

        Assert.True(shell.IsPaired);
        Assert.Equal(1, await handler.NextEventRequestAsync());

        handler.LiveEvents.Push(Frame(RemoteProtocol.Events.Snapshot, snapshot));
        var transcript = await handler.NextTranscriptRequestAsync();
        Assert.Equal(chatId, transcript.ChatId);
        Assert.Null(transcript.BeforeMessageIndex);
        await WaitForPropertyAsync(
            shell.Chat,
            nameof(MobileChatViewModel.Title),
            () => shell.Chat.Title == "Paired transcript");

        Assert.Equal(1, handler.EventRequestCount);
        Assert.Equal(0, handler.SnapshotRequestCount);
        Assert.Equal(1, handler.TranscriptRequestCount);

        var catalogApplied = WaitForPropertyAsync(
            shell.Chat,
            nameof(MobileChatViewModel.StatusText),
            () => shell.Chat.StatusText == "catalog-applied");
        handler.LiveEvents.Push(Frame(RemoteProtocol.Events.Snapshot, snapshot));
        handler.LiveEvents.Push(Frame(
            RemoteProtocol.Events.ChatStatus,
            new RemoteChatStatus { ChatId = chatId, StatusText = "catalog-applied" }));
        await catalogApplied;

        Assert.Equal(1, handler.TranscriptRequestCount);

        await shell.RefreshSnapshotAsync();

        Assert.Equal(1, handler.SnapshotRequestCount);
        Assert.Equal(1, handler.TranscriptRequestCount);
    }

    [Fact]
    public async Task StoredCredentialStartup_UsesOneSseZeroSnapshotGetsAndOneTranscriptGet()
    {
        var chatId = Guid.NewGuid();
        var snapshot = Snapshot(chatId, "Stored active");
        var handler = new ControlledRemoteHandler
        {
            TranscriptResponder = (_, _) => Task.FromResult(
                Transcript(chatId, "Stored transcript", revision: 1, 0, 1, 1, ["stored"]))
        };
        var storePath = Path.Combine(
            Path.GetTempPath(),
            "lumi-mobile-startup-tests",
            Guid.NewGuid().ToString("n"));
        var store = new MobileSettingsStore(storePath);
        store.Save(new MobileConnectionSettings
        {
            DeviceId = "stored-device",
            DeviceName = "Stored Phone",
            BaseUrl = BaseUrl,
            Token = "test-token",
            HostName = "TEST-PC"
        });
        var client = new LumiRemoteClient(
            "stored-device",
            "Stored Phone",
            handler,
            requestDeadline: TestTimeout,
            uploadDeadline: TestTimeout);

        await using var shell = new MobileShellViewModel(
            client,
            new LumiDiscoveryClient(),
            store,
            action => action());

        Assert.True(shell.IsPaired);
        await shell.StartAsync();
        Assert.Equal(1, await handler.NextEventRequestAsync());

        handler.LiveEvents.Push(Frame(RemoteProtocol.Events.Snapshot, snapshot));
        var transcript = await handler.NextTranscriptRequestAsync();
        Assert.Equal(chatId, transcript.ChatId);
        Assert.Null(transcript.BeforeMessageIndex);
        await WaitForPropertyAsync(
            shell.Chat,
            nameof(MobileChatViewModel.Title),
            () => shell.Chat.Title == "Stored transcript");

        Assert.Equal(1, handler.EventRequestCount);
        Assert.Equal(0, handler.SnapshotRequestCount);
        Assert.Equal(1, handler.TranscriptRequestCount);
    }

    [Fact]
    public async Task BrowserStartupRestoresItsOwnChatDraftAndBoundedReadingWindow()
    {
        var chatId = Guid.NewGuid();
        var store = new ResumeStore(new MobileResumeState(MobilePage.Chat, LibraryScope.Customize,
            SettingsSection.None, false, chatId, "Unsent on this phone", new(120, true, 280)));
        var handler = new ControlledRemoteHandler
        {
            TranscriptResponder = (_, _) => Task.FromResult(
                Transcript(chatId, "Restored chat", revision: 1, 80, 120, 300, ["saved-window"]))
        };
        var client = new LumiRemoteClient("stored-device", "Browser", handler,
            requestDeadline: TestTimeout, uploadDeadline: TestTimeout);
        await using var shell = new MobileShellViewModel(client, store: store, post: action => action());

        shell.ShowStartupSurface();
        Assert.False(shell.IsDrawerOpen);
        Assert.Equal(chatId, shell.Chat.ChatId);
        Assert.Equal("Unsent on this phone", shell.Chat.PromptText);
        Assert.Equal(0, handler.EventRequestCount);

        await shell.StartAsync();
        await handler.NextEventRequestAsync();
        shell.UpdateLayout(412, 892);
        Assert.Equal(0, client.Stats.Snapshot().RequestsTo(RemoteProtocol.Routes.Subscription));
        handler.LiveEvents.Push(Frame(RemoteProtocol.Events.Snapshot, Snapshot(Guid.NewGuid(), "The PC's chat")));
        var request = await handler.NextTranscriptRequestAsync();
        Assert.Equal(chatId, request.ChatId);
        Assert.Equal(120, request.BeforeMessageIndex);
        await WaitForPropertyAsync(shell.Chat, nameof(MobileChatViewModel.IsLoading), () => !shell.Chat.IsLoading);

        Assert.Equal("Restored chat", shell.Chat.Title);
        Assert.Equal("Unsent on this phone", shell.Chat.PromptText);
        Assert.Equal(280, shell.TakeRestoredTranscriptPosition()?.Offset);
        Assert.Null(shell.TakeRestoredTranscriptPosition());
        Assert.Equal(1, handler.TranscriptRequestCount);
    }

    [Fact]
    public async Task BrowserBackgroundingSavesAnUnsentNewChatBeforeThePcIsReachable()
    {
        var store = new ResumeStore();
        await using (var shell = new MobileShellViewModel(store: store, post: action => action()))
        {
            shell.ShowStartupSurface();
            shell.IsDrawerOpen = false;
            shell.Chat.PromptText = "Draft before process death";
            await shell.NotifyApplicationDeactivatedAsync();
        }

        await using var restored = new MobileShellViewModel(store: store, post: action => action());
        restored.ShowStartupSurface();
        Assert.False(restored.IsDrawerOpen);
        Assert.Equal(Guid.Empty, restored.Chat.ChatId);
        Assert.Equal("Draft before process death", restored.Chat.PromptText);
        Assert.False(restored.IsConnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrashRecoveryStartsOnTheListAndKeepsTheSkippedChatsDraft(bool reopenBeforeChoosing)
    {
        var failed = Guid.NewGuid();
        var store = new ResumeStore(new MobileResumeState(MobilePage.Chat, LibraryScope.Customize,
            SettingsSection.None, false, failed, "Not sent", new(120, true, 280)));
        if (reopenBeforeChoosing)
        {
            store.Load().IsSidebarCollapsed = true;
            await using var recovering = new MobileShellViewModel(store: store, post: action => action())
                { RecoverToChatList = true };
            recovering.ShowStartupSurface();
            Assert.True(recovering.IsDrawerOpen);
            Assert.False(recovering.IsSidebarCollapsed);
            Assert.True(store.Load().IsSidebarCollapsed);
            Assert.Equal(Guid.Empty, recovering.Chat.ChatId);
            Assert.Empty(recovering.Chat.PromptText);
        }

        var handler = new ControlledRemoteHandler
        {
            TranscriptResponder = (request, _) => Task.FromResult(
                Transcript(request.ChatId, "Selected chat", 1, 0, 2, 2, ["selected"]))
        };
        var client = new LumiRemoteClient("stored-device", "Browser", handler,
            requestDeadline: TestTimeout, uploadDeadline: TestTimeout);
        await using var reopened = new MobileShellViewModel(client, store: store, post: action => action())
            { RecoverToChatList = !reopenBeforeChoosing };
        reopened.ShowStartupSurface();
        await reopened.StartAsync();
        await handler.NextEventRequestAsync();
        var snapshot = Snapshot(failed, "The PC is still on the failed chat");
        snapshot.Settings.UserName = "Snapshot applied";
        var applied = WaitForPropertyAsync(reopened, nameof(reopened.UserName), () => reopened.UserName == "Snapshot applied");
        handler.LiveEvents.Push(Frame(RemoteProtocol.Events.Snapshot, snapshot));
        await applied;
        Assert.Equal(Guid.Empty, reopened.Chat.ChatId);
        Assert.Equal(0, handler.TranscriptRequestCount);

        reopened.ChatList.OpenChatCommand.Execute(new ChatListItemViewModel(new RemoteChat { Id = failed, Title = "Chosen" }));
        var request = await handler.NextTranscriptRequestAsync();
        Assert.Equal(failed, request.ChatId);
        Assert.Null(request.BeforeMessageIndex);
        Assert.Equal("Not sent", reopened.Chat.PromptText);
    }

    [Fact]
    public async Task DeletingASkippedChatAlsoRemovesItsSavedRecoveryDraft()
    {
        var deleted = Guid.NewGuid();
        var store = new ResumeStore(new MobileResumeState(MobilePage.Chat, LibraryScope.Customize,
            SettingsSection.None, true, Guid.Empty, "", null, RecoveryDrafts: new() { [deleted] = "Private draft" }));
        var handler = new ControlledRemoteHandler();
        var client = new LumiRemoteClient("stored-device", "Browser", handler,
            requestDeadline: TestTimeout, uploadDeadline: TestTimeout);
        await using var shell = new MobileShellViewModel(client, store: store, post: action => action());
        shell.ShowStartupSurface();
        await shell.StartAsync();
        await handler.NextEventRequestAsync();
        var listed = WaitForPropertyAsync(shell.ChatList, nameof(ChatListViewModel.IsEmpty), () => !shell.ChatList.IsEmpty);
        handler.LiveEvents.Push(Frame(RemoteProtocol.Events.Snapshot, Snapshot(deleted, "Skipped")));
        await listed;
        var removed = WaitForPropertyAsync(shell.ChatList, nameof(ChatListViewModel.IsEmpty), () => shell.ChatList.IsEmpty);
        handler.LiveEvents.Push(Frame(RemoteProtocol.Events.Chats, new RemoteChatPage { RemovedChatIds = [deleted] }));
        await removed;
        await shell.NotifyApplicationDeactivatedAsync();
        Assert.Null(store.LoadResume("test-token")!.RecoveryDrafts);
    }

    [Fact]
    public async Task DeletingAChatAlsoForgetsTheSteerEditTextSavedForIt()
    {
        var deleted = Guid.NewGuid();
        var store = new ResumeStore(new MobileResumeState(MobilePage.Chat, LibraryScope.Customize,
            SettingsSection.None, true, Guid.Empty, "", null,
            SteerEdits: [new MobileResumeSteerEdit(deleted, "steer", "request", DateTimeOffset.UtcNow, "use tea")]));
        var handler = new ControlledRemoteHandler();
        var client = new LumiRemoteClient("stored-device", "Browser", handler,
            requestDeadline: TestTimeout, uploadDeadline: TestTimeout);
        await using var shell = new MobileShellViewModel(client, store: store, post: action => action());
        shell.ShowStartupSurface();
        await shell.StartAsync();
        await handler.NextEventRequestAsync();
        var listed = WaitForPropertyAsync(shell.ChatList, nameof(ChatListViewModel.IsEmpty), () => !shell.ChatList.IsEmpty);
        handler.LiveEvents.Push(Frame(RemoteProtocol.Events.Snapshot, Snapshot(deleted, "Edited steer")));
        await listed;
        Assert.NotNull(shell.Chat.CaptureSteerEdits());

        var removed = WaitForPropertyAsync(shell.ChatList, nameof(ChatListViewModel.IsEmpty), () => shell.ChatList.IsEmpty);
        handler.LiveEvents.Push(Frame(RemoteProtocol.Events.Chats, new RemoteChatPage { RemovedChatIds = [deleted] }));
        await removed;
        await shell.NotifyApplicationDeactivatedAsync();

        // The text has no chat to go back to, so nothing keeps it waiting after a reload.
        Assert.Null(shell.Chat.CaptureSteerEdits());
        Assert.Null(store.LoadResume("test-token")!.SteerEdits);
    }

    [Fact]
    public async Task CrashRecoveryKeepsSteerEditTextHandedBackBeforeTheRecoveredChatOpens()
    {
        var failed = Guid.NewGuid();
        var store = new ResumeStore(new MobileResumeState(MobilePage.Chat, LibraryScope.Customize,
            SettingsSection.None, false, failed, "typed meanwhile", null,
            // An Edit whose answer was lost as the web app failed.
            SteerEdits: [new MobileResumeSteerEdit(failed, "steer", "request", DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10), "use tea")]));
        var client = new LumiRemoteClient("stored-device", "Browser", new ControlledRemoteHandler(),
            requestDeadline: TestTimeout, uploadDeadline: TestTimeout);
        await using var recovering = new MobileShellViewModel(client, store: store, post: action => action())
            { RecoverToChatList = true };
        recovering.ShowStartupSurface();

        // Heard from once it can no longer answer, the PC leaves the phone's copy, for a chat that isn't open yet.
        recovering.Chat.ApplyStatus(new RemoteChatStatus());
        recovering.ChatList.OpenChatCommand.Execute(new ChatListItemViewModel(new RemoteChat { Id = failed, Title = "Failed" }));

        // The draft the failure left goes behind the copy rather than replacing it.
        Assert.Equal("use tea\n\ntyped meanwhile", recovering.Chat.PromptText);
        Assert.Null(recovering.Chat.CaptureSteerEdits());
    }

    [Fact]
    public async Task SteerEditTextHandedToAChatThatIsntOpenJoinsItsSavedDraftAcrossAReload()
    {
        var open = Guid.NewGuid();
        var edited = Guid.NewGuid();
        var store = new ResumeStore(new MobileResumeState(MobilePage.Chat, LibraryScope.Customize,
            SettingsSection.None, false, open, "", null,
            // A draft left in another chat, and an Edit there whose answer was lost, now too old for the PC to give again.
            RecoveryDrafts: new() { [edited] = "typed meanwhile" },
            SteerEdits: [new MobileResumeSteerEdit(edited, "steer", "request", DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10), "use tea")]));
        static LumiRemoteClient Client() => new("stored-device", "Browser", new ControlledRemoteHandler(),
            requestDeadline: TestTimeout, uploadDeadline: TestTimeout);
        await using (var shell = new MobileShellViewModel(Client(), store: store, post: action => action()))
        {
            shell.ShowStartupSurface();
            // Heard from, the PC leaves the phone's copy in that chat's draft.
            shell.Chat.ApplyStatus(new RemoteChatStatus { ChatId = open });
            await shell.NotifyApplicationDeactivatedAsync();
        }

        // It joins the draft saved for that chat, which the app keeps as before, and isn't kept a second time as the Edit.
        var saved = store.LoadResume("test-token")!;
        Assert.Null(saved.SteerEdits);
        Assert.Equal("use tea\n\ntyped meanwhile", saved.RecoveryDrafts![edited]);

        await using var reloaded = new MobileShellViewModel(Client(), store: store, post: action => action());
        reloaded.ShowStartupSurface();
        reloaded.ChatList.OpenChatCommand.Execute(new ChatListItemViewModel(new RemoteChat { Id = edited, Title = "Edited" }));
        Assert.Equal("use tea\n\ntyped meanwhile", reloaded.Chat.PromptText);
    }

    [Fact]
    public async Task SteerEditTextHandedBackAfterSwitchingComputersIsntDoubledWhenItsChatOpens()
    {
        var edited = Guid.NewGuid();
        var store = new ResumeStore(new MobileResumeState(MobilePage.Chat, LibraryScope.Customize,
            SettingsSection.None, false, edited, "typed meanwhile", null,
            // An Edit whose answer was lost, now too old for the PC to give again.
            SteerEdits: [new MobileResumeSteerEdit(edited, "steer", "request", DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10), "use tea")]));
        static LumiRemoteClient Client() => new("stored-device", "Browser", new ControlledRemoteHandler(),
            requestDeadline: TestTimeout, uploadDeadline: TestTimeout);
        var open = Guid.NewGuid();
        MobileShellViewModel.HubState left;
        await using (var shell = new MobileShellViewModel(Client(), store: store, post: action => action()))
        {
            shell.ShowStartupSurface();
            // Another chat opens, so this one's draft waits in it, and the app switches to another computer.
            shell.Chat.Reset(open, "Open");
            left = shell.ParkHubState();
        }

        // Back on this computer, the chat's draft returns whole, and the PC, heard from, puts the phone's copy in front.
        await using var back = new MobileShellViewModel(Client(), store: store, post: action => action());
        back.RestoreHubState(left);
        back.Chat.ApplyStatus(new RemoteChatStatus { ChatId = open });
        back.ChatList.OpenChatCommand.Execute(new ChatListItemViewModel(new RemoteChat { Id = edited, Title = "Edited" }));

        // The draft saved for the switch is that same draft, so it isn't added again.
        Assert.Equal("use tea\n\ntyped meanwhile", back.Chat.PromptText);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task RecoveredNewChatDraftBelongsToNewChatUntilTheUserReturns(bool visitExistingChat, bool closeList)
    {
        var store = new ResumeStore(new MobileResumeState(MobilePage.Chat, LibraryScope.Customize,
            SettingsSection.None, false, Guid.Empty, "Unsent first message", null));
        static LumiRemoteClient Client() => new("stored-device", "Browser", new ControlledRemoteHandler(),
            requestDeadline: TestTimeout, uploadDeadline: TestTimeout);
        await using (var recovering = new MobileShellViewModel(Client(), store: store, post: action => action())
                     { RecoverToChatList = true })
        {
            recovering.ShowStartupSurface();
            if (visitExistingChat)
            {
                var other = new RemoteChat { Id = Guid.NewGuid(), Title = "Other" };
                recovering.ChatList.OpenChatCommand.Execute(new ChatListItemViewModel(other));
                Assert.Empty(recovering.Chat.PromptText);
                // A crash can happen as soon as the first transcript arrives, before the draft timer.
                Assert.Equal(other.Id, store.LoadResume("test-token")!.ChatId);
            }
        }

        await using var reopened = new MobileShellViewModel(Client(), store: store, post: action => action());
        reopened.ShowStartupSurface();
        if (closeList)
            reopened.IsDrawerOpen = false;
        else
            reopened.ChatList.NewChatCommand.Execute(null);
        Assert.Equal("Unsent first message", reopened.Chat.PromptText);
        reopened.Chat.PromptText = "";
        reopened.ChatList.NewChatCommand.Execute(null);
        Assert.Empty(reopened.Chat.PromptText);
    }

    private sealed class ResumeStore(MobileResumeState? initialState = null) : IMobileSettingsStore, IMobileResumeStore
    {
        private readonly MobileConnectionSettings _settings = new()
        {
            DeviceId = "stored-device", DeviceName = "Browser",
            BaseUrl = BaseUrl, Token = "test-token", HostName = "Fixture PC"
        };
        private MobileResumeState? _state = initialState;

        public MobileConnectionSettings Load() => _settings;
        public void Save(MobileConnectionSettings settings) { }
        public MobileResumeState? LoadResume(string pairingToken) => _state;
        public bool SaveResume(string pairingToken, MobileResumeState state)
        {
            _state = state;
            return true;
        }
    }

    [Fact]
    public async Task ReconnectBootstrap_UsesOneNewSseZeroSnapshotGetsAndOneTranscriptGet()
    {
        var chatId = Guid.NewGuid();
        var snapshot = Snapshot(chatId, "Current");
        var liveEvents = new AsyncSseStream();
        var handler = new ControlledRemoteHandler
        {
            TranscriptResponder = (request, _) => Task.FromResult(
                Transcript(
                    chatId,
                    $"Reconnect {request.Ordinal}",
                    revision: request.Ordinal,
                    0,
                    1,
                    1,
                    [$"reconnect-{request.Ordinal}"]))
        };
        handler.EventResponseFactory = ordinal => ordinal == 1
            ? ControlledRemoteHandler.EventResponse(
                new MemoryStream(
                    Encoding.UTF8.GetBytes(Frame(RemoteProtocol.Events.Snapshot, snapshot)),
                    writable: false))
            : ControlledRemoteHandler.EventResponse(liveEvents);

        await using var shell = CreateConfiguredShell(handler);
        shell.Chat.Reset(chatId, "Current");
        shell.Chat.ApplyTranscript(
            Transcript(chatId, "Current", revision: 0, 0, 1, 1, ["current"]));

        try
        {
            await shell.Client.StartEventStreamAsync();
            Assert.Equal(1, await handler.NextEventRequestAsync());
            var initial = await handler.NextTranscriptRequestAsync();
            Assert.Equal(1, initial.Ordinal);

            Assert.Equal(2, await handler.NextEventRequestAsync());
            liveEvents.Push(Frame(RemoteProtocol.Events.Snapshot, snapshot));
            var reconnect = await handler.NextTranscriptRequestAsync();
            Assert.Equal(2, reconnect.Ordinal);
            Assert.Equal(chatId, reconnect.ChatId);

            Assert.Equal(2, handler.EventRequestCount);
            Assert.Equal(0, handler.SnapshotRequestCount);
            Assert.Equal(2, handler.TranscriptRequestCount);

            var catalogApplied = WaitForPropertyAsync(
                shell.Chat,
                nameof(MobileChatViewModel.StatusText),
                () => shell.Chat.StatusText == "reconnect-catalog-applied");
            liveEvents.Push(Frame(RemoteProtocol.Events.Snapshot, snapshot));
            liveEvents.Push(Frame(
                RemoteProtocol.Events.ChatStatus,
                new RemoteChatStatus
                {
                    ChatId = chatId,
                    StatusText = "reconnect-catalog-applied"
                }));
            await catalogApplied;

            Assert.Equal(2, handler.TranscriptRequestCount);
        }
        finally
        {
            liveEvents.Complete();
        }
    }

    [Fact]
    public async Task PairReconnectSnapshotAndInvalidationBurst_AppliesInitialReadThenOneTrailingGet()
    {
        var chatId = Guid.NewGuid();
        var initial = Transcript(chatId, "INITIAL", revision: 1, 0, 100, 100, ["initial-turn"]);
        var fresh = Transcript(chatId, "FRESH", revision: 2, 0, 100, 100, ["fresh-turn"]);
        var firstResponse = new TaskCompletionSource<RemoteTranscript>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var trailingResponse = new TaskCompletionSource<RemoteTranscript>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var liveEvents = new AsyncSseStream();
        var snapshot = Snapshot(chatId, "Refresh state");
        var handler = new ControlledRemoteHandler
        {
            Snapshot = snapshot,
            TranscriptResponder = (request, _) =>
                request.Ordinal == 1
                    ? firstResponse.Task
                    : trailingResponse.Task
        };
        handler.EventResponseFactory = ordinal => ordinal == 1
            ? ControlledRemoteHandler.EventResponse(
                new MemoryStream(
                    Encoding.UTF8.GetBytes(Frame(RemoteProtocol.Events.Snapshot, snapshot)),
                    writable: false))
            : ControlledRemoteHandler.EventResponse(liveEvents);

        await using var shell = CreateShell(handler);
        try
        {
            await PairAsync(shell);

            var active = await handler.NextTranscriptRequestAsync();
            Assert.Equal(chatId, active.ChatId);
            Assert.Null(active.BeforeMessageIndex);

            Assert.Equal(1, await handler.NextEventRequestAsync());
            Assert.Equal(2, await handler.NextEventRequestAsync());

            Assert.Equal(0, handler.SnapshotRequestCount);

            var burstDrained = WaitForPropertyAsync(
                shell.Chat,
                nameof(MobileChatViewModel.StatusText),
                () => shell.Chat.StatusText == "burst-drained");

            liveEvents.Push(Frame(RemoteProtocol.Events.Snapshot, snapshot));
            for (var revision = 2; revision <= 33; revision++)
            {
                liveEvents.Push(Frame(
                    RemoteProtocol.Events.TranscriptInvalidated,
                    new RemoteTranscriptInvalidated { ChatId = chatId, Revision = revision }));
            }

            // This observable marker is behind every invalidation in the same SSE stream, so reaching
            // it proves the complete burst has entered the refresh state machine before we unblock GET 1.
            liveEvents.Push(Frame(
                RemoteProtocol.Events.ChatStatus,
                new RemoteChatStatus { ChatId = chatId, StatusText = "burst-drained" }));
            await burstDrained;

            Assert.Equal(1, handler.TranscriptRequestCount);
            Assert.Equal(1, handler.ActiveTranscriptRequests);
            Assert.Equal(1, handler.MaxActiveTranscriptRequests);

            var initialApplied = WaitForPropertyAsync(
                shell.Chat,
                // ApplyTranscript changes Title before Turns; IsEmpty is notified after population.
                nameof(MobileChatViewModel.IsEmpty),
                () => shell.Chat.Title == "INITIAL" && !shell.Chat.IsEmpty);

            firstResponse.TrySetResult(initial);

            var trailing = await handler.NextTranscriptRequestAsync();
            Assert.Equal(2, trailing.Ordinal);
            Assert.Equal(chatId, trailing.ChatId);
            Assert.Null(trailing.BeforeMessageIndex);
            await initialApplied;
            Assert.Equal("initial-turn", Assert.Single(shell.Chat.Turns).Id);
            Assert.Equal(1, handler.ActiveTranscriptRequests);

            var freshApplied = WaitForPropertyAsync(
                shell.Chat,
                nameof(MobileChatViewModel.IsEmpty),
                () => shell.Chat.Title == "FRESH" && !shell.Chat.IsEmpty);
            trailingResponse.TrySetResult(fresh);
            await freshApplied;

            Assert.Equal(2, handler.TranscriptRequestCount);
            Assert.Equal(0, handler.ActiveTranscriptRequests);
            Assert.Equal(1, handler.MaxActiveTranscriptRequests);
            Assert.Equal("fresh-turn", Assert.Single(shell.Chat.Turns).Id);
        }
        finally
        {
            firstResponse.TrySetResult(initial);
            trailingResponse.TrySetResult(fresh);
            liveEvents.Complete();
        }
    }

    [Fact]
    public async Task NewServerEpoch_AcceptsALowerRevisionWhileLegacyResponsesStayMonotonic()
    {
        var chatId = Guid.NewGuid();
        var handler = new ControlledRemoteHandler();
        await using var shell = CreateConfiguredShell(handler);
        shell.Chat.Reset(chatId, "Epoch");

        shell.Chat.ApplyTranscript(
            Transcript(
                chatId,
                "OLD-EPOCH",
                revision: 500,
                0,
                1,
                1,
                ["old"],
                revisionEpoch: "server-a"));
        shell.Chat.ApplyTranscript(
            Transcript(
                chatId,
                "NEW-EPOCH",
                revision: 1,
                0,
                1,
                1,
                ["new"],
                revisionEpoch: "server-b"));

        Assert.Equal("NEW-EPOCH", shell.Chat.Title);
        Assert.Equal("new", Assert.Single(shell.Chat.Turns).Id);

        // Missing epochs are the legacy protocol shape. They never reset an established sequence.
        shell.Chat.ApplyTranscript(
            Transcript(
                chatId,
                "LEGACY-STALE",
                revision: 0,
                0,
                1,
                1,
                ["legacy-stale"]));

        Assert.Equal("NEW-EPOCH", shell.Chat.Title);
        Assert.Equal("new", Assert.Single(shell.Chat.Turns).Id);
    }

    [Fact]
    public async Task ChatActivationDoesNotExposeAnEmptyWelcomeBeforeTheTranscriptIsApplied()
    {
        var chatId = Guid.NewGuid();
        var response = new TaskCompletionSource<RemoteTranscript>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ControlledRemoteHandler { TranscriptResponder = (_, _) => response.Task };
        await using var shell = CreateConfiguredShell(handler);
        shell.Chat.Reset(Guid.NewGuid(), "Previous");
        shell.Chat.ApplyTranscript(Transcript(shell.Chat.ChatId, "Previous", 1, 0, 2, 2, ["previous"]));
        var emptyDuringLoad = false;
        shell.Chat.PropertyChanged += (_, args) =>
        {
            if (shell.Chat.ChatId == chatId && args.PropertyName == nameof(MobileChatViewModel.IsEmpty)
                && shell.Chat.IsEmpty)
                emptyDuringLoad = true;
        };

        shell.ChatList.OpenChatCommand.Execute(new ChatListItemViewModel(
            new RemoteChat { Id = chatId, Title = "Next", MessageCount = 2 }));
        Assert.True(shell.Chat.IsLoading);
        Assert.True(shell.Chat.IsInitialLoading);
        Assert.False(shell.IsWelcomeVisible);
        await handler.NextTranscriptRequestAsync();
        var ready = WaitForPropertyAsync(shell.Chat, nameof(MobileChatViewModel.IsLoading),
            () => !shell.Chat.IsLoading);
        response.SetResult(Transcript(chatId, "Next", 1, 0, 2, 2, ["next"]));
        await ready;
        Assert.False(emptyDuringLoad);
        Assert.Equal("next", Assert.Single(shell.Chat.Turns).Id);
        Assert.False(shell.Chat.IsInitialLoading);
    }

    [Fact]
    public async Task SelectingTheCurrentChatKeepsItsRowsDraftAndHistoryWindow()
    {
        var chatId = Guid.NewGuid();
        var handler = new ControlledRemoteHandler();
        await using var shell = CreateConfiguredShell(handler);
        shell.Chat.Reset(chatId, "Current");
        shell.Chat.ApplyTranscript(Transcript(chatId, "Current", 1, 10, 20, 100, ["older-page"]));
        shell.Chat.PromptText = "Keep this draft";
        var turn = Assert.Single(shell.Chat.Turns);
        var resets = 0;
        shell.Chat.ChatSurfaceReset += () => resets++;
        shell.IsDrawerOpen = true;
        shell.ChatList.OpenChatCommand.Execute(new ChatListItemViewModel(
            new RemoteChat { Id = chatId, Title = "Current", MessageCount = 100 }));

        Assert.False(shell.IsDrawerOpen);
        Assert.Same(turn, Assert.Single(shell.Chat.Turns));
        Assert.Equal("Keep this draft", shell.Chat.PromptText);
        Assert.Equal(10, shell.Chat.WindowStartMessageIndex);
        Assert.Equal(0, resets);
        Assert.False(shell.Chat.IsLoading);
        Assert.Equal(0, handler.TranscriptRequestCount);
    }

    [Fact]
    public void InitialCompactHistoryHasA48ItemRenderBudgetWithoutReducingPagingCapacity()
    {
        Assert.Equal(48, RemoteProtocol.InitialCompactTranscriptWindowVisibleItemLimit);
        Assert.Equal(400, RemoteProtocol.CompactTranscriptWindowVisibleItemLimit);
    }

    [Fact]
    public async Task SwitchingChats_CancelsOrIgnoresThePriorWindowAndOnlyAppliesTheNewChat()
    {
        var oldChatId = Guid.NewGuid();
        var newChatId = Guid.NewGuid();
        var staleWindow = Transcript(oldChatId, "STALE-A", revision: 7, 100, 200, 300, ["stale-a"]);
        var newWindow = Transcript(newChatId, "CHAT-B", revision: 1, 0, 20, 20, ["chat-b"]);
        var oldResponse = new TaskCompletionSource<RemoteTranscript>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ControlledRemoteHandler
        {
            TranscriptResponder = (request, _) =>
                request.ChatId == oldChatId
                    ? oldResponse.Task
                    : Task.FromResult(newWindow)
        };

        await using var shell = CreateConfiguredShell(handler);
        shell.Chat.Reset(oldChatId, "Chat A");
        shell.Chat.ApplyTranscript(
            Transcript(oldChatId, "Chat A", revision: 7, 200, 300, 300, ["latest-a"]));
        shell.ChatList.Apply(
        [
            new RemoteChatGroup
            {
                Label = "Today",
                Chats = [new RemoteChat { Id = newChatId, Title = "Chat B" }]
            }
        ]);

        var observedTitles = new ConcurrentQueue<string>();
        shell.Chat.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MobileChatViewModel.Title))
                observedTitles.Enqueue(shell.Chat.Title);
        };

        try
        {
            var priorWindow = shell.LoadEarlierActivityCommand.ExecuteAsync(null);
            var oldRequest = await handler.NextTranscriptRequestAsync();
            Assert.Equal(oldChatId, oldRequest.ChatId);
            Assert.Equal(200, oldRequest.BeforeMessageIndex);
            Assert.Equal(RemoteProtocol.TranscriptWindowRawMessageLimit, oldRequest.MaxMessages);

            var newChatApplied = WaitForPropertyAsync(
                shell.Chat,
                nameof(MobileChatViewModel.Title),
                () => shell.Chat.Title == "CHAT-B");

            var newChat = Assert.Single(Assert.Single(shell.ChatList.Groups).Chats);
            shell.ChatList.OpenChatCommand.Execute(newChat);

            // The fake deliberately ignores the cancelled request token and returns a valid old page.
            // The shell must still reject it by surface generation/chat identity.
            oldResponse.TrySetResult(staleWindow);

            var newRequest = await handler.NextTranscriptRequestAsync();
            Assert.Equal(newChatId, newRequest.ChatId);
            Assert.Null(newRequest.BeforeMessageIndex);
            Assert.Equal(RemoteProtocol.InitialTranscriptWindowRawMessageLimit, newRequest.MaxMessages);

            await newChatApplied;
            await priorWindow;

            Assert.Equal(newChatId, shell.Chat.ChatId);
            Assert.Equal("CHAT-B", shell.Chat.Title);
            Assert.Equal("chat-b", Assert.Single(shell.Chat.Turns).Id);
            Assert.DoesNotContain("STALE-A", observedTitles);
            Assert.Equal(2, handler.TranscriptRequestCount);
            Assert.Equal(1, handler.MaxActiveTranscriptRequests);
        }
        finally
        {
            oldResponse.TrySetResult(staleWindow);
        }
    }

    [Theory]
    [InlineData(404, "Chat not found.")]
    [InlineData(500, "Projection failed.")]
    public async Task TranscriptHttpError_KeepsTheCurrentPageAndDisplaysTheServerError(
        int statusCode,
        string serverError)
    {
        var chatId = Guid.NewGuid();
        var handler = new ControlledRemoteHandler
        {
            TranscriptHttpResponder = (_, _) => Task.FromResult(
                ControlledRemoteHandler.ErrorResponse(
                    (HttpStatusCode)statusCode,
                    serverError))
        };

        await using var shell = CreateConfiguredShell(handler);
        shell.Chat.Reset(chatId, "Current page");
        shell.Chat.ApplyTranscript(
            Transcript(chatId, "Current page", revision: 4, 200, 300, 300, ["current"]));

        await shell.LoadEarlierActivityCommand.ExecuteAsync(null);

        AssertTurnIds(shell, "current");
        Assert.Equal(200, shell.Chat.WindowStartMessageIndex);
        Assert.Equal(300, shell.Chat.WindowEndMessageIndex);
        Assert.Equal(serverError, shell.Chat.TranscriptErrorText);
        Assert.Equal(serverError, shell.Client.StateMessage);
        Assert.Equal(RemoteLinkState.Error, shell.Client.State);
        Assert.False(shell.Chat.IsLoading);
    }

    [Theory]
    [InlineData(404, "Chat not found.")]
    [InlineData(500, "Projection failed.")]
    public async Task TranscriptHttpError_DoesNotDemoteAHealthyEventStream(
        int statusCode,
        string serverError)
    {
        var handler = new ControlledRemoteHandler
        {
            TranscriptHttpResponder = (_, _) => Task.FromResult(
                ControlledRemoteHandler.ErrorResponse(
                    (HttpStatusCode)statusCode,
                    serverError))
        };
        await using var client = new LumiRemoteClient("device", "Phone", handler);
        client.Configure(BaseUrl, "test-token");
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.StateChanged += (state, _) =>
        {
            if (state == RemoteLinkState.Connected)
                connected.TrySetResult();
        };

        await client.StartEventStreamAsync();
        Assert.Equal(1, await handler.NextEventRequestAsync());
        handler.LiveEvents.Push(Frame(RemoteProtocol.Events.Snapshot, new RemoteSnapshot()));
        await connected.Task.WaitAsync(TestTimeout);
        var transcript = await client.GetTranscriptAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Null(transcript);
        Assert.Equal(RemoteLinkState.Connected, client.State);
        Assert.Equal(serverError, client.StateMessage);
    }

    [Fact]
    public async Task TranscriptForTheWrongChat_DoesNotMutateNavigationOrTheCurrentPage()
    {
        var chatId = Guid.NewGuid();
        var handler = new ControlledRemoteHandler
        {
            TranscriptResponder = (_, _) => Task.FromResult(
                Transcript(
                    Guid.NewGuid(),
                    "WRONG CHAT",
                    revision: 10,
                    100,
                    200,
                    300,
                    ["wrong"]))
        };

        await using var shell = CreateConfiguredShell(handler);
        shell.Chat.Reset(chatId, "Current page");
        shell.Chat.ApplyTranscript(
            Transcript(chatId, "Current page", revision: 9, 200, 300, 300, ["current"]));

        await shell.LoadEarlierActivityCommand.ExecuteAsync(null);

        AssertTurnIds(shell, "current");
        Assert.Equal(200, shell.Chat.WindowStartMessageIndex);
        Assert.Equal(300, shell.Chat.WindowEndMessageIndex);
        Assert.Contains(
            "different chat",
            shell.Chat.TranscriptErrorText,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OlderWindow_LiveDeltaAndInvalidationOnlyMarkNewerActivity()
    {
        var chatId = Guid.NewGuid();
        var handler = new ControlledRemoteHandler();
        await using var shell = CreateConfiguredShell(handler);
        shell.Chat.Reset(chatId, "Older activity");
        shell.Chat.ApplyTranscript(
            Transcript(chatId, "Older activity", revision: 4, 0, 100, 300, ["older-turn"]));

        var connectedMarkedNewer = WaitForPropertyAsync(
            shell.Chat,
            nameof(MobileChatViewModel.HasNewerActivity),
            () => shell.Chat.HasNewerActivity);

        await shell.Client.StartEventStreamAsync();
        Assert.Equal(1, await handler.NextEventRequestAsync());
        handler.LiveEvents.Push(Frame(RemoteProtocol.Events.Snapshot, new RemoteSnapshot()));
        await connectedMarkedNewer;

        // The connection's bootstrap snapshot is also a freshness hint for an old page. Clear it so
        // each later live event is independently observable below.
        shell.Chat.HasNewerActivity = false;
        Assert.Equal(0, handler.TranscriptRequestCount);

        var deltaMarkedNewer = WaitForPropertyAsync(
            shell.Chat,
            nameof(MobileChatViewModel.HasNewerActivity),
            () => shell.Chat.HasNewerActivity);
        handler.LiveEvents.Push(Frame(
            RemoteProtocol.Events.StreamDelta,
            new RemoteStreamDelta
            {
                ChatId = chatId,
                ItemId = "older-turn-item",
                Text = "new tail text"
            }));
        await deltaMarkedNewer;

        AssertOlderWindowWasNotMovedOrMutated(shell);
        Assert.Equal(0, handler.TranscriptRequestCount);

        shell.Chat.HasNewerActivity = false;
        var invalidationMarkedNewer = WaitForPropertyAsync(
            shell.Chat,
            nameof(MobileChatViewModel.HasNewerActivity),
            () => shell.Chat.HasNewerActivity);
        handler.LiveEvents.Push(Frame(
            RemoteProtocol.Events.TranscriptInvalidated,
            new RemoteTranscriptInvalidated { ChatId = chatId, Revision = 5 }));
        await invalidationMarkedNewer;

        AssertOlderWindowWasNotMovedOrMutated(shell);
        Assert.Equal(0, handler.TranscriptRequestCount);
    }

    [Fact]
    public async Task InvalidationBurst_DoesNotSupersedeBlockedEarlierNavigation()
    {
        var chatId = Guid.NewGuid();
        var earlier = Transcript(
            chatId,
            "History",
            revision: 12,
            100,
            200,
            300,
            ["earlier"]);
        var blockedEarlier = new TaskCompletionSource<RemoteTranscript>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ControlledRemoteHandler
        {
            TranscriptResponder = (_, _) => blockedEarlier.Task
        };

        await using var shell = CreateConfiguredShell(handler);
        var connected = WaitForPropertyAsync(
            shell,
            nameof(MobileShellViewModel.IsConnected),
            () => shell.IsConnected);
        await shell.Client.StartEventStreamAsync();
        Assert.Equal(1, await handler.NextEventRequestAsync());
        handler.LiveEvents.Push(Frame(RemoteProtocol.Events.Snapshot, new RemoteSnapshot()));
        await connected;

        // A marker read from the event stream can only arrive after the Connected callback has
        // finished issuing its empty-chat resync work.
        var streamReady = WaitForPropertyAsync(
            shell.Chat,
            nameof(MobileChatViewModel.StatusText),
            () => shell.Chat.StatusText == "stream-ready");
        handler.LiveEvents.Push(Frame(
            RemoteProtocol.Events.ChatStatus,
            new RemoteChatStatus { StatusText = "stream-ready" }));
        await streamReady;

        try
        {
            shell.Chat.Reset(chatId, "History");
            shell.Chat.ApplyTranscript(
                Transcript(chatId, "History", revision: 11, 200, 300, 300, ["latest"]));

            var navigation = shell.LoadEarlierActivityCommand.ExecuteAsync(null);
            var request = await handler.NextTranscriptRequestAsync();
            Assert.Equal(200, request.BeforeMessageIndex);

            var burstDrained = WaitForPropertyAsync(
                shell.Chat,
                nameof(MobileChatViewModel.StatusText),
                () => shell.Chat.StatusText == "navigation-burst-drained");
            for (var revision = 12; revision < 40; revision++)
            {
                handler.LiveEvents.Push(Frame(
                    RemoteProtocol.Events.TranscriptInvalidated,
                    new RemoteTranscriptInvalidated
                    {
                        ChatId = chatId,
                        RevisionEpoch = "server-a",
                        Revision = revision
                    }));
            }

            handler.LiveEvents.Push(Frame(
                RemoteProtocol.Events.ChatStatus,
                new RemoteChatStatus
                {
                    ChatId = chatId,
                    StatusText = "navigation-burst-drained"
                }));
            await burstDrained;

            Assert.Equal(1, handler.TranscriptRequestCount);
            Assert.True(shell.Chat.HasNewerActivity);

            blockedEarlier.TrySetResult(earlier);
            await navigation;

            AssertTurnIds(shell, "earlier");
            Assert.False(shell.Chat.IsLatestWindow);
            Assert.True(shell.Chat.HasNewerActivity);
            Assert.Equal(1, handler.TranscriptRequestCount);
            Assert.Equal(new int?[] { 200 }, handler.RequestedBeforeMessageIndices.ToArray());
        }
        finally
        {
            blockedEarlier.TrySetResult(earlier);
        }
    }

    [Fact]
    public async Task DeferredUpdate_AfterLatestNavigationApplies_QueuesOneTrailingLatestGet()
    {
        var chatId = Guid.NewGuid();
        var navigationResponse = new TaskCompletionSource<RemoteTranscript>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var trailingResponse = new TaskCompletionSource<RemoteTranscript>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ControlledRemoteHandler
        {
            TranscriptResponder = (request, _) => request.Ordinal switch
            {
                1 => navigationResponse.Task,
                2 => trailingResponse.Task,
                _ => throw new InvalidOperationException($"Unexpected request {request.Ordinal}.")
            }
        };

        await using var shell = CreateConfiguredShell(handler);
        shell.Chat.Reset(chatId, "History");
        shell.Chat.ApplyTranscript(
            Transcript(chatId, "History", revision: 10, 100, 200, 300, ["older"]));

        var navigation = shell.ReturnToLatestCommand.ExecuteAsync(null);
        var latestRequest = await handler.NextTranscriptRequestAsync();
        Assert.Null(latestRequest.BeforeMessageIndex);

        var deferred = shell.RefreshTranscriptAsync();
        Assert.True(shell.Chat.HasNewerActivity);
        Assert.Equal(1, handler.TranscriptRequestCount);

        navigationResponse.TrySetResult(
            Transcript(
                chatId,
                "History",
                revision: 11,
                200,
                300,
                300,
                ["captured-before-update"]));

        var trailingRequest = await handler.NextTranscriptRequestAsync();
        Assert.Null(trailingRequest.BeforeMessageIndex);
        AssertTurnIds(shell, "captured-before-update");
        Assert.True(shell.Chat.IsLatestWindow);
        Assert.True(shell.Chat.HasNewerActivity);
        Assert.Equal(2, handler.TranscriptRequestCount);

        trailingResponse.TrySetResult(
            Transcript(
                chatId,
                "History",
                revision: 12,
                201,
                301,
                301,
                ["fresh-latest"]));
        await Task.WhenAll(navigation, deferred);

        AssertTurnIds(shell, "fresh-latest");
        Assert.True(shell.Chat.IsLatestWindow);
        Assert.False(shell.Chat.HasNewerActivity);
        Assert.Equal(new int?[] { null, null }, handler.RequestedBeforeMessageIndices.ToArray());
    }

    [Fact]
    public async Task EarlierNewerAndLatestNavigation_UsesExclusiveCursorsAndReplacesTurns()
    {
        var chatId = Guid.NewGuid();
        var handler = new ControlledRemoteHandler
        {
            TranscriptResponder = (request, _) => Task.FromResult(request.BeforeMessageIndex switch
            {
                100 => Transcript(chatId, "History", revision: 9, 0, 100, 300, ["oldest"]),
                200 => Transcript(chatId, "History", revision: 9, 100, 200, 300, ["middle-1", "middle-2"]),
                null => Transcript(chatId, "History", revision: 9, 200, 300, 300, ["latest"]),
                _ => throw new InvalidOperationException(
                    $"Unexpected beforeMessageIndex={request.BeforeMessageIndex}.")
            })
        };

        await using var shell = CreateConfiguredShell(handler);
        shell.Chat.Reset(chatId, "History");
        shell.Chat.ApplyTranscript(
            Transcript(chatId, "History", revision: 9, 200, 300, 300, ["latest"]));

        await ExecuteAndAssertRequestAsync(
            shell.LoadEarlierActivityCommand.ExecuteAsync(null),
            handler,
            expectedBefore: 200);
        AssertTurnIds(shell, "middle-1", "middle-2");

        await ExecuteAndAssertRequestAsync(
            shell.LoadEarlierActivityCommand.ExecuteAsync(null),
            handler,
            expectedBefore: 100);
        AssertTurnIds(shell, "oldest");

        await ExecuteAndAssertRequestAsync(
            shell.LoadNewerActivityCommand.ExecuteAsync(null),
            handler,
            expectedBefore: 200);
        AssertTurnIds(shell, "middle-1", "middle-2");

        await ExecuteAndAssertRequestAsync(
            shell.ReturnToLatestCommand.ExecuteAsync(null),
            handler,
            expectedBefore: null);
        AssertTurnIds(shell, "latest");

        Assert.Equal(
            new int?[] { 200, 100, 200, null },
            handler.RequestedBeforeMessageIndices.ToArray());
        Assert.True(shell.Chat.IsLatestWindow);
        Assert.False(shell.Chat.HasLaterMessages);
        Assert.False(shell.Chat.HasNewerActivity);
    }

    [Fact]
    public async Task NewerNavigation_UsesThePreviousWindowEndAfterMessagesAppend()
    {
        var chatId = Guid.NewGuid();
        var handler = new ControlledRemoteHandler
        {
            TranscriptResponder = (request, _) => Task.FromResult(request.BeforeMessageIndex switch
            {
                200 => Transcript(
                    chatId,
                    "History",
                    revision: 10,
                    100,
                    200,
                    300,
                    ["earlier"]),
                300 => Transcript(
                    chatId,
                    "History",
                    revision: 11,
                    200,
                    300,
                    350,
                    ["stable-newer"]),
                null => Transcript(
                    chatId,
                    "History",
                    revision: 11,
                    250,
                    350,
                    350,
                    ["live-latest"]),
                _ => throw new InvalidOperationException(
                    $"Unexpected beforeMessageIndex={request.BeforeMessageIndex}.")
            })
        };

        await using var shell = CreateConfiguredShell(handler);
        shell.Chat.Reset(chatId, "History");
        shell.Chat.ApplyTranscript(
            Transcript(chatId, "History", revision: 10, 200, 300, 300, ["old-latest"]));

        await ExecuteAndAssertRequestAsync(
            shell.LoadEarlierActivityCommand.ExecuteAsync(null),
            handler,
            expectedBefore: 200);
        AssertTurnIds(shell, "earlier");

        // Fifty messages arrive while the user is reading [100,200]. Newer must return to the exact
        // old tail [200,300], not jump to the moving latest [250,350].
        await ExecuteAndAssertRequestAsync(
            shell.LoadNewerActivityCommand.ExecuteAsync(null),
            handler,
            expectedBefore: 300);
        AssertTurnIds(shell, "stable-newer");
        Assert.False(shell.Chat.IsLatestWindow);

        await ExecuteAndAssertRequestAsync(
            shell.ReturnToLatestCommand.ExecuteAsync(null),
            handler,
            expectedBefore: null);
        AssertTurnIds(shell, "live-latest");

        Assert.Equal(
            new int?[] { 200, 300, null },
            handler.RequestedBeforeMessageIndices.ToArray());
    }

    [Fact]
    public async Task CompletingARefreshWhileResettingTheChat_DoesNotRaceCtsDisposal()
    {
        const int iterations = 250;
        var pendingResponses =
            Channel.CreateUnbounded<(TranscriptRequest Request, TaskCompletionSource<RemoteTranscript> Response)>();
        var handler = new ControlledRemoteHandler
        {
            TranscriptResponder = (request, _) =>
            {
                var response = new TaskCompletionSource<RemoteTranscript>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                pendingResponses.Writer.TryWrite((request, response));
                return response.Task;
            }
        };

        // Race network completion and CTS disposal with reset, not two writers to the UI's Turns collection.
        var ui = new object();
        void OnUi(Action action)
        {
            lock (ui)
                action();
        }

        await using var shell = CreateShell(handler, OnUi);
        shell.Client.Configure(BaseUrl, "test-token");
        for (var iteration = 0; iteration < iterations; iteration++)
        {
            var chatId = Guid.NewGuid();
            shell.Chat.Reset(chatId, $"Chat {iteration}");
            shell.Chat.ApplyTranscript(
                Transcript(
                    chatId,
                    $"Chat {iteration}",
                    revision: iteration + 1,
                    100,
                    200,
                    200,
                    [$"latest-{iteration}"]));

            var navigation = shell.LoadEarlierActivityCommand.ExecuteAsync(null);
            var request = await handler.NextTranscriptRequestAsync();
            var pending = await pendingResponses.Reader
                .ReadAsync()
                .AsTask()
                .WaitAsync(TestTimeout);
            Assert.Equal(request, pending.Request);

            using var start = new ManualResetEventSlim();
            var complete = Task.Run(() =>
            {
                start.Wait();
                pending.Response.TrySetResult(
                    Transcript(
                        chatId,
                        $"Chat {iteration}",
                        revision: iteration + 1,
                        0,
                        100,
                        200,
                        [$"earlier-{iteration}"]));
            });
            var reset = Task.Run(() =>
            {
                start.Wait();
                OnUi(() => shell.ChatList.NewChatCommand.Execute(null));
            });

            start.Set();
            await Task.WhenAll(complete, reset);
            await navigation;
            Assert.Equal(Guid.Empty, shell.Chat.ChatId);
        }

        Assert.Equal(iterations, handler.TranscriptRequestCount);
        Assert.Equal(1, handler.MaxActiveTranscriptRequests);
    }

    [Fact]
    public async Task StartingTheEventStreamWhileDisposing_DoesNotRestartDisposedClient()
    {
        const int racers = 32;
        var firstStream = new AsyncSseStream();
        var handler = new ControlledRemoteHandler
        {
            EventResponseFactory = _ =>
                ControlledRemoteHandler.EventResponse(firstStream)
        };
        await using var client = new LumiRemoteClient("device", "Phone", handler);
        client.Configure(BaseUrl, "test-token");
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.StateChanged += (state, _) =>
        {
            if (state == RemoteLinkState.Connected)
                connected.TrySetResult();
        };
        await client.StartEventStreamAsync();
        Assert.Equal(1, await handler.NextEventRequestAsync());
        firstStream.Push(Frame(RemoteProtocol.Events.Snapshot, new RemoteSnapshot()));
        await connected.Task.WaitAsync(TestTimeout);

        using var start = new ManualResetEventSlim();
        var starts = Enumerable.Range(0, racers)
            .Select(_ => Task.Run(async () =>
            {
                start.Wait();
                await client.StartEventStreamAsync();
            }))
            .ToArray();
        var dispose = Task.Run(async () =>
        {
            start.Wait();
            await client.DisposeAsync();
        });

        start.Set();
        await Task.WhenAll(starts.Append(dispose));
        var requestsAfterDispose = handler.EventRequestCount;

        await client.StartEventStreamAsync();

        Assert.Equal(requestsAfterDispose, handler.EventRequestCount);
        Assert.Equal(RemoteLinkState.Disconnected, client.State);
    }

    private static async Task ExecuteAndAssertRequestAsync(
        Task command,
        ControlledRemoteHandler handler,
        int? expectedBefore)
    {
        var request = await handler.NextTranscriptRequestAsync();
        Assert.Equal(expectedBefore, request.BeforeMessageIndex);
        await command;
    }

    private static void AssertOlderWindowWasNotMovedOrMutated(MobileShellViewModel shell)
    {
        Assert.True(shell.Chat.HasNewerActivity);
        Assert.False(shell.Chat.IsLatestWindow);
        Assert.Equal(0, shell.Chat.WindowStartMessageIndex);
        Assert.Equal(100, shell.Chat.WindowEndMessageIndex);
        Assert.Equal(300, shell.Chat.TotalRawMessageCount);

        var item = Assert.IsType<AssistantItemViewModel>(
            Assert.Single(Assert.Single(shell.Chat.Turns).Items));
        Assert.Equal("older-turn", item.Text);
    }

    private static void AssertTurnIds(MobileShellViewModel shell, params string[] expected) =>
        Assert.Equal(expected, shell.Chat.Turns.Select(turn => turn.Id));

    private static MobileShellViewModel CreateShell(ControlledRemoteHandler handler, Action<Action>? post = null)
    {
        var storePath = Path.Combine(
            Path.GetTempPath(),
            "lumi-mobile-refresh-tests",
            Guid.NewGuid().ToString("n"));
        var client = new LumiRemoteClient(
            "refresh-state-device",
            "Refresh State Phone",
            handler,
            requestDeadline: TestTimeout,
            uploadDeadline: TestTimeout);

        return new MobileShellViewModel(
            client,
            new LumiDiscoveryClient(),
            new MobileSettingsStore(storePath),
            post ?? (action => action()));
    }

    private static MobileShellViewModel CreateConfiguredShell(ControlledRemoteHandler handler)
    {
        var shell = CreateShell(handler);
        shell.Client.Configure(BaseUrl, "test-token");
        return shell;
    }

    private static async Task PairAsync(MobileShellViewModel shell)
    {
        shell.Connect.ManualAddress = BaseUrl;
        shell.Connect.AllowInsecureLanDiscovery = true;
        await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
        Assert.Equal(ConnectStep.EnterCode, shell.Connect.Step);

        shell.Connect.PairingCode = "123456";
        await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);
        Assert.True(shell.IsPaired);
    }

    private static RemoteSnapshot Snapshot(Guid chatId, string title) =>
        new()
        {
            HostName = "TEST-PC",
            IsConnected = true,
            ActiveChatId = chatId,
            ActiveChat = new RemoteChat { Id = chatId, Title = title },
            Chats = new RemoteChatPage
            {
                TotalCount = 1,
                Groups =
                [
                    new RemoteChatGroup
                    {
                        Label = "Today",
                        Chats = [new RemoteChat { Id = chatId, Title = title }]
                    }
                ]
            }
        };

    private static RemoteTranscript Transcript(
        Guid chatId,
        string title,
        long revision,
        int windowStart,
        int windowEnd,
        int total,
        IReadOnlyList<string> turnIds,
        string? revisionEpoch = null) =>
        new()
        {
            ChatId = chatId,
            Title = title,
            RevisionEpoch = revisionEpoch,
            Revision = revision,
            WindowStartMessageIndex = windowStart,
            WindowEndMessageIndex = windowEnd,
            TotalRawMessageCount = total,
            HasEarlierMessages = windowStart > 0,
            HasLaterMessages = windowEnd < total,
            IsLatestWindow = windowEnd == total,
            Turns =
            [
                .. turnIds.Select(turnId => new RemoteTranscriptTurn
                {
                    Id = turnId,
                    Items =
                    [
                        new RemoteTranscriptItem
                        {
                            Id = $"{turnId}-item",
                            Kind = RemoteProtocol.ItemKinds.Assistant,
                            Text = turnId
                        }
                    ]
                })
            ],
            Status = new RemoteChatStatus { ChatId = chatId }
        };

    private static string Frame<T>(
        string eventName,
        T value)
    {
        var json = value switch
        {
            RemoteSnapshot snapshot =>
                JsonSerializer.Serialize(WithScopedEvents(snapshot), RemoteJsonContext.Default.RemoteSnapshot),
            RemoteChatPage chats =>
                JsonSerializer.Serialize(chats, RemoteJsonContext.Default.RemoteChatPage),
            RemoteChatStatus status =>
                JsonSerializer.Serialize(status, RemoteJsonContext.Default.RemoteChatStatus),
            RemoteStreamDelta delta =>
                JsonSerializer.Serialize(delta, RemoteJsonContext.Default.RemoteStreamDelta),
            RemoteTranscriptInvalidated invalidated =>
                JsonSerializer.Serialize(
                    invalidated,
                    RemoteJsonContext.Default.RemoteTranscriptInvalidated),
            _ => throw new InvalidOperationException($"Unsupported event payload {typeof(T).Name}.")
        };

        return new RemoteEventFrame(eventName, json).ToWire();
    }

    private static RemoteSnapshot WithScopedEvents(RemoteSnapshot snapshot)
    {
        if (snapshot.Capabilities.Count == 0)
            snapshot.Capabilities.Add(RemoteProtocol.Capabilities.ScopedEventsV1);
        return snapshot;
    }

    private static async Task WaitForPropertyAsync(
        INotifyPropertyChanged source,
        string propertyName,
        Func<bool> condition)
    {
        if (condition())
            return;

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PropertyChangedEventHandler? handler = null;
        handler = (_, args) =>
        {
            if ((args.PropertyName is null || args.PropertyName == propertyName) && condition())
                reached.TrySetResult();
        };

        source.PropertyChanged += handler;
        try
        {
            if (condition())
                reached.TrySetResult();

            await reached.Task.WaitAsync(TestTimeout);
        }
        finally
        {
            source.PropertyChanged -= handler;
        }
    }

    private sealed record TranscriptRequest(
        int Ordinal,
        Guid ChatId,
        int? BeforeMessageIndex,
        int MaxMessages);

    private sealed class ControlledRemoteHandler : HttpMessageHandler
    {
        private readonly Channel<TranscriptRequest> _transcriptRequests =
            Channel.CreateUnbounded<TranscriptRequest>();
        private readonly Channel<int> _eventRequests = Channel.CreateUnbounded<int>();
        private readonly Channel<RemoteCommand> _commands = Channel.CreateUnbounded<RemoteCommand>();
        private int _transcriptRequestCount;
        private int _snapshotRequestCount;
        private int _eventRequestCount;
        private int _activeTranscriptRequests;
        private int _maxActiveTranscriptRequests;

        public RemoteSnapshot Snapshot { get; set; } = new();

        public AsyncSseStream LiveEvents { get; } = new();

        public Func<TranscriptRequest, CancellationToken, Task<RemoteTranscript>> TranscriptResponder
        {
            get;
            set;
        } = (_, _) => Task.FromResult(new RemoteTranscript());

        public Func<TranscriptRequest, CancellationToken, Task<HttpResponseMessage>>?
            TranscriptHttpResponder { get; set; }

        public Func<int, HttpResponseMessage>? EventResponseFactory { get; set; }

        public ConcurrentQueue<int?> RequestedBeforeMessageIndices { get; } = new();

        public int TranscriptRequestCount => Volatile.Read(ref _transcriptRequestCount);

        public int ActiveTranscriptRequests => Volatile.Read(ref _activeTranscriptRequests);

        public int MaxActiveTranscriptRequests => Volatile.Read(ref _maxActiveTranscriptRequests);

        public int EventRequestCount => Volatile.Read(ref _eventRequestCount);

        public int SnapshotRequestCount => Volatile.Read(ref _snapshotRequestCount);

        public Task<TranscriptRequest> NextTranscriptRequestAsync() =>
            _transcriptRequests.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);

        public Task<int> NextEventRequestAsync() =>
            _eventRequests.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);

        public Task<RemoteCommand> NextCommandAsync() =>
            _commands.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath;
            switch (path)
            {
                case RemoteProtocol.Routes.Hello:
                    return JsonResponse(
                        JsonSerializer.Serialize(
                            new RemoteHello
                            {
                                Capabilities = [RemoteProtocol.Capabilities.ScopedEventsV1],
                                HostName = "TEST-PC",
                                UserName = "Tester",
                                IsPaired = request.Headers.TryGetValues(
                                        RemoteProtocol.DeviceTokenHeader,
                                        out var tokens)
                                    && tokens.Contains("test-token", StringComparer.Ordinal)
                            },
                            RemoteJsonContext.Default.RemoteHello));

                case RemoteProtocol.Routes.Pair:
                    return JsonResponse(
                        JsonSerializer.Serialize(
                            new RemotePairResponse
                            {
                                Ok = true,
                                Token = "test-token",
                                HostName = "TEST-PC",
                                UserName = "Tester"
                            },
                            RemoteJsonContext.Default.RemotePairResponse));

                case RemoteProtocol.Routes.Snapshot:
                {
                    Interlocked.Increment(ref _snapshotRequestCount);
                    return JsonResponse(
                        JsonSerializer.Serialize(
                            WithScopedEvents(Snapshot),
                            RemoteJsonContext.Default.RemoteSnapshot));
                }

                case RemoteProtocol.Routes.Transcript:
                    return await HandleTranscriptAsync(request, cancellationToken).ConfigureAwait(false);

                case RemoteProtocol.Routes.Command:
                {
                    var body = await request.Content!
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);
                    var command = JsonSerializer.Deserialize(
                        body,
                        RemoteJsonContext.Default.RemoteCommand);
                    if (command is not null)
                        _commands.Writer.TryWrite(command);

                    return JsonResponse(
                        JsonSerializer.Serialize(
                            new RemoteCommandResult { Ok = true },
                            RemoteJsonContext.Default.RemoteCommandResult));
                }

                case RemoteProtocol.Routes.Subscription:
                    return JsonResponse("{}");

                case RemoteProtocol.Routes.Events:
                {
                    var ordinal = Interlocked.Increment(ref _eventRequestCount);
                    _eventRequests.Writer.TryWrite(ordinal);
                    return EventResponseFactory?.Invoke(ordinal) ?? EventResponse(LiveEvents);
                }

                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private async Task<HttpResponseMessage> HandleTranscriptAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var ordinal = Interlocked.Increment(ref _transcriptRequestCount);
            var chatId = Guid.Parse(QueryValue(request.RequestUri!, "chatId")!);
            var beforeValue = QueryValue(request.RequestUri!, "beforeMessageIndex");
            int? beforeMessageIndex = beforeValue is null ? null : int.Parse(beforeValue);
            var limitValue = QueryValue(request.RequestUri!, "limit");
            var maxMessages = limitValue is null
                ? RemoteProtocol.TranscriptWindowRawMessageLimit
                : int.Parse(limitValue);
            var transcriptRequest = new TranscriptRequest(
                ordinal,
                chatId,
                beforeMessageIndex,
                maxMessages);

            RequestedBeforeMessageIndices.Enqueue(beforeMessageIndex);
            var active = Interlocked.Increment(ref _activeTranscriptRequests);
            UpdateMaximum(ref _maxActiveTranscriptRequests, active);
            _transcriptRequests.Writer.TryWrite(transcriptRequest);

            try
            {
                if (TranscriptHttpResponder is not null)
                {
                    return await TranscriptHttpResponder(transcriptRequest, cancellationToken)
                        .ConfigureAwait(false);
                }

                var transcript = await TranscriptResponder(transcriptRequest, cancellationToken)
                    .ConfigureAwait(false);
                return JsonResponse(
                    JsonSerializer.Serialize(
                        transcript,
                        RemoteJsonContext.Default.RemoteTranscript));
            }
            finally
            {
                Interlocked.Decrement(ref _activeTranscriptRequests);
            }
        }

        public static HttpResponseMessage EventResponse(Stream stream)
        {
            var content = new StreamContent(stream);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }

        public static HttpResponseMessage ErrorResponse(
            HttpStatusCode statusCode,
            string message) =>
            new(statusCode)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(
                        new RemoteCommandResult { Ok = false, Error = message },
                        RemoteJsonContext.Default.RemoteCommandResult),
                    Encoding.UTF8,
                    "application/json")
            };

        private static HttpResponseMessage JsonResponse(string json) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };

        private static string? QueryValue(Uri uri, string name)
        {
            foreach (var segment in uri.Query.TrimStart('?')
                         .Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = segment.IndexOf('=');
                var key = separator < 0 ? segment : segment[..separator];
                if (!string.Equals(
                        Uri.UnescapeDataString(key),
                        name,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                return separator < 0
                    ? ""
                    : Uri.UnescapeDataString(segment[(separator + 1)..]);
            }

            return null;
        }

        private static void UpdateMaximum(ref int maximum, int candidate)
        {
            while (true)
            {
                var current = Volatile.Read(ref maximum);
                if (candidate <= current)
                    return;

                if (Interlocked.CompareExchange(ref maximum, candidate, current) == current)
                    return;
            }
        }
    }

    private sealed class AsyncSseStream : Stream
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>(
            new UnboundedChannelOptions { SingleReader = true });
        private byte[]? _current;
        private int _currentOffset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public void Push(string wire)
        {
            if (!_chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(wire)))
                throw new InvalidOperationException("The SSE stream is already closed.");
        }

        public void Complete() => _chunks.Writer.TryComplete();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            while (_current is null || _currentOffset >= _current.Length)
            {
                if (!await _chunks.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return 0;

                if (!_chunks.Reader.TryRead(out _current))
                    continue;

                _currentOffset = 0;
            }

            var count = Math.Min(buffer.Length, _current.Length - _currentOffset);
            _current.AsMemory(_currentOffset, count).CopyTo(buffer);
            _currentOffset += count;
            return count;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Complete();

            base.Dispose(disposing);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}

[Collection("Headless mobile UI")]
public sealed class BoundedTranscriptRenderRegressionTests
{
    private const int RunLength = 800;
    private const int LatestSteps = 24;

    [Fact]
    public async Task ReplacingALongRunOfWork_UpdatesItInPlace()
    {
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;

        await session.Dispatch(async () =>
        {
            MobileShellViewModel? shell = null;
            Window? window = null;
            try
            {
                shell = new MobileShellViewModel(
                    store: session.NewStore(),
                    post: action => action());
                shell.IsPaired = true;
                var chatId = Guid.NewGuid();
                shell.Chat.Reset(chatId, "A long run of work");
                shell.Chat.ApplyTranscript(LongRunOfWork(chatId, revision: 1));

                window = new Window
                {
                    Width = 412,
                    Height = 892,
                    Content = new ChatDetailView { DataContext = shell }
                };
                window.Show();
                Pump(window);

                // Replacing the same bounded response must update the existing graph, not append a
                // second set of rows or controls.
                shell.Chat.ApplyTranscript(LongRunOfWork(chatId, revision: 2));
                Pump(window);

                var turn = Assert.Single(shell.Chat.Turns);
                Assert.Equal(LatestSteps, turn.Items.OfType<StepCardViewModel>().Count());
                Assert.Single(turn.Items.OfType<WorkSummaryItemViewModel>());

                var cards = window.GetVisualDescendants().OfType<StrataThink>().ToList();
                Assert.Equal(LatestSteps, cards.Count);

                var totalControls = window.GetVisualDescendants().OfType<Control>().Count() + 1;
                var maximumExpectedControls = LatestSteps * 25 + 500;
                Assert.True(
                    totalControls <= maximumExpectedControls,
                    $"A run of {RunLength} steps materialized {totalControls:N0} controls.");
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                window?.Close();
                if (shell is not null)
                    await shell.DisposeAsync();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    private static RemoteTranscript LongRunOfWork(Guid chatId, long revision) => new()
    {
        ChatId = chatId,
        Title = "A long run of work",
        Revision = revision,
        IsLatestWindow = true,
        Turns =
        [
            new RemoteTranscriptTurn
            {
                Id = "tool-turn",
                HasWorkCards = true,
                Items =
                [
                    new RemoteTranscriptItem
                    {
                        Id = "work",
                        Kind = RemoteProtocol.ItemKinds.Activity,
                        Cards = Enumerable.Range(0, RunLength).Select(index => new RemoteWorkCard
                        {
                            Id = $"tool-{index}",
                            Kind = RemoteProtocol.WorkCardKinds.Step,
                            Label = $"Tool {index}"
                        }).ToList()
                    }
                ]
            }
        ],
        Status = new RemoteChatStatus { ChatId = chatId }
    };
    private static void Pump(Window window)
    {
        window.InvalidateMeasure();
        Dispatcher.UIThread.RunJobs();
    }
}
