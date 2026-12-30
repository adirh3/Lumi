using Lumi.Mobile.Services;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>What the phone keeps of its PC, how it comes back after a start, and when it goes.</summary>
public sealed class PhoneCopyTests
{
    private const string Scope = "v1-pairing";

    [Fact]
    public async Task SwitchingRetainsOnlyTheOpenConversationAndIgnoresLateChangesToTheOldCopy()
    {
        var row = new RemoteChat { Id = Guid.NewGuid(), Title = "Notes", IsRunning = true };
        var other = Guid.NewGuid();
        var before = new PhoneCopy();
        before.Take(Snapshot(row));
        before.Store(Window(row.Id, "shown", 20, 40), "a");
        before.Store(Window(other, "other", 0, 10), "b");

        var preview = before.ForComputerSwitch(row.Id);
        before.Remove(row.Id);
        before.StoreChats(new RemoteChatPage());

        Assert.False(preview.IsKept);
        Assert.False(Assert.Single(preview.ReadSnapshot()!.Chats.Groups[0].Chats).IsRunning);
        Assert.Equal("shown", (await preview.ReadLatestAsync(row.Id))!.TranscriptVersion);
        Assert.Null(await preview.ReadLatestAsync(other));
    }

    [Fact]
    public async Task TheNextStartHasEverythingTheLastOneRead()
    {
        using var temp = new TempFolder();
        var row = new RemoteChat { Id = Guid.NewGuid(), Title = "Trip", MessageCount = 40, UpdatedAt = DateTimeOffset.UtcNow, IsRunning = true };
        var message = Guid.NewGuid();
        var picture = PhoneCopy.PictureName(row.Id, message, "inline\n0");
        var before = new PhoneCopy(new FilePhoneCopyStore(temp.Path));
        await before.KeepAsync(Scope);
        before.Take(Snapshot(row));
        before.Store(Window(row.Id, "t1", start: 20, end: 40), PhoneCopy.StampOf(row));
        before.StorePage(Window(row.Id, null, start: 5, end: 20), beforeMessageIndex: 20);
        before.StorePicture(picture, "image/png", [1, 2, 3]);
        await before.FlushAsync();

        var after = new PhoneCopy(new FilePhoneCopyStore(temp.Path));
        await after.KeepAsync(Scope);

        Assert.Equal("chats-1", after.KnownSections[RemoteProtocol.SnapshotSections.Chats]);
        var shown = after.ReadSnapshot()!;
        Assert.Equal(["capability"], shown.Capabilities);
        Assert.Equal("Adir", shown.Settings.UserName);
        // What was running then is not known now.
        Assert.False(Assert.Single(shown.Chats.Groups[0].Chats).IsRunning);
        Assert.True(after.IsCurrent(row));
        // Files answer at once, so the app's first frame can show the chat.
        var latest = after.ReadLatestAsync(row.Id);
        Assert.True(latest.IsCompletedSuccessfully);
        Assert.Equal("t1", (await latest)!.TranscriptVersion);
        Assert.Equal(5, (await after.ReadPageAsync(row.Id, 20))!.WindowStartMessageIndex);
        var kept = await after.ReadPictureAsync(picture);
        Assert.Equal("image/png", kept!.Tag);
        Assert.Equal(new byte[] { 1, 2, 3 }, kept.Bytes);
        Assert.Equal(1, after.Stored.Chats);
    }

    [Fact]
    public async Task APartShownFromTheCopyCountsAsChangedUntilThePcConfirmsItOnce()
    {
        using var temp = new TempFolder();
        var row = new RemoteChat { Id = Guid.NewGuid(), Title = "Trip", IsRunning = true };
        var before = new PhoneCopy(new FilePhoneCopyStore(temp.Path));
        await before.KeepAsync(Scope);
        before.Take(Snapshot(row));
        await before.FlushAsync();
        var after = new PhoneCopy(new FilePhoneCopyStore(temp.Path));
        await after.KeepAsync(Scope);
        after.ReadSnapshot();

        var unchanged = new RemoteSnapshot { UnchangedSections = [.. after.KnownSections.Keys] };
        var confirmed = after.Take(unchanged);
        Assert.True(confirmed.ChatsChanged);
        // The PC's own word: the chat is running after all.
        Assert.True(Assert.Single(confirmed.Chats!.Groups[0].Chats).IsRunning);
        Assert.False(after.Take(unchanged).ChatsChanged);

        // A live update moved the list on, so no version describes it any more.
        after.ForgetVersion(RemoteProtocol.SnapshotSections.Chats);
        Assert.DoesNotContain(RemoteProtocol.SnapshotSections.Chats, after.KnownSections.Keys);
    }

