using Lumi.Mobile.ViewModels;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>
/// The chat list never reshuffles while it is on screen: live pushes update rows where they are,
/// and the desktop's recency order returns when the list is loaded again.
/// </summary>
public sealed class ChatListStableOrderTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    [Fact]
    public void LiveUpdatesChangeRowsWhereTheyAre()
    {
        var (a, b, c) = (Row("A", -1), Row("B", -2), Row("C", -3));
        var list = new ChatListViewModel(new PageSink());
        list.Apply(Page(Group("Today", a, b, c)));
        var rows = Rows(list);

        // An agent in C finishes a step and B gets a reply: both now have the newest activity.
        list.ApplyLive(Patch(Group("Today", Updated(c, minutes: 0, running: true, preview: "Working"))));
        list.ApplyLive(Patch(Group("Today", Updated(b, minutes: 1, unread: true))));

        Assert.Equal(["A", "B", "C"], Rows(list).Select(row => row.Title));
        Assert.Equal(rows, Rows(list));
        Assert.True(rows[2].IsRunning);
        Assert.Equal("Working", rows[2].Preview);
        Assert.True(rows[1].HasUnreadMessages);
    }

    [Fact]
    public void SendingInAnOlderChatMovesOnlyThatRowAndReopeningKeepsItAtTheTop()
    {
        var (first, second, older) = (Row("First", -1), Row("Second", -2), Row("Older", -1440));
        using var list = new ChatListViewModel(new PageSink());
        list.Apply(Page(Group("Today", first, second), Group("Yesterday", older)));
        var rows = Rows(list);

        var sent = Updated(older, minutes: 0, running: true, preview: "A new message");
        list.PromoteChat(sent);
        Assert.Equal([rows[2], rows[0], rows[1]], Rows(list));

        var rowChanges = 0;
        list.Rows.CollectionChanged += (_, _) => rowChanges++;
        // The server first page on reopening the drawer agrees with the local send.
        list.ApplyLive(Page(Group("Today", sent, first, second)), replace: true);
        // Newer activity from other chats still updates in place.
        var activity = Patch(Group("Today", Updated(second, minutes: 1, running: true)));
        activity.TotalCount = 3;
        list.ApplyLive(activity);
        Assert.Equal([rows[2], rows[0], rows[1]], Rows(list));
        Assert.True(rows[1].IsRunning);
        Assert.Equal(0, rowChanges);
    }

    [Fact]
    public void NewChatsAppearAtTheTopAndPinningOrDeletingStillMovesRows()
    {
        var (a, b) = (Row("A", -1), Row("B", -2));
        var list = new ChatListViewModel(new PageSink());
        list.Apply(Page(Group("Today", a, b)));

        list.ApplyLive(Patch(Group("Today", Row("D", 1), Row("E", 0))));
        Assert.Equal(["D", "E", "A", "B"], Rows(list).Select(row => row.Title));

        list.ApplyLive(Patch(Group("Pinned", Updated(b, minutes: -2, pinned: true))));
        Assert.Equal(["Pinned", "Today"], list.Groups.Select(group => group.Label));
        Assert.Equal(["B", "D", "E", "A"], Rows(list).Select(row => row.Title));

        var page = Patch();
        page.RemovedChatIds = [a.Id];
        list.ApplyLive(page);
        Assert.Equal(["B", "D", "E"], Rows(list).Select(row => row.Title));
    }

    [Fact]
    public async Task LoadingTheListAgainRestoresTheDesktopsOrder()
    {
        var (a, b, c) = (Row("A", -1), Row("B", -2), Row("C", -3));
        var sink = new PageSink();
        var list = new ChatListViewModel(sink);
        list.Apply(Page(Group("Today", a, b, c)));
        var newest = Updated(c, minutes: 0);
        list.ApplyLive(Patch(Group("Today", newest)));
        Assert.Equal(["A", "B", "C"], Rows(list).Select(row => row.Title));

        sink.Next = Page(Group("Today", newest, a, b));
        await list.RefreshFromServerAsync();

        Assert.Equal(["C", "A", "B"], Rows(list).Select(row => row.Title));
    }

    [Fact]
    public async Task AFilteredListUpdatesTheRowsItShowsWithoutLoadingAgain()
    {
        var projectId = Guid.NewGuid();
        var (p1, p2) = (Row("P1", -1, projectId), Row("P2", -2, projectId));
        var sink = new PageSink { Next = Page(Group("Today", p1, p2)) };
        var list = new ChatListViewModel(sink);
        list.ProjectFilterId = projectId;
        await WaitUntilAsync(() => Rows(list).Count == 2);
        var requests = sink.Requests;

        list.ApplyLive(Patch(Group(
            "Today",
            Row("Another project", 1, Guid.NewGuid()),
            Row("P3", 0, projectId),
            Updated(p2, minutes: 0, running: true))));

        Assert.Equal(requests, sink.Requests);
        Assert.Equal(["P1", "P2"], Rows(list).Select(row => row.Title));
        Assert.True(Rows(list)[1].IsRunning);
    }

    [Fact]
    public async Task AFilteredListLoadsAgainWhenOneOfItsChatsLeavesIt()
    {
        var projectId = Guid.NewGuid();
        var (p1, p2) = (Row("P1", -1, projectId), Row("P2", -2, projectId));
        var sink = new PageSink { Next = Page(Group("Today", p1, p2)) };
        var list = new ChatListViewModel(sink);
        list.ProjectFilterId = projectId;
        await WaitUntilAsync(() => Rows(list).Count == 2);

        // P2 is moved to another project on the PC: the list asks for its chats again.
        sink.Next = Page(Group("Today", p1));
        var moved = Updated(p2, minutes: 0);
        moved.ProjectId = Guid.NewGuid();
        list.ApplyLive(Patch(Group("Today", moved)));
        await WaitUntilAsync(() => sink.Requests == 2 && !list.IsRefreshing);
        Assert.Equal(["P1"], Rows(list).Select(row => row.Title));
        Assert.Equal(1, list.MatchingChatCount);

        // P1 is deleted: the list is empty and says so.
        sink.Next = Page();
        var deleted = Patch();
        deleted.RemovedChatIds = [p1.Id];
        list.ApplyLive(deleted);
        await WaitUntilAsync(() => sink.Requests == 3 && !list.IsRefreshing);
        Assert.True(list.IsEmpty);
        Assert.True(list.ShowEmptyState);
    }

    /// <summary>
    /// The PC sends its whole first page when a chat was archived. The same page greets a phone that just read its list,
    /// which then has nothing to ask for.
    /// </summary>
    [Fact]
    public async Task AProjectsListLoadsAgainWhenAChatIsArchived()
    {
        var projectId = Guid.NewGuid();
        var (kept, archived) = (Row("Kept", -1, projectId), Row("Archived", -2, projectId));
        var sink = new PageSink { Next = Whole("before", kept, archived) };
        using var list = new ChatListViewModel(sink);
        list.ProjectFilterId = projectId;
        await WaitUntilAsync(() => Rows(list).Count == 2);

        list.ApplyLive(Whole("before", kept, archived));
        Assert.False(list.IsRefreshing);

        sink.Next = Whole("after", kept);
        list.ApplyLive(Whole("after", kept));
        await WaitUntilAsync(() => sink.Requests == 2 && !list.IsRefreshing);
        Assert.Equal(["Kept"], Rows(list).Select(row => row.Title));

        static RemoteChatPage Whole(string version, params RemoteChat[] rows)
        {
            var page = Page(Group("Today", rows));
            (page.ReplaceFirstPage, page.FilterVersion) = (true, version);
            return page;
        }
    }

    [Fact]
    public async Task FailedFilterChangeCannotAppendFromThePreviousPageCursor()
    {
        var first = Page(Group("Today", Row("Other chat", -1)));
        first.HasMore = true;
        first.TotalCount = 2;
        var sink = new PageSink { Fail = true };
        using var list = new ChatListViewModel(sink);
        list.Apply(first);

        var tag = new RemoteChatTag(Guid.NewGuid(), "Review", "#A78BFA");
        list.SetScope(null, new([tag.Id]));
        Assert.NotNull(list.LoadErrorText);

        var match = Row("Review this", -2);
        match.Tag = tag;
        sink.Fail = false;
        sink.Next = Page(Group("Today", match));
        await list.LoadMoreChatsCommand.ExecuteAsync(null);
        Assert.Equal(1, sink.Requests);
        Assert.False(list.HasMoreChats);
        Assert.NotNull(list.LoadErrorText);
        Assert.Empty(Rows(list));

        await list.RetryLoadCommand.ExecuteAsync(null);
        Assert.Equal(0, sink.LastOffset);
        Assert.Null(list.LoadErrorText);
        Assert.Equal(match.Id, Assert.Single(Rows(list)).Id);
    }

    [Fact]
    public async Task OlderUnreadChatFillsTheEndOfThePageWhenAReplyIsRead()
    {
        var replies = Enumerable.Range(1, 121).Select(i => Updated(Row($"Chat {i}", -i), -i, unread: true)).ToList();
        var first = Page(Group("Unread", [.. replies.Take(120)]));
        first.TotalCount = replies.Count;
        first.HasMore = true;
        var sink = new PageSink { Next = first };
        using var list = new ChatListViewModel(sink);
        list.SetScope(null, new(Status: ChatFilterStatus.Unread));
        var original = Rows(list);

        replies.RemoveAt(119);
        sink.Next = Page(Group("Unread", [.. replies]));
        list.ApplyLive(new RemoteChatPage { IsPatch = true, FilterVersion = "read" });
        await WaitUntilAsync(() => sink.Requests == 2 && !list.IsRefreshing);
        var refreshed = Rows(list);
        Assert.Equal(replies[^1].Id, refreshed[^1].Id);
        Assert.Equal(original.Take(119), refreshed.Take(119));
    }

    [Fact]
    public async Task AStatusChangeRefreshesAllLoadedPagesWithoutShufflingOrDroppingTheOpenedReply()
    {
        var chats = Enumerable.Range(1, 250).Select(i => Updated(Row($"Chat {i}", -i), -i, unread: true)).ToList();
        var version = "before";
        var sink = new PageSink
        {
            Filtered = (offset, limit, filter) =>
            {
                var matches = chats.Where(c => c.HasUnreadMessages || c.Id == filter.Retain).ToList();
                var page = Page(Group("Unread", [.. matches.Skip(offset).Take(limit)]));
                page.TotalCount = matches.Count;
                page.HasMore = offset + limit < matches.Count;
                page.FilterVersion = version;
                return page;
            }
        };
        using var list = new ChatListViewModel(sink);
        list.SetScope(null, new(Status: ChatFilterStatus.Unread));
        await list.LoadMoreChatsCommand.ExecuteAsync(null);
        await list.LoadMoreChatsCommand.ExecuteAsync(null);
        var original = Rows(list);
        Assert.Equal(250, original.Count);

        list.SelectedChatId = original[^1].Id;
        list.SetUnread(list.SelectedChatId, false);
        chats.Reverse();
        chats.RemoveAt(1);
        chats.Insert(0, Updated(Row("New reply", 0), 0, unread: true));
        version = "after";
        list.ApplyLive(new RemoteChatPage { IsPatch = true, FilterVersion = version });
        await WaitUntilAsync(() => !list.IsRefreshing && list.FindChat(chats[0].Id) is not null);

        Assert.Equal("New reply", Rows(list)[0].Title);
        Assert.Equal(original.Where(row => row != original[^2]), Rows(list).Skip(1));
        Assert.True(original[^1].IsSelected);
        Assert.False(original[^1].HasUnreadMessages);
        Assert.False(list.HasMoreChats);
    }

    [Fact]
    public async Task MyLumiKeepsItsOwnSpotAcrossProjectPagesAndLiveUpdates()
    {
        var projectId = Guid.NewGuid();
        var projectChat = Row("In project", -2, projectId);
        var pinned = Updated(Row("Pinned chat", -3), -3, pinned: true);
        var companion = Row("Mika", -1);
        companion.IsCompanion = true;
        companion.Preview = "I found a new anime for your list.";
        companion.Companion = new() { Name = "Mika", Glyph = "✨", ColorId = "sky" };

        var sink = new PageSink();
        using var list = new ChatListViewModel(sink, showCompanionShortcut: true);
        list.Apply(Page(Group("Pinned", companion, pinned), Group("Today", projectChat)));

        var shortcut = Assert.IsType<ChatListItemViewModel>(list.CompanionChat);
        Assert.Equal(companion.Id, shortcut.Id);
        Assert.Equal(companion.Preview, shortcut.CompanionPreview);
        Assert.Equal("✨", shortcut.CompanionFace?.Glyph);
        Assert.DoesNotContain(shortcut, Rows(list));
        Assert.Equal(2, list.MatchingChatCount);

        sink.Next = Page(Group("Today", projectChat));
        sink.Next.HasMore = true;
        sink.Next.TotalCount = 2;
        list.ProjectFilterId = projectId;
        await WaitUntilAsync(() => !list.IsRefreshing);
        Assert.Same(shortcut, list.CompanionChat);
        Assert.Equal(projectChat.Id, Assert.Single(Rows(list)).Id);
        Assert.Equal(2, list.MatchingChatCount);
        Assert.Equal(1, list.VisibleChatCount);

        list.SelectedChatId = companion.Id;
        Assert.True(shortcut.IsSelected);
        list.SetUnread(companion.Id, true);
        Assert.True(shortcut.HasUnreadMessages);
        companion.Preview = "A new message";
        list.ApplyLive(Patch(Group("Pinned", companion)));
        Assert.Same(shortcut, list.CompanionChat);
        Assert.True(shortcut.HasUnreadMessages);
        Assert.Equal("A new message", shortcut.CompanionPreview);

        // Its last words stay while it works. Before it has said any, it is typing them, or waits for a hello.
        companion.IsRunning = true;
        list.ApplyLive(Patch(Group("Pinned", companion)));
        Assert.Equal("A new message", shortcut.CompanionPreview);
        companion.Preview = null;
        list.ApplyLive(Patch(Group("Pinned", companion)));
        Assert.Equal("typing…", shortcut.CompanionPreview);
        companion.IsRunning = false;
        list.ApplyLive(Patch(Group("Pinned", companion)));
        Assert.Equal("Say hi 👋", shortcut.CompanionPreview);

        var requests = sink.Requests;
        list.ApplyLive(Page(Group("Today", projectChat)));
        Assert.Null(list.CompanionChat);
        Assert.Equal(requests, sink.Requests);
        var older = Row("Older project chat", -1440, projectId);
        sink.Next = Page(Group("Yesterday", older));
        sink.Next.TotalCount = 2;
        await list.LoadMoreChatsCommand.ExecuteAsync(null);
        Assert.Equal(1, sink.LastOffset);
        Assert.Equal([projectChat.Id, older.Id], Rows(list).Select(row => row.Id));

        // A fresh phone in a project can receive the shortcut directly from the existing all-chats feed.
        using var coldList = new ChatListViewModel(sink, showCompanionShortcut: true);
        sink.Next = Page();
        coldList.ProjectFilterId = projectId;
        coldList.ApplyLive(Page(Group("Pinned", companion)), replace: true);
        Assert.Equal(companion.Id, coldList.CompanionChat?.Id);
        Assert.True(coldList.ShowEmptyState);
    }

    [Fact]
    public async Task StatusGroups_PreserveStatusAcrossApplyMergePageMergeLiveAndSnapshot()
    {
        var pinned = Updated(Row("Pinned", -1), -1, pinned: true);
        var waiting = Row("Waiting", -2);
        var read = Row("Read", -10);
        var olderRead = Row("Older read", -60);
        var working = Updated(Row("Working", 0), 0, running: true);
        var sink = new PageSink();
        using var list = new ChatListViewModel(sink);

        var initial = Page(
            Group("Pinned", pinned),
            new RemoteChatGroup { Label = "Needs you", Status = ChatFilterStatus.NeedsYou, Chats = [waiting] },
            new RemoteChatGroup { Label = "Read", Status = ChatFilterStatus.Read, Chats = [read] });
        initial.HasMore = true;
        initial.TotalCount = 4;

        list.Apply(initial);
        Assert.Equal(new ChatFilterStatus?[] { null, ChatFilterStatus.NeedsYou, ChatFilterStatus.Read },
            list.Groups.Select(g => g.Status));
        Assert.Equal(new ChatListState?[] { null, ChatListState.ReplyNeedsInput, ChatListState.Idle },
            list.Groups.Select(g => g.State));
        Assert.Equal(new ChatFilterStatus?[] { null, ChatFilterStatus.NeedsYou, ChatFilterStatus.Read },
            list.SnapshotLoadedGroups().Select(g => g.Status));

        // Loading the next page preserves status on existing groups and adds new status groups.
        var unread = Updated(Row("Unread", -5), -5, unread: true);
        sink.Next = Page(
            new RemoteChatGroup { Label = "Unread", Status = ChatFilterStatus.Unread, Chats = [unread] },
            new RemoteChatGroup { Label = "Read", Status = ChatFilterStatus.Read, Chats = [olderRead] });
        sink.Next.TotalCount = 5;
        await list.LoadMoreChatsCommand.ExecuteAsync(null);

        Assert.Equal(
            new ChatFilterStatus?[] { null, ChatFilterStatus.NeedsYou, ChatFilterStatus.Read, ChatFilterStatus.Unread },
            list.Groups.Select(g => g.Status));
        Assert.Equal(ChatListState.Unread, list.Groups[3].State);

        // Live push inserts a new Working status section right after NeedsYou (and after Pinned)
        // using the localized status label and carrying Status forward.
        list.ApplyLive(Patch(
            new RemoteChatGroup { Label = "Working (server)", Status = ChatFilterStatus.Working, Chats = [working] }));

        var workingGroup = Assert.Single(list.Groups, g => g.Status == ChatFilterStatus.Working);
        Assert.Equal(ChatListState.Working, workingGroup.State);
        Assert.Equal(2, list.Groups.IndexOf(workingGroup));
        Assert.Equal(Lumi.Mobile.Localization.ChatSessionStrings.FilterStatus(ChatFilterStatus.Working), workingGroup.Label);
        Assert.Contains(workingGroup.Chats, c => c.Id == working.Id);
        Assert.Equal(ChatFilterStatus.Working,
            Assert.Single(list.SnapshotLoadedGroups(), g => g.Status == ChatFilterStatus.Working).Status);
    }

    private static List<ChatListItemViewModel> Rows(ChatListViewModel list) =>
        list.Groups.SelectMany(group => group.Chats).ToList();

    private static RemoteChat Row(string title, int minutes, Guid? projectId = null) => new()
    {
        Id = Guid.NewGuid(),
        Title = title,
        ProjectId = projectId,
        UpdatedAt = Now.AddMinutes(minutes)
    };

    private static RemoteChat Updated(
        RemoteChat row,
        int minutes,
        bool running = false,
        bool unread = false,
        bool pinned = false,
        string? preview = null) => new()
    {
        Id = row.Id,
        Title = row.Title,
        ProjectId = row.ProjectId,
        UpdatedAt = Now.AddMinutes(minutes),
        IsRunning = running,
        IsSessionActive = running,
        HasUnreadMessages = unread,
        IsPinned = pinned,
        Preview = preview ?? row.Preview
    };

    private static RemoteChatGroup Group(string label, params RemoteChat[] rows) =>
        new() { Label = label, Chats = [.. rows] };

    private static RemoteChatPage Page(params RemoteChatGroup[] groups) => new()
    {
        TotalCount = groups.Sum(group => group.Chats.Count),
        Groups = [.. groups]
    };

    private static RemoteChatPage Patch(params RemoteChatGroup[] groups)
    {
        var page = Page(groups);
        page.IsPatch = true;
        return page;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The chat list did not reach the expected state.");
            await Task.Delay(5);
        }
    }

    private sealed class PageSink : IRemoteCommandSink, IRemoteChatPageSink
    {
        private int _requests;

        public RemoteChatPage? Next { get; set; }
        public bool Fail { get; set; }
        public Func<int, int, RemoteChatFilter, RemoteChatPage>? Filtered { get; init; }

        public int Requests => Volatile.Read(ref _requests);
        public int LastOffset { get; private set; }

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true });

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true });

        public Task<RemoteChatPage?> GetChatPageAsync(
            int offset, int limit, string? query, Guid? projectId, RemoteChatFilter filter, CancellationToken cancellationToken)
        {
            if (Filtered is not null)
                Next = Filtered(offset, limit, filter);
            return GetChatPageAsync(offset, limit, query, projectId, cancellationToken);
        }

        public Task<RemoteChatPage?> GetChatPageAsync(
            int offset,
            int limit,
            string? query,
            Guid? projectId,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            LastOffset = offset;
            if (Fail)
                return Task.FromResult<RemoteChatPage?>(null);
            var page = Next ?? new RemoteChatPage();
            page.Offset = offset;
            page.Query = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
            page.ProjectId = projectId;
            return Task.FromResult<RemoteChatPage?>(page);
        }
    }
}
