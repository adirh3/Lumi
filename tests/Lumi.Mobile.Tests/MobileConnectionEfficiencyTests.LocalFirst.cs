using System.Text.Json;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>The app on the phone's own copy: a start without the PC, the PC coming back, and when the copy goes.</summary>
public sealed partial class MobileConnectionEfficiencyTests
{
    [Fact]
    public async Task WithoutThePcTheAppOpensWhereItWasAndItsChatsOpenToo()
    {
        using var temp = new TempDirectory();
        var pc = await KeepTwoChatsAsync(temp);
        pc.Desktop.Unreachable = true;
        var network = new PushedNetworkMonitor();
        network.Report(false);

        await using var shell = CreateShell(pc.Desktop, temp.Path, new ManualTimeProvider(), network, keepsChats: true);
        shell.ShowStartupSurface();

        // The first screen is whole before anything was asked of the PC.
        Assert.Equal(pc.Trip.Id, shell.Chat.ChatId);
        Assert.Equal("Lisbon trip", shell.Chat.Title);
        Assert.Equal("Three days", AnswerText(shell));
        Assert.Equal("And the hotel?", shell.Chat.PromptText);
        Assert.Equal(3, shell.ChatList.TotalChats);
        Assert.False(shell.IsDrawerOpen);
        Assert.False(shell.ShowConnectionBanner);

        var connecting = shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnectionOffline);
        Assert.True(shell.ShowConnectionBanner);
        // It reconnects by itself once there is a network; until then asking again can't help.
        Assert.False(shell.ShowRetryConnectionAction);
        // It can be read and written in, and nothing in it can be acted on.
        Assert.False(shell.Chat.SendCommand.CanExecute(null));
        Assert.False(shell.Chat.CanAnswerRequests);

        OpenListed(shell, pc.Notes);
        Assert.Equal("Version 2", AnswerText(shell));
        Assert.Equal("Shorter please", shell.Chat.PromptText);

        OpenListed(shell, pc.NeverOpened);
        await WaitUntilAsync(() => shell.Chat.IsWaitingForPc);
        Assert.False(shell.Chat.IsLoading);
        Assert.False(shell.Chat.IsEmpty);
        Assert.Null(shell.Chat.TranscriptErrorText);
        Assert.Contains("TEST-PC", shell.ChatWaitsForPcText);

        // The list is searched here, among the chats the phone knows.
        shell.ChatList.SearchText = "release";
        await WaitUntilAsync(() => !shell.ChatList.IsRefreshing && shell.ChatList.VisibleChatCount == 1);
        shell.ChatList.SearchText = "";
        await WaitUntilAsync(() => !shell.ChatList.IsRefreshing && shell.ChatList.VisibleChatCount == 3);
        Assert.Null(shell.ChatList.LoadErrorText);