    [Fact]
    public async Task UnfinishedWorkIsShownAsItStoodAndTheChatIsThenReadWhole()
    {
        var chatId = Guid.NewGuid();
        var copy = new PhoneCopy();
        var window = Window(chatId, "t1", 0, 2);
        window.Turns[0].Items.Add(new RemoteTranscriptItem
        {
            Id = "work", Kind = RemoteProtocol.ItemKinds.Activity, Status = "InProgress",
            Cards =
            [
                new()
                {
                    Id = "card", IsActive = true, IsOpen = true,
                    Steps = [new() { Id = "step", Status = "InProgress", StartedAt = DateTimeOffset.UtcNow, IsOpen = true }],
                    Agents = [new() { Id = "agent", Status = "InProgress", StatusText = "Running", StartedAt = DateTimeOffset.UtcNow }, new() { Id = "ended", Status = "Failed", StatusText = "Failed" }]
                }
            ]
        });
        window.Turns[0].Items.Add(new RemoteTranscriptItem { Id = "reply", Text = "So far", IsStreaming = true });
        copy.Store(window, "stamp");

        var shown = (await copy.ReadLatestAsync(chatId))!;
        Assert.Equal("Completed", shown.Turns[0].Items[1].Status);
        var card = Assert.Single(shown.Turns[0].Items[1].Cards!);
        Assert.False(card.IsActive);
        // Nothing opens by itself that only the PC can fill.
        Assert.False(card.IsOpen || card.Steps![0].IsOpen);
        // Its clock would otherwise count on from when the step started.
        Assert.Equal((null, null), (card.Steps![0].Status, card.Steps[0].StartedAt));
        Assert.Equal([(null, "", null), ("Failed", "Failed", null)], card.Agents!.Select(static agent => (agent.Status, agent.StatusText, agent.StartedAt)));
        Assert.False(shown.Turns[0].Items[2].IsStreaming);
        // Its rows only look finished, so the PC must not be asked to confirm them.
        Assert.Null(shown.TranscriptVersion);

        var held = copy.HeldWindow(chatId)!;
        Assert.Equal("InProgress", held.Turns[0].Items[1].Status);
        Assert.True(held.Turns[0].Items[1].Cards![0].IsActive);
        Assert.Equal("t1", held.TranscriptVersion);
    }

    /// <summary>My Lumi's card says how its chat stands. Whether that one still works, or waits for the user, only the PC knows.</summary>
    [Theory]
    [InlineData(ChatListState.Working, ChatListState.Idle)]
    [InlineData(ChatListState.NeedsYouNow, ChatListState.Idle)]
    [InlineData(ChatListState.Background, ChatListState.Idle)]
    [InlineData(ChatListState.Unread, ChatListState.Unread)]
    public async Task AChatOnACardIsNotAtWorkUntilThePcSaysSo(ChatListState stored, ChatListState shown)
    {
        var chatId = Guid.NewGuid();
        var copy = new PhoneCopy();
        var window = Window(chatId, "t1", 0, 2);
        window.Turns[0].Items.Add(new RemoteTranscriptItem
        {
            Id = "card", Kind = RemoteProtocol.ItemKinds.Chat, LinkedChatId = Guid.NewGuid(), LinkedChatState = stored.ToString()
        });
        copy.Store(window, "stamp");

        var read = (await copy.ReadLatestAsync(chatId))!;
        Assert.Equal(shown.ToString(), read.Turns[0].Items[1].LinkedChatState);
        Assert.Equal(shown == stored ? "t1" : null, read.TranscriptVersion);
    }

    [Fact]
    public async Task ApprovalsAreNeverRestoredFromTheLatestWindowOrAnEarlierPage()
    {
        using var temp = new TempFolder();
        var id = Guid.NewGuid();
        var copy = new PhoneCopy(new FilePhoneCopyStore(temp.Path));
        await copy.KeepAsync(Scope);
        var latest = Window(id, "t1", 20, 40);
        var page = Window(id, null, 0, 20);
        latest.Status.Approvals = page.Status.Approvals = [new() { Id = "pending", Subject = "A private command" }];
        copy.Store(latest, "1");
        copy.StorePage(page, 20);
        await copy.FlushAsync();

        var restarted = new PhoneCopy(new FilePhoneCopyStore(temp.Path));
        await restarted.KeepAsync(Scope);
        Assert.Null((await restarted.ReadLatestAsync(id))!.Status.Approvals);
        Assert.Null((await restarted.ReadPageAsync(id, 20))!.Status.Approvals);
    }

