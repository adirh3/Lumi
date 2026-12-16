using System.Text.Json;
using Lumi.Mobile.Localization;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

public sealed class MobileUnreadSyncTests
{
    [Fact]
    public void AccessibilityNameTracksTitleRunningBackgroundActivityAndUnread()
    {
        var row = new ChatListItemViewModel(new RemoteChat { Title = "Draft" });
        var notifications = new List<string?>();
        row.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);
        Assert.Equal("Draft", row.AccessibilityName);

        row.Title = "Release";
        row.IsRunning = true;
        row.HasUnreadMessages = true;
        Assert.Equal("Release, Running, Unread", row.AccessibilityName);
        Assert.Equal(3, notifications.Count(name => name == nameof(row.AccessibilityName)));

        row.IsRunning = false;
        row.HasUnreadMessages = false;
        Assert.Equal("Release", row.AccessibilityName);
        Assert.Equal(5, notifications.Count(name => name == nameof(row.AccessibilityName)));

        row.IsSessionActive = true;
        row.HasUnreadMessages = true;
        Assert.Equal($"Release, {ChatSessionStrings.ReadyWithBackgroundActivity}, Unread", row.AccessibilityName);
        Assert.Equal(7, notifications.Count(name => name == nameof(row.AccessibilityName)));
        row.IsSessionActive = false;
        Assert.Equal("Release, Unread", row.AccessibilityName);
        Assert.Equal(8, notifications.Count(name => name == nameof(row.AccessibilityName)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAcknowledgementWaitsForVisibleTranscriptAndDoesNotRepeatForReadRefreshes(
        bool statusDuringInitialLoad)
    {
        var chatId = Guid.NewGuid();
        await using var desktop = new FakeLumiDesktop
        {
            Snapshot = Snapshot(chatId, unread: true),
            Transcript = Transcript(chatId, unread: true)
        };
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.TranscriptResponseFactory = async _ =>
        {
            requested.TrySetResult();
            await release.Task;
            return desktop.Transcript;
        };
        var acknowledgements = 0;
        desktop.CommandResultFactory = command =>
        {
            if (command?.Action == RemoteProtocol.Actions.OpenChat)
            {
                Assert.Equal(chatId.ToString(), command.Get("chatId"));
                Assert.Equal("2", command.Get("readThroughMessageCount"));
                desktop.Transcript = Transcript(chatId, unread: false);
                desktop.Snapshot = Snapshot(chatId, unread: false);
                Interlocked.Increment(ref acknowledgements);
            }
            return new RemoteCommandResult { Ok = true };
        };
        desktop.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, desktop);
        var row = Assert.Single(Assert.Single(shell.ChatList.Groups).Chats);
        shell.ChatList.OpenChatCommand.Execute(row);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(row.HasUnreadMessages);
        Assert.Equal(0, Volatile.Read(ref acknowledgements));
        if (statusDuringInitialLoad)
        {
            var statusVersion = shell.Chat.StatusVersion;
            await desktop.PushAsync(RemoteProtocol.Events.ChatStatus,
                JsonSerializer.Serialize(new RemoteChatStatus
                {
                    ChatId = chatId, HasUnreadMessages = true
                }, RemoteJsonContext.Default.RemoteChatStatus));
            await WaitAsync(() => shell.Chat.StatusVersion > statusVersion);
            Assert.True(shell.Chat.IsLoading);
            Assert.Equal(0, Volatile.Read(ref acknowledgements));
        }
        release.TrySetResult();
        await WaitAsync(() => Volatile.Read(ref acknowledgements) == 1);
        for (var i = 0; i < 3; i++)
        {
            await shell.RefreshTranscriptAsync();
            await shell.ChatList.RefreshFromServerAsync();
        }
        Assert.False(Assert.Single(Assert.Single(shell.ChatList.Groups).Chats).HasUnreadMessages);
        Assert.Equal(1, Volatile.Read(ref acknowledgements));

        // A terminal update can mark the same two-message transcript unread again.
        // Count-only client watermarks must not suppress a new authoritative read.
        desktop.Transcript = Transcript(chatId, unread: true, revision: 2);
        desktop.Snapshot = Snapshot(chatId, unread: true);
        await shell.RefreshTranscriptAsync();
        await WaitAsync(() => Volatile.Read(ref acknowledgements) == 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadStatusDuringOpenAcknowledgesOnlyAMarkInTheOpenedTranscript(bool markedAtOpen)
    {
        var chatId = Guid.NewGuid();
        var mark = Guid.NewGuid();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var desktop = new FakeLumiDesktop
        {
            Snapshot = Snapshot(chatId, unread: markedAtOpen),
            Transcript = Transcript(chatId, unread: markedAtOpen)
        };
        if (markedAtOpen)
            desktop.Transcript.Status.MobileUnreadMark = mark;
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.ChatReadStateV1);
        desktop.TranscriptResponseFactory = async _ =>
        {
            requested.TrySetResult();
            await release.Task;
            return desktop.Transcript;
        };
        desktop.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, desktop);
        var row = Assert.Single(Assert.Single(shell.ChatList.Groups).Chats);
        shell.ChatList.OpenChatCommand.Execute(row);
        try
        {
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await desktop.PushAsync(RemoteProtocol.Events.ChatStatus,
                JsonSerializer.Serialize(new RemoteChatStatus { ChatId = chatId, HasUnreadMessages = false },
                    RemoteJsonContext.Default.RemoteChatStatus));
            await WaitAsync(() => shell.Chat.HasUnreadMessages == false);
        }
        finally
        {
            release.TrySetResult();
        }
        await WaitAsync(() => !shell.Chat.IsLoading && shell.Chat.Turns.Count != 0);

        if (markedAtOpen)
        {
            await WaitAsync(() => ReadCommands(desktop).Length > 0);
            Assert.Equal(mark, Assert.Single(ReadCommands(desktop)).GetGuid("mobileUnreadMark"));
            return;
        }

        desktop.Transcript = Transcript(chatId, unread: true, revision: 2);
        desktop.Transcript.Status.MobileUnreadMark = mark;
        desktop.CommandResultFactory = _ => new RemoteCommandResult { Ok = true, HasUnreadMessages = true };
        await desktop.PushAsync(RemoteProtocol.Events.ChatStatus,
            JsonSerializer.Serialize(desktop.Transcript.Status, RemoteJsonContext.Default.RemoteChatStatus));
        await WaitAsync(() => row.HasUnreadMessages);
        await shell.RefreshTranscriptAsync();
        Assert.Equal(0, shell.Client.Stats.Snapshot().RequestsTo(RemoteProtocol.Routes.Command));

        desktop.CommandResultFactory = null;
        shell.ChatList.OpenChatCommand.Execute(row);
        await WaitAsync(() => !row.HasUnreadMessages);
        Assert.Equal(mark, Assert.Single(ReadCommands(desktop)).GetGuid("mobileUnreadMark"));
    }

    [Fact]
    public async Task RefreshStartedBeforeAReopenCannotConsumeItsManualMark()
    {
        var id = Guid.NewGuid();
        await using var desktop = new FakeLumiDesktop
        {
            Snapshot = Snapshot(id, unread: false),
            Transcript = Transcript(id, unread: false)
        };
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.ChatReadStateV1);
        desktop.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, desktop);
        var row = Assert.Single(Assert.Single(shell.ChatList.Groups).Chats);
        shell.ChatList.OpenChatCommand.Execute(row);
        await WaitAsync(() => !shell.Chat.IsLoading && shell.Chat.HasUnreadMessages == false);

        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.TranscriptResponseFactory = async _ =>
        {
            var captured = desktop.Transcript;
            requested.TrySetResult();
            await release.Task;
            return captured;
        };
        var refresh = shell.RefreshTranscriptAsync();
        var mark = Guid.NewGuid();
        try
        {
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            desktop.Transcript = Transcript(id, unread: true, revision: 2);
            desktop.Transcript.Status.MobileUnreadMark = mark;
            await desktop.PushAsync(RemoteProtocol.Events.ChatStatus,
                JsonSerializer.Serialize(desktop.Transcript.Status, RemoteJsonContext.Default.RemoteChatStatus));
            await WaitAsync(() => row.HasUnreadMessages);
            shell.ChatList.OpenChatCommand.Execute(row);
        }
        finally
        {
            release.TrySetResult();
        }
        await refresh;
        await WaitAsync(() => !row.HasUnreadMessages);
        Assert.Equal(mark, Assert.Single(ReadCommands(desktop)).GetGuid("mobileUnreadMark"));
    }

    [Fact]
    public async Task CopilotUsagePushDoesNotRepeatOrSupersedeAnUnreadTranscriptRead()
    {
        var chatId = Guid.NewGuid();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var desktop = new FakeLumiDesktop
        {
            Snapshot = Snapshot(chatId, unread: false),
            Transcript = Transcript(chatId, unread: false)
        };
        var reads = 0;
        desktop.TranscriptResponseFactory = async _ =>
        {
            if (Interlocked.Increment(ref reads) == 1)
                return desktop.Transcript;

            var captured = Transcript(chatId, unread: true, revision: 2);
            captured.Status.CopilotUsage = new(1, IsPartial: true);
            requested.TrySetResult();
            await release.Task;
            return captured;
        };
        desktop.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, desktop);
        var row = Assert.Single(Assert.Single(shell.ChatList.Groups).Chats);
        shell.ChatList.OpenChatCommand.Execute(row);
        await WaitAsync(() => shell.Chat.ChatId == chatId && !shell.Chat.IsLoading && shell.Chat.IsLatestWindow);

        try
        {
            await desktop.PushAsync(RemoteProtocol.Events.ChatStatus, JsonSerializer.Serialize(
                new RemoteChatStatus { ChatId = chatId, HasUnreadMessages = true, CopilotUsage = new(1, IsPartial: true) },
                RemoteJsonContext.Default.RemoteChatStatus));
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var statusVersion = shell.Chat.StatusVersion;
            var usage = new RemoteCopilotUsage(2);
            await desktop.PushAsync(RemoteProtocol.Events.ChatCopilotUsage, JsonSerializer.Serialize(
                new RemoteChatCopilotUsage(chatId, usage), RemoteJsonContext.Default.RemoteChatCopilotUsage));
            await WaitAsync(() => shell.Chat.CopilotUsage == usage);
            Assert.Equal(statusVersion, shell.Chat.StatusVersion);

            release.TrySetResult();
            await WaitAsync(() => ReadCommands(desktop).Any(command =>
                command.Action == RemoteProtocol.Actions.OpenChat && command.GetInt("readThroughMessageCount") == 2));
            Assert.Equal(usage, shell.Chat.CopilotUsage);
            Assert.Equal(2, Volatile.Read(ref reads));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData("settings")]
    [InlineData("drawer")]
    [InlineData("background")]
    [InlineData("history")]
    [InlineData("git")]
    public async Task HiddenOrHistoricalTranscriptDoesNotAcknowledgeUnread(string hiddenBy)
    {
        var chatId = Guid.NewGuid();
        await using var desktop = new FakeLumiDesktop
        {
            Snapshot = Snapshot(chatId, unread: true),
            Transcript = Transcript(chatId, unread: true)
        };
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.TranscriptResponseFactory = async _ =>
        {
            requested.TrySetResult();
            await release.Task;
            return desktop.Transcript;
        };
        var acknowledgements = 0;
        desktop.CommandResultFactory = command =>
        {
            if (command?.Action == RemoteProtocol.Actions.OpenChat)
                Interlocked.Increment(ref acknowledgements);
            return new RemoteCommandResult { Ok = true };
        };
        desktop.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, desktop);
        shell.UpdateLayout(393, 852);
        shell.ChatList.OpenChatCommand.Execute(Assert.Single(Assert.Single(shell.ChatList.Groups).Chats));
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        switch (hiddenBy)
        {
            case "settings": shell.Page = MobilePage.Settings; break;
            case "drawer": shell.IsDrawerOpen = true; break;
            case "background": await shell.NotifyApplicationDeactivatedAsync(); break;
            case "history": desktop.Transcript.IsLatestWindow = false; break;
            case "git": shell.Chat.IsGitChangesOpen = true; break;
        }
        release.TrySetResult();
        if (hiddenBy != "background")
        {
            await shell.RefreshTranscriptAsync();
            await WaitAsync(() => !shell.Chat.IsLoading);
        }
        Assert.Equal(0, Volatile.Read(ref acknowledgements));
        Assert.True(Assert.Single(Assert.Single(shell.ChatList.Groups).Chats).HasUnreadMessages);

        if (hiddenBy == "git")
            shell.Chat.IsGitChangesOpen = false;
        else if (hiddenBy == "drawer")
            shell.IsDrawerOpen = false;
        if (hiddenBy is "git" or "drawer")
            await WaitAsync(() => Volatile.Read(ref acknowledgements) > 0);
    }

    [Fact]
    public async Task UnchangedStreamingWindowAcknowledgesOnlyItsRecordedMessages()
    {
        var chatId = Guid.NewGuid();
        var streaming = Transcript(chatId, unread: true);
        streaming.TranscriptVersion = "streaming";
        streaming.TotalRawMessageCount = streaming.WindowEndMessageIndex = 3;
        streaming.ReadThroughMessageCount = 2;
        streaming.Turns[0].Items.Add(new RemoteTranscriptItem
        {
            Id = "streaming-answer", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Partial answer", IsStreaming = true
        });
        await using var desktop = new FakeLumiDesktop { Snapshot = Snapshot(chatId, unread: true) };
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.ConditionalTranscriptV1);
        desktop.TranscriptResponseFactory = request => Task.FromResult(
            request.QueryString["known"] == streaming.TranscriptVersion
                ? new RemoteTranscript
                {
                    ChatId = chatId, IsUnchanged = true, TranscriptVersion = streaming.TranscriptVersion,
                    Revision = streaming.Revision, Status = streaming.Status
                }
                : streaming);
        desktop.CommandResultFactory = _ => new RemoteCommandResult { Ok = true, HasUnreadMessages = true };
        desktop.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, desktop);
        shell.ChatList.OpenChatCommand.Execute(Assert.Single(Assert.Single(shell.ChatList.Groups).Chats));
        await WaitAsync(() => ReadCommands(desktop).Any(command => command.Action == RemoteProtocol.Actions.OpenChat));

        await shell.RefreshTranscriptAsync();
        await WaitAsync(() => shell.Client.Stats.Snapshot().TranscriptsUnchanged > 0
                              && ReadCommands(desktop).Count(command => command.Action == RemoteProtocol.Actions.OpenChat) >= 2);
        Assert.All(ReadCommands(desktop).Where(command => command.Action == RemoteProtocol.Actions.OpenChat),
            command => Assert.Equal("2", command.Get("readThroughMessageCount")));
    }

    [Fact]
    public async Task LegacyReadWatermarkDoesNotLeakAcrossHostSwitch()
    {
        var chatId = Guid.NewGuid();
        await using var first = new FakeLumiDesktop
        {
            Snapshot = Snapshot(chatId, unread: true),
            Transcript = Transcript(chatId, unread: true)
        };
        await using var second = new FakeLumiDesktop
        {
            Snapshot = Snapshot(chatId, unread: true),
            Transcript = Transcript(chatId, unread: true)
        };
        first.Transcript.Status.HasUnreadMessages = null;
        second.Transcript.Status.HasUnreadMessages = null;
        first.Start();
        second.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, first);
        shell.ChatList.OpenChatCommand.Execute(Assert.Single(Assert.Single(shell.ChatList.Groups).Chats));
        await WaitAsync(() => ReadCommands(first).Any(c => c.Action == RemoteProtocol.Actions.OpenChat));
        await shell.RefreshTranscriptAsync();

        await shell.ForgetPcLocallyCommand.ExecuteAsync(null);
        await PairAsync(shell, second);
        shell.ChatList.OpenChatCommand.Execute(Assert.Single(Assert.Single(shell.ChatList.Groups).Chats));
        await WaitAsync(() => ReadCommands(second).Any(c => c.Action == RemoteProtocol.Actions.OpenChat));
        Assert.All(ReadCommands(second).Where(c => c.Action == RemoteProtocol.Actions.OpenChat),
            command => Assert.Equal(chatId.ToString(), command.Get("chatId")));
    }

    [Fact]
    public async Task PendingTranscriptFromPreviousHostDoesNotAcknowledgeOnNewHost()
    {
        var oldChatId = Guid.NewGuid();
        var newChatId = Guid.NewGuid();
        await using var first = new FakeLumiDesktop { Snapshot = Snapshot(oldChatId, unread: true) };
        await using var second = new FakeLumiDesktop
        {
            Snapshot = Snapshot(newChatId, unread: true),
            Transcript = Transcript(newChatId, unread: true)
        };
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.TranscriptResponseFactory = async _ =>
        {
            requested.TrySetResult();
            await release.Task;
            return Transcript(oldChatId, unread: true);
        };
        first.Start();
        second.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, first);
        shell.ChatList.OpenChatCommand.Execute(Assert.Single(Assert.Single(shell.ChatList.Groups).Chats));
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await shell.ForgetPcLocallyCommand.ExecuteAsync(null);
        await PairAsync(shell, second);
        release.TrySetResult();
        shell.ChatList.OpenChatCommand.Execute(Assert.Single(Assert.Single(shell.ChatList.Groups).Chats));
        await WaitAsync(() => ReadCommands(second).Any(c => c.Action == RemoteProtocol.Actions.OpenChat));
        await shell.RefreshTranscriptAsync();
        Assert.Equal(newChatId, shell.Chat.ChatId);
        Assert.DoesNotContain(ReadCommands(first), c => c.Action == RemoteProtocol.Actions.OpenChat);
        Assert.All(ReadCommands(second).Where(c => c.Action == RemoteProtocol.Actions.OpenChat),
            command => Assert.Equal(newChatId.ToString(), command.Get("chatId")));
    }

    [Fact]
    public async Task DesktopStatusUpdatesBothListsWithoutManufacturingUnreadOnUnchangedSnapshots()
    {
        var chatId = Guid.NewGuid();
        await using var desktop = new FakeLumiDesktop { Snapshot = Snapshot(chatId, unread: true) };
        desktop.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, desktop);
        shell.SearchChatList.Apply(Snapshot(chatId, unread: true).Chats);
        var drawerRow = Assert.Single(Assert.Single(shell.ChatList.Groups).Chats);
        var searchRow = Assert.Single(Assert.Single(shell.SearchChatList.Groups).Chats);

        await PushStatusAsync(unread: true, running: true);
        await WaitAsync(() => drawerRow.IsRunning && searchRow.IsRunning);
        Assert.True(drawerRow.HasUnreadMessages);
        Assert.True(searchRow.HasUnreadMessages);

        await PushStatusAsync(unread: false, running: false);
        await WaitAsync(() => !drawerRow.HasUnreadMessages && !searchRow.HasUnreadMessages);
        Assert.False(drawerRow.IsRunning);
        Assert.False(searchRow.IsRunning);

        await PushStatusAsync(unread: true, running: false, sessionActive: true);
        await WaitAsync(() => drawerRow.HasBackgroundActivity && searchRow.HasBackgroundActivity
                              && drawerRow.HasUnreadMessages && searchRow.HasUnreadMessages);
        Assert.False(drawerRow.IsRunning);
        Assert.False(searchRow.IsRunning);
        await PushStatusAsync(unread: false, running: false);
        await WaitAsync(() => !drawerRow.IsSessionActive && !searchRow.IsSessionActive
                              && !drawerRow.HasUnreadMessages && !searchRow.HasUnreadMessages);

        desktop.Snapshot = Snapshot(chatId, unread: false);
        for (var i = 0; i < 3; i++)
        {
            await shell.RefreshSnapshotAsync();
            await shell.ChatList.RefreshFromServerAsync();
        }
        Assert.False(drawerRow.HasUnreadMessages);
        Assert.False(searchRow.HasUnreadMessages);

        // A status frame for an older paged-in row must not require it to be in the first page.
        shell.ChatList.ApplyLive(new RemoteChatPage { TotalCount = 200, HasMore = true });
        await PushStatusAsync(unread: true, running: false);
        await WaitAsync(() => drawerRow.HasUnreadMessages && searchRow.HasUnreadMessages);
        Assert.DoesNotContain(ReadCommands(desktop), c => c.Action == RemoteProtocol.Actions.OpenChat);

        Task PushStatusAsync(bool unread, bool running, bool sessionActive = false) => desktop.PushAsync(
            RemoteProtocol.Events.ChatStatus,
            JsonSerializer.Serialize(new RemoteChatStatus
            {
                ChatId = chatId, HasUnreadMessages = unread, IsBusy = running, IsSessionActive = sessionActive
            }, RemoteJsonContext.Default.RemoteChatStatus));
    }

    [Fact]
    public async Task DrawerFirstPageSynchronizesTheCoveredChatWithoutAcknowledgingIt()
    {
        var chatId = Guid.NewGuid();
        await using var desktop = new FakeLumiDesktop
        {
            Snapshot = Snapshot(chatId, unread: false),
            Transcript = Transcript(chatId, unread: false)
        };
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.ScopedPayloadsV1);
        desktop.Start();
        await using var shell = CreateShell();
        shell.UpdateLayout(393, 852);
        await PairAsync(shell, desktop);
        shell.ChatList.OpenChatCommand.Execute(Assert.Single(Assert.Single(shell.ChatList.Groups).Chats));
        await WaitAsync(() => shell.Chat.HasUnreadMessages == false && !shell.Chat.IsLoading);

        shell.IsDrawerOpen = true;
        var page = Snapshot(chatId, unread: true).Chats;
        page.ReplaceFirstPage = true;
        await desktop.PushAsync(RemoteProtocol.Events.Chats,
            JsonSerializer.Serialize(page, RemoteJsonContext.Default.RemoteChatPage));
        await WaitAsync(() => shell.ChatList.FindChat(chatId)?.HasUnreadMessages == true
                              && shell.Chat.HasUnreadMessages == true);
        Assert.Empty(ReadCommands(desktop));
    }

    [Fact]
    public async Task SuccessfulReadAcknowledgementUpdatesBothListsWithoutWaitingForAStatusFrame()
    {
        var chatId = Guid.NewGuid();
        await using var desktop = new FakeLumiDesktop
        {
            Snapshot = Snapshot(chatId, unread: true),
            Transcript = Transcript(chatId, unread: true)
        };
        desktop.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, desktop);
        shell.SearchChatList.Apply(Snapshot(chatId, unread: true).Chats);
        var row = Assert.Single(Assert.Single(shell.ChatList.Groups).Chats);
        var searchRow = Assert.Single(Assert.Single(shell.SearchChatList.Groups).Chats);
        shell.ChatList.OpenChatCommand.Execute(row);
        await WaitAsync(() => !row.HasUnreadMessages && !searchRow.HasUnreadMessages);
        Assert.Contains(ReadCommands(desktop), command => command.Action == RemoteProtocol.Actions.OpenChat);
    }

    [Fact]
    public async Task OlderHostKeepsOpeningUnreadChatsWithoutOfferingManualActions()
    {
        var chatId = Guid.NewGuid();
        await using var desktop = new FakeLumiDesktop
        {
            Snapshot = Snapshot(chatId, unread: true),
            Transcript = Transcript(chatId, unread: true)
        };
        desktop.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, desktop);
        var row = Assert.Single(Assert.Single(shell.ChatList.Groups).Chats);
        Assert.False(shell.SupportsChatReadState);
        shell.OpenChatActionsCommand.Execute(row);
        await shell.SetActionChatReadStateCommand.ExecuteAsync(null);
        shell.CloseChatActionsCommand.Execute(null);

        shell.ChatList.OpenChatCommand.Execute(row);
        await WaitAsync(() => !row.HasUnreadMessages);
        shell.Chat.IsRunSettingsSheetOpen = true;
        Assert.False(shell.ShowOpenChatReadStateAction);
        await shell.SetOpenChatReadStateCommand.ExecuteAsync(null);
        Assert.DoesNotContain(ReadCommands(desktop), c => c.Action == RemoteProtocol.Actions.SetChatUnread);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReopenedChatCanAcknowledgeTheSameMarkAfterCatchingUpButNotAReplacement(bool sameMark)
    {
        var chatId = Guid.NewGuid();
        var mark = Guid.NewGuid();
        await using var desktop = new FakeLumiDesktop
        {
            Snapshot = Snapshot(chatId, unread: true),
            Transcript = Transcript(chatId, unread: true)
        };
        desktop.Transcript.Status.MobileUnreadMark = mark;
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.ChatReadStateV1);
        desktop.CommandResultFactory = command => new RemoteCommandResult
        {
            Ok = true,
            HasUnreadMessages = command?.GetInt("readThroughMessageCount") == 2
        };
        desktop.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, desktop);
        var row = Assert.Single(Assert.Single(shell.ChatList.Groups).Chats);
        shell.ChatList.OpenChatCommand.Execute(row);
        await WaitAsync(() => ReadCommands(desktop).Any(c => c.GetGuid("mobileUnreadMark") == mark));

        var latest = Transcript(chatId, unread: true, revision: 2);
        latest.Status.MobileUnreadMark = sameMark ? mark : Guid.NewGuid();
        latest.TotalRawMessageCount = latest.WindowEndMessageIndex = 3;
        desktop.Transcript = latest;
        await shell.RefreshTranscriptAsync();
        await WaitAsync(() => shell.Chat.TotalRawMessageCount == 3);

        if (sameMark)
            await WaitAsync(() => !row.HasUnreadMessages);
        else
        {
            Assert.Equal(1, shell.Client.Stats.Snapshot().RequestsTo(RemoteProtocol.Routes.Command));
            Assert.True(row.HasUnreadMessages);
        }
    }

    private static RemoteCommand[] ReadCommands(FakeLumiDesktop desktop)
    {
        lock (desktop.ReceivedCommands)
            return desktop.ReceivedCommands.ToArray();
    }

    [Fact]
    public async Task AReadCommandResponseCannotUndoNewerUnreadState()
    {
        var chatId = Guid.NewGuid();
        var reply = new TaskCompletionSource<RemoteCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var desktop = new FakeLumiDesktop
        {
            Snapshot = Snapshot(chatId, unread: true),
            CommandResponseFactory = _ => reply.Task
        };
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.ChatReadStateV1);
        desktop.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, desktop);
        var row = Assert.Single(Assert.Single(shell.ChatList.Groups).Chats);
        shell.OpenChatActionsCommand.Execute(row);
        var marking = shell.SetActionChatReadStateCommand.ExecuteAsync(null);
        try
        {
            await WaitAsync(() => ReadCommands(desktop).Any(command =>
                command.Action == RemoteProtocol.Actions.SetChatUnread && command.GetBool("isUnread") == false));
            await PublishReadState(false);
            await WaitAsync(() => !row.HasUnreadMessages);
            await PublishReadState(true);
            await WaitAsync(() => row.HasUnreadMessages);
        }
        finally
        {
            reply.TrySetResult(new RemoteCommandResult { Ok = true, ChatId = chatId, HasUnreadMessages = false });
        }
        await marking;
        Assert.True(row.HasUnreadMessages);

        Task PublishReadState(bool unread) => desktop.PushAsync(RemoteProtocol.Events.ChatListState,
            JsonSerializer.Serialize(new RemoteChatListState(chatId, false, false, unread),
                RemoteJsonContext.Default.RemoteChatListState));
    }

    [Fact]
    public async Task RowsMarkWhatTheDesktopWaitsOnTheUserFor()
    {
        var chatId = Guid.NewGuid();
        await using var desktop = new FakeLumiDesktop { Snapshot = Snapshot(chatId, unread: false) };
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.ChatReadStateV1);
        desktop.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, desktop);
        var row = Assert.Single(Assert.Single(shell.ChatList.Groups).Chats);
        Assert.False(row.ShowsStateDot);

        // Blocked on a question while it runs: one pulsing apricot dot, and no background ring.
        await Publish(new RemoteChatListState(chatId, IsRunning: true, IsSessionActive: true, false, IsAwaitingInput: true));
        await WaitAsync(() => row.IsAwaitingInput);
        Assert.True(row.ShowsStateDot && row.StateDotNeedsYou && row.StateDotPulses);
        Assert.False(row.ShowsBackgroundActivity);

        // Answered and working again: the blue pulse.
        await Publish(new RemoteChatListState(chatId, IsRunning: true, IsSessionActive: true, false));
        await WaitAsync(() => !row.IsAwaitingInput);
        Assert.True(row.StateDotPulses);
        Assert.False(row.StateDotNeedsYou);

        // An unread reply that asks for input: a still apricot dot, which turns blue once the form is gone.
        await Publish(new RemoteChatListState(chatId, false, false, true, ReplyAwaitsInput: true));
        await WaitAsync(() => row.ReplyAwaitsInput && row.HasUnreadMessages);
        Assert.True(row.ShowsStateDot && row.StateDotNeedsYou);
        Assert.False(row.StateDotPulses);
        await Publish(new RemoteChatListState(chatId, false, false, true));
        await WaitAsync(() => !row.ReplyAwaitsInput);
        Assert.True(row.ShowsStateDot);
        Assert.False(row.StateDotNeedsYou);

        Task Publish(RemoteChatListState state) => desktop.PushAsync(RemoteProtocol.Events.ChatListState,
            JsonSerializer.Serialize(state, RemoteJsonContext.Default.RemoteChatListState));
    }

    private static RemoteSnapshot Snapshot(Guid chatId, bool unread) => new()
    {
        Chats = new RemoteChatPage
        {
            TotalCount = 1,
            Groups = [new RemoteChatGroup
            {
                Label = "Today",
                Chats = [new RemoteChat
                {
                    Id = chatId, Title = "Read state", MessageCount = 2, HasUnreadMessages = unread
                }]
            }]
        }
    };

    private static RemoteTranscript Transcript(Guid chatId, bool unread, long revision = 1) => new()
    {
        ChatId = chatId,
        Title = "Read state",
        Revision = revision,
        TotalRawMessageCount = 2,
        WindowEndMessageIndex = 2,
        IsLatestWindow = true,
        Status = new RemoteChatStatus { ChatId = chatId, HasUnreadMessages = unread },
        Turns = [new RemoteTranscriptTurn
        {
            Id = "turn",
            Items =
            [
                new RemoteTranscriptItem { Id = "user", Kind = RemoteProtocol.ItemKinds.User, Text = "Fixture" },
                new RemoteTranscriptItem { Id = "answer", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Answer" }
            ]
        }]
    };

    private static MobileShellViewModel CreateShell() => new(
        new LumiRemoteClient("read-state-fixture", "Test phone"),
        new LumiDiscoveryClient(),
        new MobileSettingsStore(Path.Combine(Path.GetTempPath(), "lumi-mobile-tests", Guid.NewGuid().ToString("N"))),
        action => action());

    private static async Task PairAsync(MobileShellViewModel shell, FakeLumiDesktop desktop)
    {
        var bootstrapCount = shell.BootstrapSnapshotCount;
        shell.Connect.ManualAddress = desktop.BaseUrl;
        await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
        shell.Connect.PairingCode = "123456";
        await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);
        await WaitAsync(() => shell.BootstrapSnapshotCount > bootstrapCount);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.True(condition(), "The expected read/running state did not arrive.");
    }
}