        // The PC is back: the chat that was waiting for it opens by itself.
        pc.Desktop.Unreachable = false;
        network.Report(true);
        await connecting;
        await WaitUntilAsync(() => AnswerText(shell) == "New to the phone" && !shell.Chat.IsConfirmingTranscript);
        Assert.False(shell.Chat.IsWaitingForPc);
        Assert.False(shell.ShowConnectionBanner);
    }

    [Fact]
    public async Task ANewChatIsWrittenWithoutThePcAndSentOnceItAnswers()
    {
        using var temp = new TempDirectory();
        var pc = await KeepTwoChatsAsync(temp);
        pc.Desktop.Unreachable = true;
        var network = new PushedNetworkMonitor();
        network.Report(false);
        await using var shell = CreateShell(pc.Desktop, temp.Path, new ManualTimeProvider(), network, keepsChats: true);
        shell.ShowStartupSurface();
        var connecting = shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnectionOffline);

        shell.ChatList.NewChatCommand.Execute(null);
        shell.Chat.PromptText = "Plan the weekend";
        // Sent now, it would only come back as an error.
        Assert.True(shell.Chat.AwaitsPc);
        Assert.False(shell.Chat.SendCommand.CanExecute(null));
        // The PC is away, which doesn't make it too old for setups.
        Assert.False(shell.ShowsSetupsUpdateNote);

        pc.Desktop.Unreachable = false;
        network.Report(true);
        await connecting;
        await WaitUntilAsync(() => shell.IsConnected);
        Assert.True(shell.ShowsSetupsUpdateNote);
        Assert.Equal("Plan the weekend", shell.Chat.PromptText);
        Assert.True(shell.Chat.SendCommand.CanExecute(null));

        // Losing the PC later doesn't hold a message back: it may still get through.
        shell.IsConnected = false;
        Assert.True(shell.Chat.SendCommand.CanExecute(null));
    }

    [Fact]
    public async Task AChatThatIsNotHereSaysSoWhileThePhoneKeepsTryingToReachThePc()
    {
        using var temp = new TempDirectory();
        var pc = await KeepTwoChatsAsync(temp);
        pc.Desktop.Unreachable = true;
        await using var shell = CreateShell(pc.Desktop, temp.Path, new ManualTimeProvider(), keepsChats: true);
        shell.ShowStartupSurface();
        _ = shell.StartAsync();

        OpenListed(shell, pc.NeverOpened);
        await WaitUntilAsync(() => shell.Chat.IsWaitingForPc);
        Assert.False(shell.IsConnectionOffline);
        // It passes neither for an empty chat nor for one that failed, and takes a draft but sends nothing.
        Assert.False(shell.IsWelcomeVisible);
        Assert.False(shell.ShowChatError);
        shell.Chat.PromptText = "Any news?";
        Assert.False(shell.Chat.SendCommand.CanExecute(null));

        pc.Desktop.Unreachable = false;
        await shell.RetryConnectionCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => AnswerText(shell) == "New to the phone" && !shell.Chat.AwaitsPc);
        Assert.False(shell.ShowChatError);
        Assert.Equal("Any news?", shell.Chat.PromptText);
        Assert.True(shell.Chat.SendCommand.CanExecute(null));
    }

    [Fact]
    public async Task AStartWithNothingToShowSaysWhatItWaitsForAsSoonAsThePcDoesNotAnswer()
    {
        using var temp = new TempDirectory();
        var pc = await KeepTwoChatsAsync(temp);
        pc.Desktop.Unreachable = true;
        await using var shell = CreateShell(pc.Desktop, temp.Path, new ManualTimeProvider(), keepsChats: false);
        shell.ShowStartupSurface();
        Assert.Equal(pc.Trip.Id, shell.Chat.ChatId);
        Assert.True(shell.Chat.IsInitialLoading);

        _ = shell.StartAsync();
        await WaitUntilAsync(() => shell.Chat.IsWaitingForPc);
        Assert.False(shell.IsConnectionOffline);
        Assert.Equal("And the hotel?", shell.Chat.PromptText);

        pc.Desktop.Unreachable = false;
        await shell.RetryConnectionCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => AnswerText(shell) == "Three days" && !shell.Chat.AwaitsPc);
    }

    [Fact]
    public async Task ThePcConfirmsWhatTheAppOpenedWithInPlaceAndTheDraftStays()
    {
        using var temp = new TempDirectory();
        var pc = await KeepTwoChatsAsync(temp);
        await using var shell = CreateShell(pc.Desktop, temp.Path, new ManualTimeProvider(), keepsChats: true);
        shell.ShowStartupSurface();
        var turn = Assert.Single(shell.Chat.Turns);
        Assert.True(shell.Chat.IsConfirmingTranscript);

        var before = pc.Reads.Of(pc.Trip.Id).Length;
        await shell.StartAsync();
        await WaitUntilAsync(() => !shell.Chat.IsConfirmingTranscript);

        // One short question, and the same turns stay on screen.
        Assert.Equal("trip-1", Assert.Single(pc.Reads.Of(pc.Trip.Id)[before..]));
        Assert.Same(turn, Assert.Single(shell.Chat.Turns));
        Assert.Equal("And the hotel?", shell.Chat.PromptText);
        Assert.True(shell.Chat.SendCommand.CanExecute(null));
        // The lists the phone already had didn't travel again.
        Assert.Contains(RemoteProtocol.SnapshotSections.Chats, pc.Desktop.LastUnchangedSections!);
    }

    /// <summary>What it shows meanwhile is how the chat stood last time, which must not pass for how it stands now.</summary>
    [Fact]
    public async Task AChatThePcIsSlowToAnswerForSaysItIsUpdating()
    {
        using var temp = new TempDirectory();
        var pc = await KeepTwoChatsAsync(temp);
        var answers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pc.Desktop.TranscriptResponder = async (chatId, known) =>
        {
            await answers.Task;
            return await pc.Reads.Answer(chatId, known);
        };
        var time = new ManualTimeProvider();
        await using var shell = CreateShell(pc.Desktop, temp.Path, time, keepsChats: true);
        shell.ShowStartupSurface();
        _ = shell.StartAsync();
        await WaitUntilAsync(() => shell.IsLive);
        Assert.Equal("Three days", AnswerText(shell));
        Assert.False(shell.ShowConnectionBanner);

        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => shell.ShowConnectionBanner);
        Assert.Equal("Updating this chat...", shell.ConnectionBannerText);

        answers.SetResult();
        await WaitUntilAsync(() => !shell.Chat.IsConfirmingTranscript);
        Assert.False(shell.ShowConnectionBanner);
    }

    [Fact]
    public async Task EarlierMessagesReadOnceOpenAgainWithoutThePc()
    {
        using var temp = new TempDirectory();
        var chat = Row("Long chat", 1);
        var revision = 1;
        RemoteTranscript Page(int start, int end, string answer)
        {
            var page = Transcript(chat.Id, end == 60 ? "v1" : null, answer, revision: revision);
            page.WindowStartMessageIndex = start;
            page.WindowEndMessageIndex = end;
            page.TotalRawMessageCount = 60;
            page.HasEarlierMessages = start > 0;
            page.HasLaterMessages = end < 60;
            page.IsLatestWindow = end == 60;
            return page;
        }
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, Chats = ListOf(chat) },
            TranscriptResponder = (_, _) => Task.FromResult(Page(40, 60, "Newest")),
            PageResponder = (_, before) => Page(before - 20, before, $"Before {before}")
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider(), keepsChats: true);
        shell.ShowStartupSurface();
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsLive);
        OpenListed(shell, chat);
        await WaitUntilAsync(() => AnswerText(shell) == "Newest" && shell.Chat.CanNavigateTranscript);
        await shell.LoadEarlierActivityCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => AnswerText(shell) == "Before 40");
        // Anything that changes on the PC, in any chat, moves its revision past the page's.
        revision = 9;
        await shell.ReturnToLatestCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => AnswerText(shell) == "Newest");

        desktop.Unreachable = true;
        await WaitUntilAsync(() => !shell.IsConnected);
        shell.IsConnectionOffline = true;
        var reads = desktop.Reads.Count;
        Assert.True(shell.CanLoadEarlierActivity);
        await shell.LoadEarlierActivityCommand.ExecuteAsync(null);
        Assert.Equal("Before 40", AnswerText(shell));
        // The page before that one was never read here.
        Assert.False(shell.CanLoadEarlierActivity);
        Assert.Contains("TEST-PC", shell.EarlierActivityNote);
        await shell.LoadNewerActivityCommand.ExecuteAsync(null);
        Assert.Equal("Newest", AnswerText(shell));
        await shell.LoadEarlierActivityCommand.ExecuteAsync(null);
        Assert.Equal(reads, desktop.Reads.Count);

        // Reconnected while reading that page: it is confirmed as the page it is, not replaced by the newest messages or
        // by as few as a chat opens with.
        desktop.Unreachable = false;
        await shell.RetryConnectionCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => !shell.Chat.IsConfirmingTranscript);
        Assert.Equal("Before 40", AnswerText(shell));
        Assert.Equal((chat.Id, 40), desktop.Reads.Last());
        Assert.Equal($"{RemoteProtocol.CompactTranscriptWindowVisibleItemLimit}", desktop.LastTranscriptLimit);
        Assert.True(shell.CanLoadEarlierActivity);
    }

    [Fact]
    public async Task RecentChatsAreReadAheadOnceAndAgainOnlyWhenTheyChange()
    {
        using var temp = new TempDirectory();
        var pc = await KeepTwoChatsAsync(temp);
        await using var shell = CreateShell(pc.Desktop, temp.Path, new ManualTimeProvider(), keepsChats: true);
        shell.ShowStartupSurface();
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsLive && !shell.Chat.IsConfirmingTranscript);

        void GroupByStatus(bool value)
        {
            shell.ChatList.SetScope(null, new RemoteChatFilter(GroupByStatus: value), reload: false);
            shell.ChatList.Apply(ListOf(pc.Trip, pc.Notes, pc.NeverOpened));
        }

        // Only the chat this phone never opened is asked for, once nothing scrolls, however the list is grouped.
        var notes = pc.Reads.Of(pc.Notes.Id).Length;
        GroupByStatus(true);
        shell.NoteScrolling();
        var ahead = shell.ReadRecentChatsAheadAsync();
        Assert.False(ahead.IsCompleted);
        Assert.Empty(pc.Reads.Of(pc.NeverOpened.Id));
        await ahead;
        GroupByStatus(false);
        Assert.Null(Assert.Single(pc.Reads.Of(pc.NeverOpened.Id)));
        Assert.Equal(notes, pc.Reads.Of(pc.Notes.Id).Length);
        await shell.ReadRecentChatsAheadAsync();
        Assert.Single(pc.Reads.Of(pc.NeverOpened.Id));

        // One moves on, and another starts working, which is read once it is done.
        pc.Notes.UpdatedAt += TimeSpan.FromMinutes(1);
        pc.Notes.MessageCount += 2;
        pc.NeverOpened.IsRunning = true;
        pc.NeverOpened.MessageCount += 1;
        pc.Desktop.Push(RemoteProtocol.Events.Chats, JsonSerializer.Serialize(
            ListOf(pc.Trip, pc.Notes, pc.NeverOpened), RemoteJsonContext.Default.RemoteChatPage));
        await WaitUntilAsync(() => shell.ChatList.FindLoadedChat(pc.NeverOpened.Id)?.IsRunning == true);
        await shell.ReadRecentChatsAheadAsync();
        Assert.Equal("notes-1", pc.Reads.Of(pc.Notes.Id)[^1]);
        Assert.Equal(notes + 1, pc.Reads.Of(pc.Notes.Id).Length);
        Assert.Single(pc.Reads.Of(pc.NeverOpened.Id));

        // Reading ahead marks nothing read.
        Assert.Empty(MarksOf(pc.Desktop, pc.NeverOpened.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChatOnThePhoneIsReadOnceWhenItOpensEvenIfItsCopyIsBehind(bool isBehind)
    {
        using var temp = new TempDirectory();
        var pc = await KeepTwoChatsAsync(temp);
        pc.Desktop.SubscribedVersion = pc.Reads.VersionOf;
        await using var shell = CreateShell(pc.Desktop, temp.Path, new ManualTimeProvider(), keepsChats: true);
        shell.ShowStartupSurface();
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsLive && !shell.Chat.AwaitsPc);
        if (isBehind)
        {
            pc.Notes.UpdatedAt += TimeSpan.FromMinutes(1);
            pc.Notes.MessageCount += 2;
            pc.Reads.Chats[pc.Notes.Id] = ("notes-2", "Version 3");
            await PushChatsAsync(pc.Desktop, shell, ListOf(pc.Trip, pc.Notes, pc.NeverOpened));
        }

        var reads = pc.Reads.Of(pc.Notes.Id).Length;
        var marks = MarksOf(pc.Desktop, pc.Notes.Id).Length;
        var subscriptions = pc.Desktop.Subscriptions.Count;
        OpenListed(shell, pc.Notes);
        await WaitUntilAsync(() => MarksOf(pc.Desktop, pc.Notes.Id).Length > marks);
        await Task.Delay(100);

        // A copy that is behind is read alongside the subscription, whose answer then confirms that read. One that
        // isn't needs no early read: the one after the subscription confirms it.
        Assert.Equal("notes-1", Assert.Single(pc.Reads.Of(pc.Notes.Id)[reads..]));
        Assert.Equal(isBehind, pc.Desktop.Subscriptions.Skip(subscriptions).Any(sent => sent.ReportTranscriptVersion));
        Assert.Equal(isBehind ? "Version 3" : "Version 2", AnswerText(shell));
        Assert.False(shell.Chat.IsConfirmingTranscript);
    }

    [Fact]
    public async Task ACopyWhoseEarlyReadFailedIsConfirmedByAReadEvenWhenItsVersionIsTheOneReported()
    {
        using var temp = new TempDirectory();
        var pc = await KeepTwoChatsAsync(temp);
        pc.Desktop.SubscribedVersion = pc.Reads.VersionOf;
        await using var shell = CreateShell(pc.Desktop, temp.Path, new ManualTimeProvider(), keepsChats: true);
        shell.ShowStartupSurface();
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsLive && !shell.Chat.AwaitsPc);
        // The chat's row moved, so it is read early, but its messages are still those the phone has.
        pc.Notes.UpdatedAt += TimeSpan.FromMinutes(1);
        await PushChatsAsync(pc.Desktop, shell, ListOf(pc.Trip, pc.Notes, pc.NeverOpened));

        var asked = pc.Desktop.Reads.Count;
        var reads = pc.Reads.Of(pc.Notes.Id).Length;
        var marks = MarksOf(pc.Desktop, pc.Notes.Id).Length;
        pc.Desktop.NotFoundByLumi[pc.Notes.Id] = false;
        var failure = pc.Desktop.NotFoundGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        OpenListed(shell, pc.Notes);
        await WaitUntilAsync(() => pc.Desktop.Reads.Count > asked);

        // The desktop primes the chat's new scope with its status, which the copy didn't have.
        await PushAsync(pc.Desktop, shell, RemoteProtocol.Events.ChatStatus, JsonSerializer.Serialize(
            new RemoteChatStatus { ChatId = pc.Notes.Id, HasUnreadMessages = true },
            RemoteJsonContext.Default.RemoteChatStatus));
        Assert.Equal("Version 2", AnswerText(shell));
        Assert.True(shell.Chat.IsConfirmingTranscript);

        pc.Desktop.NotFoundByLumi.Clear();
        failure.SetResult();
        await WaitUntilAsync(() => MarksOf(pc.Desktop, pc.Notes.Id).Length > marks);
        await Task.Delay(100);
        Assert.Equal("notes-1", Assert.Single(pc.Reads.Of(pc.Notes.Id)[reads..]));
        Assert.Equal("Version 2", AnswerText(shell));
        Assert.False(shell.Chat.IsConfirmingTranscript);
    }

    [Fact]
    public async Task StorageThatDoesNotAnswerLeavesTheChatToThePc()
    {
        using var temp = new TempDirectory();
        var pc = await KeepTwoChatsAsync(temp);
        var time = new ManualTimeProvider();
        var storage = new HeldStorage(temp);
        await using var shell = CreateShell(pc.Desktop, temp.Path, time, keepsChats: true, copy: await storage.OpenCopyAsync());
        shell.ShowStartupSurface();
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsLive && !shell.Chat.AwaitsPc);

        pc.Reads.Chats[pc.Notes.Id] = ("notes-2", "Version 3");
        var marks = MarksOf(pc.Desktop, pc.Notes.Id).Length;
        storage.Hold();
        OpenListed(shell, pc.Notes);
        Assert.Null(AnswerText(shell));
        time.Advance(TimeSpan.FromMilliseconds(300));
        // The early read can show the answer before the subscription confirms it and marks it read.
        await WaitUntilAsync(() => MarksOf(pc.Desktop, pc.Notes.Id).Length > marks);
        Assert.Equal("Version 3", AnswerText(shell));
        // What storage says after all is older than what the PC said.
        storage.Release();
        Assert.False(shell.Chat.AwaitsPc);
        Assert.Equal("Version 3", AnswerText(shell));
    }

    [Fact]
    public async Task AChatThatStorageIsSlowToReadIsNotCalledMissingWhileThePcIsAway()
    {
        using var temp = new TempDirectory();
        var pc = await KeepTwoChatsAsync(temp);
        pc.Desktop.Unreachable = true;
        var time = new ManualTimeProvider();
        var storage = new HeldStorage(temp);
        await using var shell = CreateShell(pc.Desktop, temp.Path, time, keepsChats: true, copy: await storage.OpenCopyAsync());
        shell.ShowStartupSurface();
        _ = shell.StartAsync();

        storage.Hold();
        OpenListed(shell, pc.Notes);
        time.Advance(TimeSpan.FromMilliseconds(300));
        await WaitUntilAsync(() => shell.Chat.TranscriptErrorText is not null);
        Assert.False(shell.Chat.IsWaitingForPc);
        Assert.False(shell.IsConnectionOffline);
        storage.Release();
        await WaitUntilAsync(() => AnswerText(shell) == "Version 2");
        Assert.Null(shell.Chat.TranscriptErrorText);
        Assert.True(shell.Chat.AwaitsPc);
    }

    [Fact]
    public async Task AChatOpenedAsTheConnectionDropsIsConfirmedOnceThePcIsBack()
    {
        using var temp = new TempDirectory();
        var pc = await KeepTwoChatsAsync(temp);
        var storage = new HeldStorage(temp);
        await using var shell = CreateShell(
            pc.Desktop, temp.Path, new ManualTimeProvider(), keepsChats: true, copy: await storage.OpenCopyAsync());
        shell.ShowStartupSurface();
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsLive && !shell.Chat.AwaitsPc);

        storage.Hold();
        OpenListed(shell, pc.Notes);
        pc.Desktop.Unreachable = true;
        await WaitUntilAsync(() => !shell.IsConnected);
        shell.IsConnectionOffline = true;
        storage.Release();
        await WaitUntilAsync(() => AnswerText(shell) == "Version 2");
        Assert.True(shell.Chat.AwaitsPc);

        pc.Desktop.Unreachable = false;
        await shell.RetryConnectionCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => !shell.Chat.AwaitsPc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyLumisOwnWordThatAChatIsGoneRemovesIt(bool saidByLumi)
    {
        using var temp = new TempDirectory();
        var pc = await KeepTwoChatsAsync(temp);
        await using var shell = CreateShell(pc.Desktop, temp.Path, new ManualTimeProvider(), keepsChats: true);
        shell.ShowStartupSurface();
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsLive && !shell.Chat.IsConfirmingTranscript);

        // A tunnel answers 404 as well, for a PC it can't reach.
        pc.Desktop.NotFoundByLumi[pc.Notes.Id] = saidByLumi;
        var answer = pc.Desktop.NotFoundGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        OpenListed(shell, pc.Notes);
        Assert.Equal("Version 2", AnswerText(shell));
        answer.SetResult();
        await WaitUntilAsync(() => !string.IsNullOrEmpty(shell.Chat.TranscriptErrorText));
        Assert.Equal(saidByLumi ? null : "Version 2", AnswerText(shell));
        Assert.True(shell.ShowChatError);
        Assert.False(shell.IsWelcomeVisible);

        // It is gone for the next start too.
        OpenListed(shell, pc.Trip);
        await WaitUntilAsync(() => !shell.Chat.IsConfirmingTranscript);
        pc.Desktop.NotFoundByLumi.Clear();
        OpenListed(shell, pc.Notes);
        Assert.Equal(saidByLumi ? null : "Version 2", AnswerText(shell));
    }

    [Fact]
    public async Task DeletingTheLastChatOnThePcLeavesNoneForTheNextStart()
    {
        using var temp = new TempDirectory();
        var chat = Row("Private", 1);
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, Chats = ListOf(chat) }
        };
        await using (var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider(), keepsChats: true))
        {
            shell.ShowStartupSurface();
            await shell.StartAsync();
            await WaitUntilAsync(() => shell.IsLive && shell.ChatList.TotalChats == 1);
            await PushChatsAsync(desktop, shell, new RemoteChatPage { IsPatch = true, RemovedChatIds = [chat.Id] });
            Assert.Equal(0, shell.ChatList.TotalChats);
        }

        desktop.Unreachable = true;
        await using var next = CreateShell(desktop, temp.Path, new ManualTimeProvider(), keepsChats: true);
        next.ShowStartupSurface();
        Assert.Equal(0, next.ChatList.TotalChats);
    }

    [Fact]
    public async Task AListBeingReadAgainDoesNotReplaceTheStoredOne()
    {
        using var temp = new TempDirectory();
        var pc = await KeepTwoChatsAsync(temp);
        pc.Desktop.ChatPageGate = new();
        await using (var shell = CreateShell(pc.Desktop, temp.Path, new ManualTimeProvider(), keepsChats: true))
        {
            shell.ShowStartupSurface();
            await shell.StartAsync();
            await WaitUntilAsync(() => shell.BootstrapSnapshotCount == 1);
            // Clearing a search empties the list until the PC answers, except for what moves meanwhile.
            shell.ChatList.SearchText = "release";
            shell.ChatList.SearchText = "";
            await PushChatsAsync(pc.Desktop, shell, new RemoteChatPage { IsPatch = true, TotalCount = 3, Groups = ListOf(pc.Notes).Groups });
            Assert.Equal(1, shell.ChatList.VisibleChatCount);
        }

        pc.Desktop.Unreachable = true;
        await using var next = CreateShell(pc.Desktop, temp.Path, new ManualTimeProvider(), keepsChats: true);
        next.ShowStartupSurface();
        Assert.Equal(3, next.ChatList.VisibleChatCount);
    }

    [Fact]
    public async Task ChatsAreStoredOnlyOnceTheUserAgreesAndLeaveWhenTheyStop()
    {
        using var temp = new TempDirectory();
        var stored = Path.Combine(temp.Path, "chats");
        bool HasFiles() => Directory.Exists(stored) && Directory.EnumerateFiles(stored, "*", SearchOption.AllDirectories).Any();
        var chat = Row("Private", 1);
        var reads = new ListedReads();
        reads.Chats[chat.Id] = ("v1", "Between us");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, Chats = ListOf(chat) },
            TranscriptResponder = reads.Answer
        };
        await using (var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider()))
        {
            shell.ShowStartupSurface();
            shell.IsKeyboardOpen = true;
            await shell.StartAsync();
            await WaitUntilAsync(() => shell.IsLive);
            Assert.False(shell.IsKeepChatsPromptOpen);
            shell.IsKeyboardOpen = false;
            shell.OfferPhoneSetupIfUseful();
            Assert.True(shell.IsKeepChatsPromptOpen);
            OpenListed(shell, chat);
            await WaitUntilAsync(() => MarksOf(desktop, chat.Id).Length == 1);
            await shell.NotifyApplicationDeactivatedAsync();
            Assert.False(HasFiles());

            await shell.NotifyApplicationActivatedAsync();
            shell.KeepChatsCommand.Execute(null);
            Assert.False(shell.IsKeepChatsPromptOpen);
            await shell.NotifyApplicationDeactivatedAsync();
            await WaitUntilAsync(() => HasFiles() && shell.StoredChatsSummary.Length > 0);
            // It is stored as the PC sent it, so the next start asks only whether it still holds.
            Assert.Contains(RemoteProtocol.SnapshotSections.Chats, shell.Client.KnownSnapshotSections!().Keys);

            shell.KeepsChats = false;
            await WaitUntilAsync(() => !HasFiles());
            Assert.Equal("Between us", AnswerText(shell));
        }

        var settings = new MobileSettingsStore(temp.Path).Load();
        Assert.True(settings.KeepChatsPromptAnswered);
        Assert.False(settings.KeepsChats);
    }

    [Fact]
    public async Task DisconnectingThePcTakesItsChatsAndDraftsWithIt()
    {
        using var temp = new TempDirectory();
        var pc = await KeepTwoChatsAsync(temp);
        // Made to show an answer's picture, outside the copy.
        var pictures = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "LumiMobile", "markdown-images")).FullName;
        var picture = Path.Combine(pictures, $"{PhoneCopy.PictureFilesOf("token")}{pc.Trip.Id:N}-{Guid.NewGuid():N}-0-map.png");
        var another = Path.Combine(pictures, $"{PhoneCopy.PictureFilesOf("another")}{Guid.NewGuid():N}-{Guid.NewGuid():N}-0-map.png");
        await File.WriteAllBytesAsync(picture, [1]);
        await File.WriteAllBytesAsync(another, [1]);
        try
        {
            await using (var shell = CreateShell(pc.Desktop, temp.Path, new ManualTimeProvider(), keepsChats: true))
            {
                shell.ShowStartupSurface();
                await shell.ForgetPcLocallyCommand.ExecuteAsync(null);
                Assert.False(shell.IsPaired);
                Assert.Equal(0, shell.ChatList.TotalChats);
            }

            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(temp.Path, "chats")));
            Assert.Empty(Directory.EnumerateFiles(temp.Path, "resume*"));
            Assert.False(File.Exists(picture));
            Assert.True(File.Exists(another));
        }
        finally
        {
            File.Delete(picture);
            File.Delete(another);
        }
    }

    private sealed record KeptChats(EfficiencyDesktop Desktop, ListedReads Reads, RemoteChat Trip, RemoteChat Notes, RemoteChat NeverOpened);

    /// <summary>The phone's files, answering as late as a browser's storage can.</summary>
    private sealed class HeldStorage(TempDirectory temp) : IPhoneCopyStore
    {
        private readonly IPhoneCopyStore _files = new MobileSettingsStore(temp.Path).PhoneCopyStore!;
        private TaskCompletionSource? _held;

        public async Task<PhoneCopy> OpenCopyAsync()
        {
            var copy = new PhoneCopy(this);
            await copy.KeepAsync(PhoneCopy.ScopeOf("token"));
            return copy;
        }

        // Release the captured answer inline so the test observes its effect before making assertions.
        public void Hold() => _held = new();

        public void Release() => _held!.SetResult();

        public async Task<PhoneCopyContent?> ReadAsync(string scope, string name)
        {
            var content = await _files.ReadAsync(scope, name);
            if (_held is { } held)
                await held.Task;
            return content;
        }

        public Task<IReadOnlyList<PhoneCopyEntry>> OpenAsync(string scope) => _files.OpenAsync(scope);
        public Task WriteAsync(string scope, string name, string tag, byte[] content) => _files.WriteAsync(scope, name, tag, content);
        public Task DeleteAsync(string scope, IReadOnlyCollection<string> names) => _files.DeleteAsync(scope, names);
        public Task KeepOnlyAsync(IReadOnlyCollection<string> scopes) => _files.KeepOnlyAsync(scopes);
    }

    /// <summary>A run that opened two of three chats, wrote a draft in each, and closed with the trip on screen.</summary>
    private static async Task<KeptChats> KeepTwoChatsAsync(TempDirectory temp)
    {
        var trip = Row("Lisbon trip", 1);
        var notes = Row("Release notes", 5);
        var neverOpened = Row("Never opened here", 9);
        var reads = new ListedReads();
        reads.Chats[trip.Id] = ("trip-1", "Three days");
        reads.Chats[notes.Id] = ("notes-1", "Version 2");
        reads.Chats[neverOpened.Id] = ("never-1", "New to the phone");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, Chats = ListOf(trip, notes, neverOpened) },
            TranscriptResponder = reads.Answer
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider(), keepsChats: true);
        shell.ShowStartupSurface();
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsLive && shell.ChatList.TotalChats == 3);
        foreach (var (chat, draft) in new[] { (notes, "Shorter please"), (trip, "And the hotel?") })
        {
            OpenListed(shell, chat);
            await WaitUntilAsync(() => MarksOf(desktop, chat.Id).Length == 1);
            shell.Chat.PromptText = draft;
        }
        return new KeptChats(desktop, reads, trip, notes, neverOpened);
    }

    /// <summary>The PC's chats change, and the phone has taken it in.</summary>
    private static Task PushChatsAsync(EfficiencyDesktop desktop, MobileShellViewModel shell, RemoteChatPage page) =>
        PushAsync(desktop, shell, RemoteProtocol.Events.Chats,
            JsonSerializer.Serialize(page, RemoteJsonContext.Default.RemoteChatPage));

    /// <summary>The PC pushes an event, and the phone has taken it in.</summary>
    private static async Task PushAsync(EfficiencyDesktop desktop, MobileShellViewModel shell, string name, string data)
    {
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.Client.FrameReceived += frame =>
        {
            if (frame.Event == name)
                taken.TrySetResult();
        };
        desktop.Push(name, data);
        await taken.Task.WaitAsync(WaitTimeout);
    }

    private static void OpenListed(MobileShellViewModel shell, RemoteChat chat) =>
        shell.ChatList.OpenChatCommand.Execute(shell.ChatList.FindChat(chat.Id) ?? new ChatListItemViewModel(chat));

    private static RemoteChat Row(string title, int minutesAgo) => new()
    {
        Id = Guid.NewGuid(), Title = title, MessageCount = 2, UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo)
    };

    private static RemoteChatPage ListOf(params RemoteChat[] chats) => new()
    {
        TotalCount = chats.Length,
        Groups = [new RemoteChatGroup { Label = "Today", Chats = [.. chats] }]
    };
}