    [Fact]
    public async Task EarlierPagesStayOnlyWhileTheyLeadBackFromTheLatestWindow()
    {
        using var temp = new TempFolder();
        var chatId = Guid.NewGuid();
        var copy = new PhoneCopy(new FilePhoneCopyStore(temp.Path));
        await copy.KeepAsync(Scope);
        copy.Store(Window(chatId, "t1", 40, 60), "1");
        copy.StorePage(Window(chatId, null, 20, 40), 40);
        copy.StorePage(Window(chatId, null, 0, 20), 20);
        copy.Store(Window(chatId, "t2", 40, 60), "2");
        Assert.True(copy.HoldsPage(chatId, 40));
        Assert.True(copy.HoldsPage(chatId, 20));

        // The chat moved on: nothing says what lies between the page and the new window.
        copy.Store(Window(chatId, "t3", 44, 64), "3");
        Assert.False(copy.HoldsPage(chatId, 40));
        Assert.False(copy.HoldsPage(chatId, 20));
        await copy.FlushAsync();
        Assert.Empty(Directory.GetFiles(Path.Combine(temp.Path, Scope), "page.*"));
    }

    [Fact]
    public async Task ForgettingRemovesWhatIsStoredAndWhatWasAboutToBe()
    {
        using var temp = new TempFolder();
        var chatId = Guid.NewGuid();
        var copy = new PhoneCopy(new FilePhoneCopyStore(temp.Path));
        await copy.KeepAsync(Scope);
        copy.Take(Snapshot(new RemoteChat { Id = chatId }));
        await copy.FlushAsync();
        copy.Store(Window(chatId, "t1", 0, 2), "1");
        var writing = copy.FlushAsync();
        await copy.ForgetAsync();
        await writing;

        Assert.Empty(Directory.GetDirectories(temp.Path));
        Assert.False(copy.IsKept);
        Assert.False(copy.Holds(chatId));
        Assert.Null(copy.ReadSnapshot());

        // Nothing stores for a pairing that ended.
        copy.Store(Window(chatId, "t2", 0, 2), "2");
        await copy.FlushAsync();
        Assert.Empty(Directory.GetDirectories(temp.Path));
    }

    [Fact]
    public async Task PairingAgainAtOnceKeepsTheNewPcsChatsAndOnlyThose()
    {
        using var temp = new TempFolder();
        const string nextScope = "v1-next";
        var store = new SlowStore(new FilePhoneCopyStore(temp.Path));
        var copy = new PhoneCopy(store);
        await copy.KeepAsync(Scope);
        copy.Store(Window(Guid.NewGuid(), "t1", 0, 2), "1");
        await copy.FlushAsync();

        // Nothing waits for the old pairing's removal, which storage answers later than it was asked.
        _ = copy.ForgetAsync();
        await copy.KeepAsync(nextScope);
        var chatId = Guid.NewGuid();
        copy.Store(Window(chatId, "t2", 0, 2), "2");
        await copy.FlushAsync();

        Assert.Equal([nextScope], Directory.GetDirectories(temp.Path).Select(Path.GetFileName));
        Assert.Equal($"chat.{chatId:N}", Path.GetFileName(Assert.Single(Directory.GetFiles(Path.Combine(temp.Path, nextScope)))));

        // Stopped while it opens: it doesn't start keeping after all.
        await copy.ForgetAsync();
        var opening = copy.KeepAsync(Scope);
        await copy.ForgetAsync(keepInMemory: true);
        await opening;
        Assert.False(copy.IsKept);
        Assert.Null(store.Open);
    }

