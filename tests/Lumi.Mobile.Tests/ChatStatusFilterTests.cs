using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>
/// Status filter pills, persisted group-by-status, opened-chat retention, and server query
/// round-trips in the mobile/PWA chat list and shell.
/// </summary>
public sealed class ChatStatusFilterTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    [Fact]
    public async Task StatusFilterPills_MonoSelect_Switch_AndRetapToClear_RequestingServerWithExactParams()
    {
        var sink = new RecordingPageSink();
        var needsYou = Chat("Needs answer", -1, awaitingInput: true);
        var paused = Chat("Paused run", -2, paused: true);
        var unread = Chat("Unread note", -3, unread: true);
        var read = Chat("Done chat", -4);
        var counts = new RemoteChatStatusCounts(NeedsYou: 1, Working: 1, Unread: 1, Read: 1);

        using var list = new ChatListViewModel(sink);
        list.Apply(Page(counts, Group("Today", needsYou, paused, unread, read)));

        Assert.True(list.IsStatusAllSelected);
        Assert.False(list.HasStatusFilter);
        Assert.Equal(1, list.NeedsYouCount);
        Assert.Equal(1, list.WorkingCount);
        Assert.Equal(1, list.UnreadCount);
        Assert.Equal(1, list.ReadCount);

        // Tap working -> mono-selects working and fetches status=working.
        sink.NextPage = Page(counts, Group("Today", paused), status: RemoteChatStatusFilters.Working);
        list.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Working);
        await WaitUntilAsync(() => sink.Calls.Count == 1);

        Assert.Equal(RemoteChatStatusFilters.Working, list.SelectedStatusFilter);
        Assert.True(list.IsStatusWorkingSelected);
        Assert.False(list.IsStatusAllSelected);
        Assert.Equal(RemoteChatStatusFilters.Working, sink.Calls[0].Status);
        Assert.Equal(RemoteChatGroupBy.Date, sink.Calls[0].GroupBy);
        Assert.Equal(["Paused run"], Titles(list));
        Assert.True(Rows(list)[0].IsPaused);

        // Tap unread -> switches directly from working to unread.
        sink.NextPage = Page(counts, Group("Today", unread), status: RemoteChatStatusFilters.Unread);
        list.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Unread);
        await WaitUntilAsync(() => sink.Calls.Count == 2);

        Assert.Equal(RemoteChatStatusFilters.Unread, list.SelectedStatusFilter);
        Assert.True(list.IsStatusUnreadSelected);
        Assert.False(list.IsStatusWorkingSelected);
        Assert.Equal(RemoteChatStatusFilters.Unread, sink.Calls[1].Status);
        Assert.Equal(["Unread note"], Titles(list));

        // Re-tap unread -> clears back to All (null).
        sink.NextPage = Page(counts, Group("Today", needsYou, paused, unread, read));
        list.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Unread);
        await WaitUntilAsync(() => sink.Calls.Count == 3);

        Assert.Null(list.SelectedStatusFilter);
        Assert.True(list.IsStatusAllSelected);
        Assert.Null(sink.Calls[2].Status);
        Assert.Equal(4, Rows(list).Count);
    }

    [Fact]
    public async Task ToggleGroupByStatus_RequestsServerStatusGrouping_AndNotifiesPersistenceHook()
    {
        var sink = new RecordingPageSink();
        var needsYou = Chat("Needs answer", -1, awaitingInput: true);
        var read = Chat("Done chat", -2);
        var counts = new RemoteChatStatusCounts(NeedsYou: 1, Working: 0, Unread: 0, Read: 1);

        var persistedValues = new List<bool>();
        using var list = new ChatListViewModel(sink);
        list.GroupByStatusChanged += grouped => persistedValues.Add(grouped);
        list.Apply(Page(counts, Group("Today", needsYou, read)));

        sink.NextPage = Page(
            counts,
            [
                Group("Needs you", RemoteChatStatusFilters.NeedsYou, needsYou),
                Group("Read", RemoteChatStatusFilters.Read, read)
            ],
            groupBy: RemoteChatGroupBy.Status);

        list.ToggleGroupByStatusCommand.Execute(null);
        await WaitUntilAsync(() => sink.Calls.Count == 1);

        Assert.True(list.IsGroupedByStatus);
        Assert.Equal([true], persistedValues);
        Assert.Equal(RemoteChatGroupBy.Status, sink.Calls[0].GroupBy);
        Assert.Equal(
            [RemoteChatStatusFilters.NeedsYou, RemoteChatStatusFilters.Read],
            list.Groups.Select(g => g.StatusKey ?? "").ToArray());
        Assert.True(list.Groups[0].IsNeedsYouGroup);
        Assert.True(list.Groups[1].IsReadGroup);
    }

    [Fact]
    public async Task OpeningAnUnreadChatWhileFilteredToUnread_RetainsItUntilUserSwitchesFilter()
    {
        var sink = new RecordingPageSink();
        var unreadA = Chat("Unread A", -1, unread: true);
        var unreadB = Chat("Unread B", -2, unread: true);
        var countsBefore = new RemoteChatStatusCounts(NeedsYou: 0, Working: 0, Unread: 2, Read: 0);

        using var list = new ChatListViewModel(sink);
        sink.NextPage = Page(countsBefore, Group("Today", unreadA, unreadB), status: RemoteChatStatusFilters.Unread);
        list.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Unread);
        await WaitUntilAsync(() => Rows(list).Count == 2);

        // User selects Unread A and desktop marks it read via live update.
        list.SelectedChatId = unreadA.Id;
        list.SetUnread(unreadA.Id, false);

        // Unread A stays visible in place so opening it does not yank it out from under the user.
        Assert.Equal(["Unread A", "Unread B"], Titles(list));
        Assert.False(Rows(list)[0].HasUnreadMessages);

        // Switching away to Unread B releases Unread A on the next rebuild / filter change.
        list.SelectedChatId = unreadB.Id;
        Assert.Equal(["Unread B"], Titles(list));
    }

    [Fact]
    public void StatusFilteredSubChat_SurfacesFlatWithParentContext()
    {
        var parent = Chat("Release plan", -60);
        var sub = new RemoteChat
        {
            Id = Guid.NewGuid(),
            Title = "Approve rollout",
            ParentChatId = parent.Id,
            ParentChatTitle = parent.Title,
            UpdatedAt = Now.AddMinutes(-1),
            IsAwaitingInput = true
        };
        var counts = new RemoteChatStatusCounts(NeedsYou: 1, Working: 0, Unread: 0, Read: 1);

        using var list = new ChatListViewModel(new NoOpSink());
        list.Apply(Page(counts, Group("Today", parent, sub)));

        // Unfiltered: nested under parent, no flat parent subtitle.
        Assert.True(Rows(list)[1].IsNested);
        Assert.False(Rows(list)[1].ShowFlatParentTitle);

        // Filtered to needs_you: sub-chat surfaces flat with its parent's title.
        list.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.NeedsYou);
        var row = Assert.Single(Rows(list));
        Assert.Equal("Approve rollout", row.Title);
        Assert.False(row.IsNested);
        Assert.True(row.ShowFlatParentTitle);
        Assert.Equal("Release plan", row.ParentChatTitle);
    }

    [Fact]
    public async Task PairedShell_PersistsGroupByStatusAcrossReload_AndQueriesDesktopWithStatusParams()
    {
        var settingsDir = Path.Combine(Path.GetTempPath(), "lumi-mobile-status-tests", Guid.NewGuid().ToString("n"));
        await using var desktop = new FakeLumiDesktop();
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.ChatStatusFiltersV1);
        var needsYou = Chat("Needs review", -1, awaitingInput: true);
        var paused = Chat("Paused build", -2, paused: true);
        var unread = Chat("New reply", -3, unread: true);
        var read = Chat("Finished", -4);
        desktop.Snapshot = new RemoteSnapshot
        {
            HostName = "TEST-PC",
            IsConnected = true,
            Chats = Page(
                new RemoteChatStatusCounts(NeedsYou: 1, Working: 1, Unread: 1, Read: 1),
                Group("Today", needsYou, paused, unread, read))
        };
        desktop.Start();

        try
        {
            await using (var shell = CreateShell(settingsDir))
            {
                await PairAsync(shell, desktop);
                Assert.True(shell.Client.SupportsChatStatusFilters);
                await WaitUntilAsync(() => Rows(shell.ChatList).Count == 4);

                // Toggle group by status -> persists to MobileSettingsStore and queries desktop with groupBy=status.
                shell.ChatList.ToggleGroupByStatusCommand.Execute(null);
                await WaitUntilAsync(() =>
                    shell.ChatList.Groups.Select(g => g.StatusKey).SequenceEqual(
                    [
                        RemoteChatStatusFilters.NeedsYou,
                        RemoteChatStatusFilters.Working,
                        RemoteChatStatusFilters.Unread,
                        RemoteChatStatusFilters.Read
                    ]));

                // Filter to working -> FakeLumiDesktop returns only paused chat while preserving counts.
                shell.ChatList.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Working);
                await WaitUntilAsync(() => Titles(shell.ChatList).SequenceEqual(["Paused build"]));
                Assert.Equal(1, shell.ChatList.NeedsYouCount);
                Assert.Equal(1, shell.ChatList.WorkingCount);
                Assert.Equal(1, shell.ChatList.UnreadCount);
                Assert.Equal(1, shell.ChatList.ReadCount);

                lock (desktop.ChatQueries)
                {
                    Assert.Contains(desktop.ChatQueries, q => q.Contains("groupBy=status", StringComparison.Ordinal));
                    Assert.Contains(desktop.ChatQueries, q => q.Contains("status=working", StringComparison.Ordinal));
                }
            }

            // Re-creating the shell against the same MobileSettingsStore restores ChatListGroupByStatus = true.
            await using var reloaded = CreateShell(settingsDir);
            Assert.True(reloaded.ChatList.IsGroupedByStatus);
        }
        finally
        {
            try { Directory.Delete(settingsDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task OlderDesktopWithoutStatusFilterCapability_FallsBackLocallyWithoutWireParams()
    {
        var settingsDir = Path.Combine(Path.GetTempPath(), "lumi-mobile-status-legacy-tests", Guid.NewGuid().ToString("n"));
        await using var desktop = new FakeLumiDesktop();
        // Deliberately omit RemoteProtocol.Capabilities.ChatStatusFiltersV1.
        var needsYou = Chat("Needs review", -1, awaitingInput: true);
        var paused = Chat("Paused build", -2, paused: true);
        var read = Chat("Finished", -3);
        desktop.Snapshot = new RemoteSnapshot
        {
            HostName = "OLD-PC",
            IsConnected = true,
            Chats = new RemoteChatPage
            {
                TotalCount = 3,
                Groups = [Group("Today", needsYou, paused, read)]
            }
        };
        desktop.Start();

        try
        {
            await using var shell = CreateShell(settingsDir);
            await PairAsync(shell, desktop);
            Assert.False(shell.Client.SupportsChatStatusFilters);
            await WaitUntilAsync(() => Rows(shell.ChatList).Count == 3);

            // Local status grouping & filtering work without sending unsupported query params.
            shell.ChatList.ToggleGroupByStatusCommand.Execute(null);
            Assert.Equal(
                [RemoteChatStatusFilters.NeedsYou, RemoteChatStatusFilters.Working, RemoteChatStatusFilters.Read],
                shell.ChatList.Groups.Select(g => g.StatusKey ?? "").ToArray());

            shell.ChatList.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Working);
            Assert.Equal(["Paused build"], Titles(shell.ChatList));
            Assert.Equal(1, shell.ChatList.NeedsYouCount);
            Assert.Equal(1, shell.ChatList.WorkingCount);
            Assert.Equal(1, shell.ChatList.ReadCount);

            lock (desktop.ChatQueries)
            {
                Assert.DoesNotContain(desktop.ChatQueries, q => q.Contains("status=", StringComparison.Ordinal));
                Assert.DoesNotContain(desktop.ChatQueries, q => q.Contains("groupBy=", StringComparison.Ordinal));
            }
        }
        finally
        {
            try { Directory.Delete(settingsDir, recursive: true); } catch { }
        }

        // Direct check: when server does not support status filters, LoadMoreChatsAsync accepts unfiltered pages.
        var legacySink = new RecordingPageSink { SupportsServerStatusFilters = false };
        var first = Chat("Paused 1", -1, paused: true);
        var second = Chat("Paused 2", -2, paused: true);
        using var list = new ChatListViewModel(legacySink);
        list.Apply(new RemoteChatPage
        {
            TotalCount = 2,
            HasMore = true,
            Groups = [Group("Today", first)]
        });
        list.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Working);
        Assert.Empty(legacySink.Calls);

        legacySink.NextPage = new RemoteChatPage
        {
            Offset = 1,
            TotalCount = 2,
            HasMore = false,
            Groups = [Group("Today", second)]
        };
        await list.LoadMoreChatsCommand.ExecuteAsync(null);
        Assert.Single(legacySink.Calls);
        Assert.Equal(["Paused 1", "Paused 2"], Titles(list));
    }

    [Fact]
    public async Task PrepareForSearch_DeepClonesUnfilteredSource_AndReloadsWhenDrawerIsServerFiltered()
    {
        var drawerSink = new RecordingPageSink();
        var searchSink = new RecordingPageSink();
        var unread = Chat("Unread chat", -1, unread: true);
        var read = Chat("Read chat", -2);
        var counts = new RemoteChatStatusCounts(NeedsYou: 0, Working: 0, Unread: 1, Read: 1);

        using var drawer = new ChatListViewModel(drawerSink);
        using var search = new ChatListViewModel(searchSink);
        drawer.Apply(Page(counts, Group("Today", unread, read)));

        // Unfiltered drawer: search clones loaded chats so subsequent drawer mutations don't leak into search.
        search.PrepareForSearch(null, drawer);
        Assert.Empty(searchSink.Calls);
        Assert.Equal(["Unread chat", "Read chat"], Titles(search));

        drawer.SetUnread(unread.Id, false);
        Assert.False(Rows(drawer)[0].HasUnreadMessages);
        Assert.True(Rows(search)[0].HasUnreadMessages);

        // Server-filtered drawer: search cannot reuse the filtered slice and triggers a fresh unfiltered reload.
        drawerSink.NextPage = Page(counts, Group("Today", unread), status: RemoteChatStatusFilters.Unread);
        drawer.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Unread);
        await WaitUntilAsync(() => drawerSink.Calls.Count == 1);

        searchSink.NextPage = Page(counts, Group("Today", unread, read));
        search.PrepareForSearch(null, drawer);
        await WaitUntilAsync(() => searchSink.Calls.Count == 1);

        Assert.Null(searchSink.Calls[0].Status);
        Assert.Equal(RemoteChatGroupBy.Date, searchSink.Calls[0].GroupBy);
        Assert.Equal(["Unread chat", "Read chat"], Titles(search));
    }

    [Fact]
    public void ApplyCompanionPage_IgnoresStatusFilteredPages()
    {
        var companion = new RemoteChat
        {
            Id = Guid.NewGuid(),
            Title = "My Lumi",
            IsCompanion = true,
            UpdatedAt = Now.AddMinutes(-1),
            HasUnreadMessages = true
        };
        var read = Chat("Regular chat", -2);
        var counts = new RemoteChatStatusCounts(NeedsYou: 0, Working: 0, Unread: 1, Read: 1);

        using var list = new ChatListViewModel(new NoOpSink(), showCompanionShortcut: true);
        list.Apply(new RemoteChatPage
        {
            TotalCount = 2,
            StatusCounts = counts,
            Groups = [Group("Pinned", companion), Group("Today", read)]
        });
        Assert.NotNull(list.CompanionChat);

        // A status-filtered page omitting the companion chat must not wipe the companion shortcut.
        list.Apply(new RemoteChatPage
        {
            TotalCount = 1,
            Status = RemoteChatStatusFilters.Read,
            GroupBy = RemoteChatGroupBy.Date,
            StatusCounts = counts,
            Groups = [Group("Today", read)]
        });
        Assert.NotNull(list.CompanionChat);
        Assert.Equal(companion.Id, list.CompanionChat!.Id);
    }

    [Fact]
    public async Task MergeLive_UnloadedCountDeltaAndStreamResetReloadServerWithoutYankingRetainedChat()
    {
        var sink = new RecordingPageSink();
        var unreadA = Chat("Unread A", -1, unread: true);
        var unreadB = Chat("Unread B", -2, unread: true);
        var countsInitial = new RemoteChatStatusCounts(NeedsYou: 0, Working: 0, Unread: 1, Read: 1);

        using var list = new ChatListViewModel(sink);
        sink.NextPage = Page(countsInitial, Group("Today", unreadA), status: RemoteChatStatusFilters.Unread);
        list.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Unread);
        await WaitUntilAsync(() => sink.Calls.Count == 1);

        // User opens unreadA and reads it -> retained while active.
        list.SelectedChatId = unreadA.Id;
        list.SetUnread(unreadA.Id, false);
        Assert.Equal(["Unread A"], Titles(list));

        // Live event reports an unloaded chat became unread (Unread count rises to 1 while loaded matching count is 0) -> triggers reload.
        var countsDelta = new RemoteChatStatusCounts(NeedsYou: 0, Working: 0, Unread: 1, Read: 1);
        sink.NextPage = Page(countsDelta, Group("Today", unreadB), status: RemoteChatStatusFilters.Unread);
        list.ApplyLive(new RemoteChatPage
        {
            TotalCount = 2,
            StatusCounts = countsDelta,
            Groups = [Group("Today", Chat("Unrelated", -10))]
        });
        await WaitUntilAsync(() => sink.Calls.Count == 2);
        // Retained unreadA stays alongside freshly loaded unreadB until user switches selection.
        Assert.Contains("Unread A", Titles(list));
        Assert.Contains("Unread B", Titles(list));

        // Stream reconnect / reset forces a server reload even while filtered.
        sink.NextPage = Page(countsDelta, Group("Today", unreadB), status: RemoteChatStatusFilters.Unread);
        list.ApplyLive(
            new RemoteChatPage
            {
                TotalCount = 2,
                StatusCounts = countsDelta,
                Groups = [Group("Today", unreadB)]
            },
            replace: true,
            isStreamReset: true);
        await WaitUntilAsync(() => sink.Calls.Count == 3);
        Assert.Equal(RemoteChatStatusFilters.Unread, sink.Calls[2].Status);
    }

    [Fact]
    public async Task PromoteChat_UnderServerStatusFilterOrGrouping_UpdatesInPlaceWithoutCreatingTodayGroup()
    {
        var sink = new RecordingPageSink();
        var paused = Chat("Paused build", -2, paused: true);
        var counts = new RemoteChatStatusCounts(NeedsYou: 0, Working: 1, Unread: 0, Read: 0);

        using var list = new ChatListViewModel(sink);
        sink.NextPage = Page(
            counts,
            [Group("Working", RemoteChatStatusFilters.Working, paused)],
            status: null,
            groupBy: RemoteChatGroupBy.Status);
        list.ToggleGroupByStatusCommand.Execute(null);
        await WaitUntilAsync(() => sink.Calls.Count == 1);

        sink.NextPage = Page(
            counts,
            [Group("Working", RemoteChatStatusFilters.Working, paused)],
            status: RemoteChatStatusFilters.Working,
            groupBy: RemoteChatGroupBy.Status);
        list.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Working);
        await WaitUntilAsync(() => sink.Calls.Count == 2 && Rows(list).Count == 1);

        // Promoting an updated version of paused keeps it in the Working status group without creating "Today".
        var updatedPaused = Chat("Paused build", 0, paused: true);
        updatedPaused.Id = paused.Id;
        updatedPaused.Preview = "Resumed step";
        list.PromoteChat(updatedPaused);

        Assert.Single(list.Groups);
        Assert.Equal(RemoteChatStatusFilters.Working, list.Groups[0].StatusKey);
        Assert.Equal("Resumed step", Rows(list)[0].Preview);
        Assert.Equal(2, sink.Calls.Count);
    }

    [Fact]
    public void IsEmpty_ReflectsCompanionOnlyStatusMatch_AndPillAccessibilityNamesIncludeCounts()
    {
        var companion = new RemoteChat
        {
            Id = Guid.NewGuid(),
            Title = "My Lumi",
            IsCompanion = true,
            UpdatedAt = Now.AddMinutes(-1),
            HasUnreadMessages = true
        };
        var read = Chat("Regular read", -2);
        var counts = new RemoteChatStatusCounts(NeedsYou: 0, Working: 0, Unread: 1, Read: 1);

        using var list = new ChatListViewModel(new NoOpSink(), showCompanionShortcut: true);
        list.Apply(new RemoteChatPage
        {
            TotalCount = 2,
            StatusCounts = counts,
            Groups = [Group("Pinned", companion), Group("Today", read)]
        });

        Assert.Contains("1", list.UnreadPillAccessibilityName);
        Assert.Contains("1", list.ReadPillAccessibilityName);
        Assert.Contains("0", list.NeedsYouPillAccessibilityName);
        Assert.Contains("0", list.WorkingPillAccessibilityName);

        // Filtering to unread matches ONLY the companion chat -> ShowCompanionChat is true, so IsEmpty is false.
        list.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Unread);
        Assert.True(list.ShowCompanionChat);
        Assert.Empty(list.Groups);
        Assert.False(list.IsEmpty);
        Assert.False(list.ShowEmptyState);

        // Filtering to needs_you matches neither companion nor regular chats -> IsEmpty is true.
        list.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.NeedsYou);
        Assert.False(list.ShowCompanionChat);
        Assert.Empty(list.Groups);
        Assert.True(list.IsEmpty);
        Assert.True(list.ShowEmptyState);
    }

    [Fact]
    public async Task TogglingGroupByStatus_ClearsRetention_AndDateGroupedPageNeverUsesStaleStatusBucket()
    {
        var sink = new RecordingPageSink();
        var unreadA = Chat("Unread A", -1, unread: true);
        var unreadB = Chat("Unread B", -2, unread: true);
        var counts = new RemoteChatStatusCounts(0, 0, 2, 0);

        using var list = new ChatListViewModel(sink);
        list.InitializeGroupByStatus(true);
        list.Apply(Page(counts, Group("Unread", RemoteChatStatusFilters.Unread, unreadA, unreadB),
            status: RemoteChatStatusFilters.Unread,
            groupBy: RemoteChatGroupBy.Status));

        // Select filter and open unreadA so it becomes retained.
        sink.NextPage = Page(counts, Group("Unread", RemoteChatStatusFilters.Unread, unreadA, unreadB),
            status: RemoteChatStatusFilters.Unread,
            groupBy: RemoteChatGroupBy.Status);
        list.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Unread);
        await WaitUntilAsync(() => sink.Calls.Count == 1);
        list.SelectedChatId = unreadA.Id;

        // If a date-grouped reset page arrives while unreadA is retained from a status-keyed group,
        // the re-inserted row must land in a date group (no StatusKey), never a stale status bucket.
        var dateResetWithoutA = new RemoteChatPage
        {
            TotalCount = 1,
            Status = RemoteChatStatusFilters.Unread,
            GroupBy = RemoteChatGroupBy.Date,
            TodayGroupLabel = "Today",
            StatusCounts = new RemoteChatStatusCounts(0, 0, 1, 1),
            Groups = [Group("Today", unreadB)]
        };
        list.Apply(dateResetWithoutA, reset: true);
        Assert.Single(list.Groups);
        Assert.Null(list.Groups[0].StatusKey);
        Assert.Equal("Today", list.Groups[0].Label);
        Assert.Equal([unreadA.Id, unreadB.Id], Rows(list).Select(r => r.Id).ToArray());

        // Toggling Group by status explicitly clears retention and reloads cleanly.
        sink.NextPage = dateResetWithoutA;
        list.ToggleGroupByStatusCommand.Execute(null);
        await WaitUntilAsync(() => sink.Calls.Count == 2);
        Assert.Equal([unreadB.Id], Rows(list).Select(r => r.Id).ToArray());
    }

    [Fact]
    public void StatusGroupedPageWithoutCompanionOnFirstPage_PreservesCompanionShortcut()
    {
        var companion = new RemoteChat
        {
            Id = Guid.NewGuid(),
            Title = "My Lumi",
            IsCompanion = true,
            UpdatedAt = Now.AddHours(-5)
        };
        var urgent = Chat("Urgent", -1, awaitingInput: true);

        using var list = new ChatListViewModel(new NoOpSink(), showCompanionShortcut: true);
        list.Apply(new RemoteChatPage
        {
            TotalCount = 2,
            GroupBy = RemoteChatGroupBy.Date,
            StatusCounts = new RemoteChatStatusCounts(1, 0, 0, 1),
            Groups = [Group("Pinned", companion), Group("Today", urgent)]
        });
        Assert.NotNull(list.CompanionChat);

        // Status-grouped page 0 may omit a Read companion chat beyond the page limit: must NOT wipe CompanionChat.
        list.Apply(new RemoteChatPage
        {
            Offset = 0,
            TotalCount = 2,
            HasMore = true,
            GroupBy = RemoteChatGroupBy.Status,
            StatusCounts = new RemoteChatStatusCounts(1, 0, 0, 1),
            Groups = [Group("Action required", RemoteChatStatusFilters.NeedsYou, urgent)]
        });
        Assert.NotNull(list.CompanionChat);
        Assert.Equal(companion.Id, list.CompanionChat.Id);

        // Explicit removal still clears CompanionChat even on a status-grouped page.
        list.Apply(new RemoteChatPage
        {
            Offset = 0,
            TotalCount = 1,
            GroupBy = RemoteChatGroupBy.Status,
            RemovedChatIds = [companion.Id],
            StatusCounts = new RemoteChatStatusCounts(1, 0, 0, 0),
            Groups = [Group("Action required", RemoteChatStatusFilters.NeedsYou, urgent)]
        });
        Assert.Null(list.CompanionChat);
    }

    [Fact]
    public async Task LoadMoreChats_UsesServerPageOffsetWhenRetainedChatIsPreservedLocally()
    {
        var sink = new RecordingPageSink();
        var opened = Chat("Opened unread", -1, unread: true);
        var serverItem1 = Chat("Unread 1", -2, unread: true);
        var serverItem2 = Chat("Unread 2", -3, unread: true);

        using var list = new ChatListViewModel(sink);
        sink.NextPage = new RemoteChatPage
        {
            Offset = 0,
            TotalCount = 2,
            HasMore = true,
            Status = RemoteChatStatusFilters.Unread,
            GroupBy = RemoteChatGroupBy.Date,
            StatusCounts = new RemoteChatStatusCounts(0, 0, 3, 0),
            Groups = [Group("Today", opened, serverItem1)]
        };

        list.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Unread);
        await WaitUntilAsync(() => sink.Calls.Count == 1);
        list.SelectedChatId = opened.Id;

        // Server reloads Unread without `opened` (now read), returning 1 item with HasMore=true.
        // Client preserves `opened` locally -> 2 rows visible, but only 1 server item loaded!
        list.Apply(new RemoteChatPage
        {
            Offset = 0,
            TotalCount = 2,
            HasMore = true,
            Status = RemoteChatStatusFilters.Unread,
            GroupBy = RemoteChatGroupBy.Date,
            StatusCounts = new RemoteChatStatusCounts(0, 0, 2, 1),
            Groups = [Group("Today", serverItem1)]
        }, reset: true);

        Assert.Equal(2, Rows(list).Count);
        Assert.True(list.HasMoreChats);

        // LoadMoreChatsAsync must request offset = 1 (not 2) so serverItem2 isn't skipped.
        sink.NextPage = new RemoteChatPage
        {
            Offset = 1,
            TotalCount = 2,
            HasMore = false,
            Status = RemoteChatStatusFilters.Unread,
            GroupBy = RemoteChatGroupBy.Date,
            StatusCounts = new RemoteChatStatusCounts(0, 0, 2, 1),
            Groups = [Group("Today", serverItem2)]
        };

        await list.LoadMoreChatsCommand.ExecuteAsync(null);
        Assert.Equal(2, sink.Calls.Count);
        Assert.Equal(1, sink.Calls[1].Offset);
        Assert.Equal([opened.Id, serverItem1.Id, serverItem2.Id], Rows(list).Select(r => r.Id).ToArray());
        Assert.False(list.HasMoreChats);
    }

    [Fact]
    public async Task StatusGroupedLivePatch_ReloadsWhenOffPageStatusCountsChange()
    {
        var sink = new RecordingPageSink();
        var urgent = Chat("Urgent", -1, awaitingInput: true);
        var read = Chat("Read", -2);

        using var list = new ChatListViewModel(sink);
        list.InitializeGroupByStatus(true);
        list.Apply(new RemoteChatPage
        {
            Offset = 0,
            TotalCount = 10,
            HasMore = true,
            GroupBy = RemoteChatGroupBy.Status,
            StatusCounts = new RemoteChatStatusCounts(NeedsYou: 1, Working: 0, Unread: 0, Read: 9),
            Groups = [Group("Action required", RemoteChatStatusFilters.NeedsYou, urgent)]
        });

        // An off-page chat becomes unread: the patch only contains updated counts (and an unchanged row).
        sink.NextPage = new RemoteChatPage
        {
            Offset = 0,
            TotalCount = 10,
            HasMore = true,
            GroupBy = RemoteChatGroupBy.Status,
            StatusCounts = new RemoteChatStatusCounts(NeedsYou: 1, Working: 0, Unread: 1, Read: 8),
            Groups = [Group("Action required", RemoteChatStatusFilters.NeedsYou, urgent), Group("Unread", RemoteChatStatusFilters.Unread, read)]
        };

        list.ApplyLive(new RemoteChatPage
        {
            IsPatch = true,
            TotalCount = 10,
            HasMore = true,
            StatusCounts = new RemoteChatStatusCounts(NeedsYou: 1, Working: 0, Unread: 1, Read: 8),
            Groups = []
        });

        await WaitUntilAsync(() => sink.Calls.Count == 1);
        Assert.Equal(RemoteChatGroupBy.Status, sink.Calls[0].GroupBy);
        Assert.Null(sink.Calls[0].Status);
        Assert.Equal(1, list.UnreadCount);
    }

    [Fact]
    public void ResetHostState_ClearsActiveStatusFilterAndCounts_WhilePreservingGroupByStatusPreference()
    {
        var sink = new RecordingPageSink();
        var unread = Chat("Unread", -1, unread: true);
        using var list = new ChatListViewModel(sink);
        list.InitializeGroupByStatus(true);
        list.Apply(Page(new RemoteChatStatusCounts(1, 2, 3, 4), Group("Today", unread)));
        list.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Unread);
        list.SelectedChatId = unread.Id;

        list.ResetHostState();

        Assert.Null(list.SelectedStatusFilter);
        Assert.Equal(Guid.Empty, list.SelectedChatId);
        Assert.Equal(0, list.NeedsYouCount);
        Assert.Equal(0, list.WorkingCount);
        Assert.Equal(0, list.UnreadCount);
        Assert.Equal(0, list.ReadCount);
        Assert.Empty(list.Groups);
        Assert.True(list.IsGroupedByStatus);
    }

    private static MobileShellViewModel CreateShell(string settingsDir) => new(
        new LumiRemoteClient("device-status-1", "Test Phone"),
        new LumiDiscoveryClient(),
        new MobileSettingsStore(settingsDir),
        action => action());

    private static async Task PairAsync(MobileShellViewModel shell, FakeLumiDesktop desktop)
    {
        shell.Connect.ManualAddress = desktop.BaseUrl;
        await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
        shell.Connect.PairingCode = "123456";
        await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);
        Assert.True(shell.IsPaired);
    }

    private static RemoteChat Chat(
        string title,
        int minutesOffset,
        bool awaitingInput = false,
        bool running = false,
        bool paused = false,
        bool sessionActive = false,
        bool unread = false) => new()
    {
        Id = Guid.NewGuid(),
        Title = title,
        UpdatedAt = Now.AddMinutes(minutesOffset),
        IsAwaitingInput = awaitingInput,
        IsRunning = running,
        IsPaused = paused,
        IsSessionActive = sessionActive || running,
        HasUnreadMessages = unread
    };

    private static RemoteChatGroup Group(string label, params RemoteChat[] chats) => new()
    {
        Label = label,
        Chats = [.. chats]
    };

    private static RemoteChatGroup Group(string label, string statusKey, params RemoteChat[] chats) => new()
    {
        Label = label,
        StatusKey = statusKey,
        Chats = [.. chats]
    };

    private static RemoteChatPage Page(
        RemoteChatStatusCounts counts,
        RemoteChatGroup group,
        string? status = null,
        string? groupBy = null)
        => Page(counts, [group], status, groupBy);

    private static RemoteChatPage Page(
        RemoteChatStatusCounts counts,
        List<RemoteChatGroup> groups,
        string? status = null,
        string? groupBy = null) => new()
    {
        TotalCount = groups.Sum(g => g.Chats.Count),
        Status = status,
        GroupBy = groupBy ?? RemoteChatGroupBy.Date,
        StatusCounts = counts,
        Groups = groups
    };

    private static List<ChatListItemViewModel> Rows(ChatListViewModel list)
        => [.. list.Groups.SelectMany(g => g.Chats)];

    private static List<string> Titles(ChatListViewModel list)
        => [.. Rows(list).Select(r => r.Title)];

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(15);
        Assert.True(condition(), "Timed out waiting for async chat list condition.");
    }

    private sealed class NoOpSink : IRemoteCommandSink
    {
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true });

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true, FileName = fileName, Path = fileName });
    }

    private sealed class RecordingPageSink : IRemoteCommandSink, IRemoteChatPageSink
    {
        public bool SupportsServerStatusFilters { get; set; } = true;
        public List<(int Offset, int Limit, string? Query, Guid? ProjectId, string? Status, string? GroupBy)> Calls { get; } = [];
        public RemoteChatPage NextPage { get; set; } = new();

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true });

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true, FileName = fileName, Path = fileName });

        public Task<RemoteChatPage?> GetChatPageAsync(
            int offset,
            int limit,
            string? query,
            Guid? projectId,
            CancellationToken ct,
            string? status = null,
            string? groupBy = null)
        {
            Calls.Add((offset, limit, query, projectId, status, groupBy));
            return Task.FromResult<RemoteChatPage?>(NextPage);
        }
    }
}