    [Fact]
    public async Task KeepingChatsPartWayThroughARunStoresWhatItAlreadyRead()
    {
        using var temp = new TempFolder();
        var row = new RemoteChat { Id = Guid.NewGuid(), Title = "Trip", MessageCount = 2 };
        var copy = new PhoneCopy(new FilePhoneCopyStore(temp.Path));
        copy.Take(Snapshot(row));
        copy.Store(Window(row.Id, "t1", 0, 2), PhoneCopy.StampOf(row));
        await copy.FlushAsync();
        Assert.Empty(Directory.GetDirectories(temp.Path));

        await copy.KeepAsync(Scope);
        await copy.FlushAsync();
        var after = new PhoneCopy(new FilePhoneCopyStore(temp.Path));
        await after.KeepAsync(Scope);
        Assert.NotNull(after.ReadSnapshot());
        Assert.True(after.IsCurrent(row));

        // Turned off again, this run still shows what it has, and the next one starts empty.
        await after.ForgetAsync(keepInMemory: true);
        Assert.NotNull(after.ReadSnapshot());
        Assert.Empty(Directory.GetDirectories(temp.Path));
    }

    [Fact]
    public async Task ChatsThePcNoLongerListsLeaveThePhone()
    {
        using var temp = new TempFolder();
        var time = new ManualTimeProvider();
        var listed = Guid.NewGuid();
        var unlisted = Guid.NewGuid();
        var copy = new PhoneCopy(new FilePhoneCopyStore(temp.Path), time);
        await copy.KeepAsync(Scope);
        copy.Store(Window(listed, "a", 0, 2), "1");
        copy.Store(Window(unlisted, "b", 0, 2), "1");

        // Only the first page: the chat may be further down.
        copy.KeepListed(new HashSet<Guid> { listed }, isWholeList: false);
        Assert.True(copy.Holds(unlisted));
        await copy.FlushAsync();
        time.Advance(PhoneCopy.UnlistedChatsStay + TimeSpan.FromMinutes(1));
        copy.KeepListed(new HashSet<Guid> { listed }, isWholeList: false);
        Assert.False(copy.Holds(unlisted));
        Assert.True(copy.Holds(listed));

        copy.KeepListed(new HashSet<Guid>(), isWholeList: true);
        Assert.False(copy.Holds(listed));
        await copy.FlushAsync();
        Assert.Empty(Directory.GetFiles(temp.Path, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task TheChatsLeftAloneLongestGiveWayWhenStorageIsFull()
    {
        using var temp = new TempFolder();
        var time = new ManualTimeProvider();
        var copy = new PhoneCopy(new FilePhoneCopyStore(temp.Path), time) { TextLimit = 30_000 };
        await copy.KeepAsync(Scope);
        var chats = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var chatId in chats[..3])
        {
            copy.Store(Window(chatId, "t", 0, 2, new string('x', 9_000)), "1");
            time.Advance(TimeSpan.FromMinutes(1));
        }
        // The first is opened again before the fourth, which there is no room for.
        await copy.ReadLatestAsync(chats[0]);
        time.Advance(TimeSpan.FromMinutes(1));
        copy.Store(Window(chats[3], "t", 0, 2, new string('x', 9_000)), "1");
        await copy.FlushAsync();

        Assert.True(copy.Holds(chats[0]));
        Assert.False(copy.Holds(chats[1]));
        Assert.True(copy.Holds(chats[2]));
        Assert.True(copy.Holds(chats[3]));
    }

    [Fact]
    public async Task ReadingAheadStoresChatsWithoutTakingTheirPlaceFromThoseInUse()
    {
        using var temp = new TempFolder();
        var time = new ManualTimeProvider();
        var copy = new PhoneCopy(new FilePhoneCopyStore(temp.Path), time);
        await copy.KeepAsync(Scope);
        var inUse = Guid.NewGuid();
        copy.Store(Window(inUse, "t1", 0, 2), "1");
        var ahead = Enumerable.Range(0, PhoneCopy.WindowsInMemory + 2).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var chatId in ahead)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            copy.Store(Window(chatId, "t1", 0, 2, "Ahead"), "1", isAhead: true);
        }
        // Read ahead again, the open chat is current in memory too.
        copy.Store(Window(inUse, "t2", 0, 4), "2", isAhead: true);
        await copy.FlushAsync();

        Assert.Equal("t2", copy.HeldWindow(inUse)?.TranscriptVersion);
        Assert.All(ahead, chatId => Assert.Null(copy.HeldWindow(chatId)));
        Assert.Equal("Ahead", (await copy.ReadLatestAsync(ahead[0]))!.Turns[0].Items[0].Text);
    }

    [Fact]
    public async Task ACopyThatCannotBeStoredGoesOnInMemoryAndTakesNoMoreThanItMay()
    {
        var time = new ManualTimeProvider();
        var chats = Enumerable.Range(0, PhoneCopy.WindowsInMemory + 1).Select(_ => Guid.NewGuid()).ToArray();
        var copy = new PhoneCopy(new FullStore(), time);
        await copy.KeepAsync(Scope);
        foreach (var chatId in chats)
        {
            copy.Store(Window(chatId, "t1", 20, 40), "1");
            time.Advance(TimeSpan.FromMinutes(1));
        }
        copy.StorePage(Window(chats[^1], null, 0, 20), 20);
        await copy.FlushAsync();

        Assert.False(copy.Holds(chats[0]));
        Assert.Null(await copy.ReadLatestAsync(chats[0]));
        Assert.False(copy.HoldsPage(chats[^1], 20));
        foreach (var chatId in chats[1..])
            Assert.Equal("t1", (await copy.ReadLatestAsync(chatId))!.TranscriptVersion);
        Assert.Equal((0, 0L), copy.Stored);
    }

    [Fact]
    public async Task ADamagedConversationIsForgottenRatherThanShown()
    {
        using var temp = new TempFolder();
        var chatId = Guid.NewGuid();
        var store = new FilePhoneCopyStore(temp.Path);
        await store.WriteAsync(Scope, $"chat.{chatId:N}", "1", "{ cut short"u8.ToArray());
        var copy = new PhoneCopy(store);
        await copy.KeepAsync(Scope);
        Assert.True(copy.Holds(chatId));
        Assert.Null(await copy.ReadLatestAsync(chatId));
        Assert.False(copy.Holds(chatId));
        await copy.FlushAsync();
        Assert.Empty(Directory.GetFiles(temp.Path, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task AChatIsStillThereAfterStorageDidNotAnswerOnce()
    {
        using var temp = new TempFolder();
        var chatId = Guid.NewGuid();
        var store = new SlowStore(new FilePhoneCopyStore(temp.Path));
        var before = new PhoneCopy(store);
        await before.KeepAsync(Scope);
        before.Store(Window(chatId, "t1", 20, 40), "1");
        before.StorePage(Window(chatId, null, 0, 20, "Earlier"), 20);
        await before.FlushAsync();

        var copy = new PhoneCopy(store);
        await copy.KeepAsync(Scope);
        store.Answers = false;
        Assert.Null(await copy.ReadLatestAsync(chatId));
        Assert.Null(await copy.ReadPageAsync(chatId, 20));
        store.Answers = true;
        Assert.Equal("t1", (await copy.ReadLatestAsync(chatId))?.TranscriptVersion);
        Assert.Equal("Earlier", (await copy.ReadPageAsync(chatId, 20))?.Turns[0].Items[0].Text);
    }

    [Fact]
    public async Task ARemovalTheAppDidNotLiveToFinishIsFinishedAtTheNextStart()
    {
        using var temp = new TempFolder();
        var settings = new MobileSettingsStore(temp.Path);
        var copy = await PhoneCopy.OpenAsync(settings, new MobileConnectionSettings { Token = "token", KeepsChats = true });
        copy.Store(Window(Guid.NewGuid(), "t1", 0, 2), "1");
        await copy.FlushAsync();
        Assert.NotEmpty(Directory.EnumerateFiles(temp.Path, "chat.*", SearchOption.AllDirectories));

        // The choice was saved, and the app closed before its chats were gone.
        var next = await PhoneCopy.OpenAsync(settings, new MobileConnectionSettings { Token = "token", KeepsChats = false });
        await next.FlushAsync();
        Assert.Empty(Directory.EnumerateFiles(temp.Path, "chat.*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task WhatAnotherBuildOfTheAppStoredIsShownAndAskedForWhole()
    {
        using var temp = new TempFolder();
        var store = new FilePhoneCopyStore(temp.Path);
        var chat = new RemoteChat { Id = Guid.NewGuid(), Title = "Chat", MessageCount = 40, UpdatedAt = DateTimeOffset.UnixEpoch };
        async Task<PhoneCopy> KeepAsync()
        {
            var copy = new PhoneCopy(store);
            await copy.KeepAsync(Scope);
            return copy;
        }

        var before = await KeepAsync();
        before.Take(Snapshot(chat));
        before.Store(Window(chat.Id, "t1", 20, 40), PhoneCopy.StampOf(chat));
        before.StorePage(Window(chat.Id, null, 0, 20, "Earlier"), 20);
        await before.FlushAsync();
        // An older app stores only the fields it knows, under the versions of a PC that sent more.
        foreach (var entry in (await store.OpenAsync(Scope)).Where(entry => !entry.Name.StartsWith("page.", StringComparison.Ordinal)))
            await store.WriteAsync(Scope, entry.Name, "older" + entry.Tag, (await store.ReadAsync(Scope, entry.Name))!.Bytes);

        var copy = await KeepAsync();
        Assert.Empty(copy.KnownSections);
        Assert.Equal("Chat", copy.ReadSnapshot()?.Chats.Groups[0].Chats[0].Title);
        Assert.False(copy.IsCurrent(chat));
        var shown = await copy.ReadLatestAsync(chat.Id);
        Assert.Equal("Hello", shown?.Turns[0].Items[0].Text);
        Assert.Null(shown?.TranscriptVersion);
        Assert.Equal("Earlier", (await copy.ReadPageAsync(chat.Id, 20))?.Turns[0].Items[0].Text);

        // Once this build has read them, the PC only confirms them.
        copy.Take(Snapshot(chat));
        copy.Store(Window(chat.Id, "t1", 20, 40), PhoneCopy.StampOf(chat));
        await copy.FlushAsync();
        var next = await KeepAsync();
        Assert.Equal(3, next.KnownSections.Count);
        Assert.True(next.IsCurrent(chat));
        Assert.Equal("t1", (await next.ReadLatestAsync(chat.Id))?.TranscriptVersion);
    }

    private static RemoteSnapshot Snapshot(RemoteChat chat) => new()
    {
        HostName = "PC",
        Capabilities = ["capability"],
        Chats = new RemoteChatPage { TotalCount = 1, Groups = [new RemoteChatGroup { Label = "Today", Chats = [chat] }] },
        Settings = new RemoteSettings { UserName = "Adir" },
        ChatsVersion = "chats-1",
        LibraryVersion = "library-1",
        SettingsVersion = "settings-1"
    };

    private static RemoteTranscript Window(Guid chatId, string? version, int start, int end, string text = "Hello") => new()
    {
        ChatId = chatId,
        Title = "Chat",
        TranscriptVersion = version,
        IsLatestWindow = version is not null,
        WindowStartMessageIndex = start,
        WindowEndMessageIndex = end,
        TotalRawMessageCount = 60,
        HasEarlierMessages = start > 0,
        Turns = [new RemoteTranscriptTurn { Id = "turn", Items = [new RemoteTranscriptItem { Id = "user", Kind = RemoteProtocol.ItemKinds.User, Text = text }] }]
    };

    /// <summary>
    /// Storage as a browser keeps it: it answers later, or not at all, and takes writes for the scope opened last alone.
    /// </summary>
    private sealed class SlowStore(IPhoneCopyStore files) : IPhoneCopyStore
    {
        public string? Open { get; private set; }

        public bool Answers { get; set; } = true;

        public async Task<IReadOnlyList<PhoneCopyEntry>> OpenAsync(string scope)
        {
            await Task.Delay(20);
            Open = scope;
            return await files.OpenAsync(scope);
        }

        public Task<PhoneCopyContent?> ReadAsync(string scope, string name) =>
            Answers ? files.ReadAsync(scope, name) : throw new TimeoutException("Browser storage did not answer.");

        public Task WriteAsync(string scope, string name, string tag, byte[] content) =>
            scope == Open ? files.WriteAsync(scope, name, tag, content) : throw new InvalidOperationException("Not the open scope.");

        public Task DeleteAsync(string scope, IReadOnlyCollection<string> names) => files.DeleteAsync(scope, names);

        public async Task KeepOnlyAsync(IReadOnlyCollection<string> scopes)
        {
            await Task.Delay(40);
            if (scopes.Count == 0)
                Open = null;
            await files.KeepOnlyAsync(scopes);
        }
    }

    /// <summary>Storage a browser refuses, as in a private window.</summary>
    private sealed class FullStore : IPhoneCopyStore
    {
        public Task<IReadOnlyList<PhoneCopyEntry>> OpenAsync(string scope) => throw new IOException("No storage.");
        public Task<PhoneCopyContent?> ReadAsync(string scope, string name) => throw new IOException("No storage.");
        public Task WriteAsync(string scope, string name, string tag, byte[] content) => throw new IOException("No storage.");
        public Task DeleteAsync(string scope, IReadOnlyCollection<string> names) => throw new IOException("No storage.");
        public Task KeepOnlyAsync(IReadOnlyCollection<string> scopes) => throw new IOException("No storage.");
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("lumi-phone-copy-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
