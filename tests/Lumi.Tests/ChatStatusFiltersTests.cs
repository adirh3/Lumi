using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class ChatStatusFiltersTests
{
    private static AppData CreateData(params Chat[] chats)
    {
        var data = new AppData
        {
            Settings = new UserSettings
            {
                Language = "en",
                IsOnboarded = true,
                ShowAnimations = false,
                AutoSaveChats = false,
                NotificationsEnabled = false,
                EnableMemoryAutoSave = false,
                AutoGenerateTitles = false
            }
        };
        foreach (var chat in chats)
            data.Chats.Add(chat);
        return data;
    }

    private sealed class MainEnv : IDisposable
    {
        public DataStore Store { get; }
        public ChatSurfaceRegistry Registry { get; }
        public ChatSessionStore Sessions { get; }
        public MainViewModel Main { get; }

        public MainEnv(AppData data)
        {
            Store = new DataStore(data);
            Registry = new ChatSurfaceRegistry();
            Sessions = new ChatSessionStore(
                Store,
                TestCopilot.Shared,
                Registry,
                static (surface, chat) =>
                {
                    surface.CurrentChat = chat;
                    surface.RebuildTranscript();
                    return Task.CompletedTask;
                });
            Main = new MainViewModel(
                Store,
                TestCopilot.Shared,
                new UpdateService(),
                startBackgroundJobs: false,
                chatSurfaceRegistry: Registry,
                chatSessionStore: Sessions);
        }

        public void Dispose()
        {
            Main.Dispose();
            Sessions.Dispose();
            Registry.Dispose();
        }
    }

    [Theory]
    [InlineData(true, false, true, true, true, true, true, RemoteChatStatusFilters.NeedsYou)]
    [InlineData(false, true, true, true, true, true, true, RemoteChatStatusFilters.NeedsYou)]
    [InlineData(false, false, true, false, true, true, true, RemoteChatStatusFilters.Working)]
    [InlineData(false, false, false, true, true, true, true, RemoteChatStatusFilters.Working)]
    [InlineData(false, false, false, false, true, true, true, RemoteChatStatusFilters.NeedsYou)]
    [InlineData(false, false, false, false, true, false, true, RemoteChatStatusFilters.Unread)]
    [InlineData(false, false, false, false, false, true, true, RemoteChatStatusFilters.Working)]
    [InlineData(false, false, false, false, false, false, true, RemoteChatStatusFilters.Working)]
    [InlineData(false, false, false, false, false, true, false, RemoteChatStatusFilters.Read)]
    [InlineData(false, false, false, false, false, false, false, RemoteChatStatusFilters.Read)]
    public void Classify_FollowsSharedStatusPrecedence(
        bool awaitingInput,
        bool awaitingApproval,
        bool paused,
        bool running,
        bool unread,
        bool replyAwaitsInput,
        bool sessionActive,
        string expected)
    {
        var actual = RemoteChatStatusFilters.Classify(
            awaitingInput,
            awaitingApproval,
            paused,
            running,
            unread,
            replyAwaitsInput,
            sessionActive);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void NormalizeAndUrgencyRank_HandleCasingWhitespaceAndUnknownValues()
    {
        Assert.Equal(RemoteChatStatusFilters.NeedsYou, RemoteChatStatusFilters.Normalize("  NEEDS_YOU "));
        Assert.Equal(RemoteChatStatusFilters.Working, RemoteChatStatusFilters.Normalize("Working"));
        Assert.Equal(RemoteChatStatusFilters.Unread, RemoteChatStatusFilters.Normalize("unread"));
        Assert.Equal(RemoteChatStatusFilters.Read, RemoteChatStatusFilters.Normalize("READ"));
        Assert.Null(RemoteChatStatusFilters.Normalize(""));
        Assert.Null(RemoteChatStatusFilters.Normalize("unknown"));

        Assert.Equal(RemoteChatGroupBy.Status, RemoteChatGroupBy.Normalize(" STATUS "));
        Assert.Equal(RemoteChatGroupBy.Date, RemoteChatGroupBy.Normalize("date"));
        Assert.Equal(RemoteChatGroupBy.Date, RemoteChatGroupBy.Normalize("anything-else"));

        Assert.True(RemoteChatStatusFilters.UrgencyRank(RemoteChatStatusFilters.NeedsYou)
            < RemoteChatStatusFilters.UrgencyRank(RemoteChatStatusFilters.Working));
        Assert.True(RemoteChatStatusFilters.UrgencyRank(RemoteChatStatusFilters.Working)
            < RemoteChatStatusFilters.UrgencyRank(RemoteChatStatusFilters.Unread));
        Assert.True(RemoteChatStatusFilters.UrgencyRank(RemoteChatStatusFilters.Unread)
            < RemoteChatStatusFilters.UrgencyRank(RemoteChatStatusFilters.Read));

        var counts = new RemoteChatStatusCounts(2, 3, 4, 5);
        Assert.Equal(14, counts.Total);
        Assert.Equal(2, counts.CountFor("needs_you"));
        Assert.Equal(3, counts.CountFor("working"));
        Assert.Equal(4, counts.CountFor("unread"));
        Assert.Equal(5, counts.CountFor("read"));
        Assert.Equal(14, counts.CountFor(null));
    }

    [Fact]
    public async Task RemoteProjector_FiltersByStatus_ComputesScopedCounts_AndGroupsByStatus()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Loc.Load("en");
            var now = DateTimeOffset.UtcNow;
            var projectA = new Project { Name = "Project A" };
            var projectB = new Project { Name = "Project B" };

            var needsYou = new Chat
            {
                Title = "Needs approval",
                ProjectId = projectA.Id,
                UpdatedAt = now.AddMinutes(-1),
                IsAwaitingInput = true
            };
            var running = new Chat
            {
                Title = "Running job",
                ProjectId = projectA.Id,
                UpdatedAt = now.AddMinutes(-2),
                IsRunning = true
            };
            var paused = new Chat
            {
                Title = "Paused chat",
                ProjectId = projectA.Id,
                UpdatedAt = now.AddMinutes(-3),
                IsPaused = true
            };
            var background = new Chat
            {
                Title = "Background work",
                ProjectId = projectA.Id,
                UpdatedAt = now.AddMinutes(-4),
                IsSessionActive = true
            };
            var unread = new Chat
            {
                Title = "Unread reply",
                ProjectId = projectA.Id,
                UpdatedAt = now.AddMinutes(-5),
                HasUnreadMessages = true
            };
            var read = new Chat
            {
                Title = "Already read",
                ProjectId = projectA.Id,
                UpdatedAt = now.AddMinutes(-6)
            };
            var otherProjectUnread = new Chat
            {
                Title = "Other project unread",
                ProjectId = projectB.Id,
                UpdatedAt = now.AddMinutes(-1),
                HasUnreadMessages = true
            };

            var data = CreateData(needsYou, running, paused, background, unread, read, otherProjectUnread);
            data.Projects.AddRange([projectA, projectB]);
            using var env = new MainEnv(data);

            // Filtering to working in Project A returns running + paused + background,
            // while StatusCounts reflects ALL statuses within Project A (not Project B).
            var workingPage = RemoteProjector.BuildChatPage(
                env.Store,
                env.Main,
                offset: 0,
                limit: 50,
                query: null,
                projectId: projectA.Id,
                status: RemoteChatStatusFilters.Working,
                groupBy: RemoteChatGroupBy.Date);

            Assert.Equal(RemoteChatStatusFilters.Working, workingPage.Status);
            Assert.Equal(RemoteChatGroupBy.Date, workingPage.GroupBy);
            Assert.Equal(new RemoteChatStatusCounts(NeedsYou: 1, Working: 3, Unread: 1, Read: 1), workingPage.StatusCounts);
            var workingChats = workingPage.Groups.SelectMany(g => g.Chats).ToList();
            Assert.Equal(3, workingPage.TotalCount);
            Assert.False(workingPage.HasMore);
            Assert.Equal([running.Id, paused.Id, background.Id], workingChats.Select(c => c.Id).ToArray());
            Assert.True(workingChats.Single(c => c.Id == paused.Id).IsPaused);

            // Grouping by status produces buckets in urgency order with StatusKey populated.
            var groupedPage = RemoteProjector.BuildChatPage(
                env.Store,
                env.Main,
                offset: 0,
                limit: 50,
                query: null,
                projectId: projectA.Id,
                status: null,
                groupBy: RemoteChatGroupBy.Status);

            Assert.Equal(RemoteChatGroupBy.Status, groupedPage.GroupBy);
            Assert.Equal(
                [RemoteChatStatusFilters.NeedsYou, RemoteChatStatusFilters.Working, RemoteChatStatusFilters.Unread, RemoteChatStatusFilters.Read],
                groupedPage.Groups.Select(g => g.StatusKey ?? "").ToArray());
            Assert.Equal([needsYou.Id], groupedPage.Groups[0].Chats.Select(c => c.Id).ToArray());
            Assert.Equal([running.Id, paused.Id, background.Id], groupedPage.Groups[1].Chats.Select(c => c.Id).ToArray());
            Assert.Equal([unread.Id], groupedPage.Groups[2].Chats.Select(c => c.Id).ToArray());
            Assert.Equal([read.Id], groupedPage.Groups[3].Chats.Select(c => c.Id).ToArray());
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RemoteProjector_FlattensSubChatsWhenStatusFiltered_AndPromotesFamiliesWhenGroupedByStatus()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Loc.Load("en");
            var now = DateTimeOffset.UtcNow;
            var parent = new Chat
            {
                Title = "Release plan",
                UpdatedAt = now.AddHours(-2)
            };
            var urgentSub = new Chat
            {
                Title = "Approve deploy",
                ParentChatId = parent.Id,
                UpdatedAt = now.AddMinutes(-1),
                IsAwaitingInput = true
            };
            var readOther = new Chat
            {
                Title = "Older read chat",
                UpdatedAt = now.AddMinutes(-5)
            };

            var data = CreateData(parent, urgentSub, readOther);
            using var env = new MainEnv(data);

            // When filtered to needs_you, only the matching sub-chat surfaces (flat, carrying ParentChatTitle).
            var filtered = RemoteProjector.BuildChatPage(
                env.Store, env.Main, 0, 50, null, null,
                status: RemoteChatStatusFilters.NeedsYou,
                groupBy: RemoteChatGroupBy.Date);

            var flatChat = Assert.Single(filtered.Groups.SelectMany(g => g.Chats));
            Assert.Equal(urgentSub.Id, flatChat.Id);
            Assert.Equal("Release plan", flatChat.ParentChatTitle);

            // When grouped by status without a status filter, the whole family is promoted into NeedsYou.
            var grouped = RemoteProjector.BuildChatPage(
                env.Store, env.Main, 0, 50, null, null,
                status: null,
                groupBy: RemoteChatGroupBy.Status);

            Assert.Equal(
                [RemoteChatStatusFilters.NeedsYou, RemoteChatStatusFilters.Read],
                grouped.Groups.Select(g => g.StatusKey ?? "").ToArray());
            Assert.Equal([parent.Id, urgentSub.Id], grouped.Groups[0].Chats.Select(c => c.Id).ToArray());
            Assert.Equal([readOther.Id], grouped.Groups[1].Chats.Select(c => c.Id).ToArray());
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DesktopMainViewModel_MonoSelectsPills_PersistsGroupByStatus_AndRetainsOpenedUnreadChat()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var now = DateTimeOffset.UtcNow;
            var needsYou = new Chat { Title = "Waiting on me", UpdatedAt = now.AddMinutes(-1), IsAwaitingInput = true };
            var paused = new Chat { Title = "Paused task", UpdatedAt = now.AddMinutes(-2), IsPaused = true };
            var unread = new Chat { Title = "Unread reply", UpdatedAt = now.AddMinutes(-3), HasUnreadMessages = true };
            var read = new Chat { Title = "Read chat", UpdatedAt = now.AddMinutes(-4) };

            var data = CreateData(needsYou, paused, unread, read);
            using var env = new MainEnv(data);
            env.Main.RefreshChatList();

            Assert.Equal(1, env.Main.NeedsYouStatusCount);
            Assert.Equal(1, env.Main.WorkingStatusCount);
            Assert.Equal(1, env.Main.UnreadStatusCount);
            Assert.Equal(1, env.Main.ReadStatusCount);
            Assert.False(env.Main.HasActiveStatusFilter);

            // Mono-selection: tap needs_you -> active; tap unread -> switches directly; re-tap unread -> clears to All.
            env.Main.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.NeedsYou);
            Assert.Equal(RemoteChatStatusFilters.NeedsYou, env.Main.SelectedStatusFilter);
            Assert.True(env.Main.IsNeedsYouFilterActive);
            Assert.Equal([needsYou.Id], env.Main.ChatGroups.SelectMany(g => g.Chats).Select(c => c.Id).ToArray());

            env.Main.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Unread);
            Assert.Equal(RemoteChatStatusFilters.Unread, env.Main.SelectedStatusFilter);
            Assert.True(env.Main.IsUnreadFilterActive);
            Assert.False(env.Main.IsNeedsYouFilterActive);
            Assert.Equal([unread.Id], env.Main.ChatGroups.SelectMany(g => g.Chats).Select(c => c.Id).ToArray());

            // Opening the unread chat marks it read, but retains it in the unread-filtered list while active.
            await env.Main.OpenChatCommand.ExecuteAsync(unread);
            Assert.False(unread.HasUnreadMessages);
            Assert.Equal(0, env.Main.UnreadStatusCount);
            Assert.Equal(2, env.Main.ReadStatusCount);
            Assert.Equal([unread.Id], env.Main.ChatGroups.SelectMany(g => g.Chats).Select(c => c.Id).ToArray());
            Assert.True(env.Main.ShowUnreadFilterPill); // stays visible while selected even at count 0
            Assert.False(env.Main.ShowEmptyStatusFilterState);

            // Re-tapping unread returns to All (null) and drops retention.
            env.Main.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Unread);
            Assert.Null(env.Main.SelectedStatusFilter);
            Assert.False(env.Main.HasActiveStatusFilter);
            Assert.Equal(4, env.Main.ChatGroups.SelectMany(g => g.Chats).Count());

            // Group by status persists to UserSettings and groups chats in urgency order.
            env.Main.ToggleGroupByStatusCommand.Execute(null);
            Assert.True(env.Main.IsGroupedByStatus);
            Assert.True(env.Store.Data.Settings.ChatListGroupByStatus);
            Assert.Equal(
                [RemoteChatStatusFilters.NeedsYou, RemoteChatStatusFilters.Working, RemoteChatStatusFilters.Read],
                env.Main.ChatGroups.Select(g => g.StatusKey ?? "").ToArray());

            // A fresh MainViewModel restores the persisted ChatListGroupByStatus preference.
            using var reloaded = new MainEnv(env.Store.Data);
            Assert.True(reloaded.Main.IsGroupedByStatus);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DesktopMainViewModel_ShowAllUnreadChats_ClearsProjectFilterAndActivatesUnread()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Loc.Load("en");
            var project = new Project { Name = "Project X" };
            var unreadOutside = new Chat { Title = "Outside unread", HasUnreadMessages = true };
            var readInside = new Chat { Title = "Inside read", ProjectId = project.Id };
            var data = CreateData(unreadOutside, readInside);
            data.Projects.Add(project);

            using var env = new MainEnv(data);
            env.Main.SelectedProjectFilter = project.Id;
            env.Main.IsUnreadPanelOpen = true;

            env.Main.ShowAllUnreadChatsCommand.Execute(null);

            Assert.False(env.Main.IsUnreadPanelOpen);
            Assert.Null(env.Main.SelectedProjectFilter);
            Assert.Equal(RemoteChatStatusFilters.Unread, env.Main.SelectedStatusFilter);
            Assert.Equal([unreadOutside.Id], env.Main.ChatGroups.SelectMany(g => g.Chats).Select(c => c.Id).ToArray());
        }, CancellationToken.None);
    }

    [Fact]
    public void RemoteProtocol_ServerCapabilitiesIncludeChatStatusFiltersV1()
    {
        Assert.Contains(RemoteProtocol.Capabilities.ChatStatusFiltersV1, RemoteProtocol.Capabilities.Server);
    }

    [Fact]
    public void Chat_PromotingSubChatToTopLevel_ClearsNestedSubChatOverride()
    {
        var parentId = Guid.NewGuid();
        var sub = new Chat { Title = "Sub", ParentChatId = parentId };
        Assert.True(sub.IsNestedSubChat);

        // Status filtering flattens sub-chats via IsNestedSubChat = false.
        sub.IsNestedSubChat = false;
        Assert.False(sub.IsNestedSubChat);

        // Promoting to top-level clears the override cleanly so a future re-parenting nests normally.
        sub.ParentChatId = null;
        Assert.False(sub.IsNestedSubChat);

        sub.ParentChatId = parentId;
        Assert.True(sub.IsNestedSubChat);
    }

    [Fact]
    public async Task DesktopMainViewModel_ShowEmptyStatusFilterState_AndTooltipsIncludeLiveCounts()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Loc.Load("en");
            var read = new Chat { Title = "Read chat" };
            var unread = new Chat { Title = "Unread chat", HasUnreadMessages = true };
            var data = CreateData(read, unread);
            using var env = new MainEnv(data);
            env.Main.RefreshChatList();

            Assert.Contains("(0)", env.Main.NeedsYouFilterTooltip);
            Assert.Contains("(0)", env.Main.WorkingFilterTooltip);
            Assert.Contains("(1)", env.Main.UnreadFilterTooltip);
            Assert.Contains("(1)", env.Main.ReadFilterTooltip);
            Assert.False(env.Main.ShowEmptyStatusFilterState);

            // Filtering to a status with 0 matching chats shows the empty status filter state.
            env.Main.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.NeedsYou);
            Assert.Empty(env.Main.ChatGroups);
            Assert.True(env.Main.ShowEmptyStatusFilterState);
            Assert.True(env.Main.ShowNeedsYouFilterPill);

            // Switching to Unread matches 1 chat -> empty state disappears.
            env.Main.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Unread);
            Assert.Single(env.Main.ChatGroups);
            Assert.False(env.Main.ShowEmptyStatusFilterState);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DesktopMainViewModel_CompanionChatIsNotRetainedIntoRegularChatGroups_AndRespectsProjectFilterForEmptyState()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var project = new Project { Name = "Project A" };
            var companion = new Chat { Title = "My Lumi", IsCompanion = true, HasUnreadMessages = true };
            var readInProject = new Chat { Title = "Project chat", ProjectId = project.Id };
            var readOutside = new Chat { Title = "General read" };
            var data = CreateData(companion, readInProject, readOutside);
            data.Projects.Add(project);
            data.Settings.MyLumi = new MyLumiSettings { Enabled = true, ChatId = companion.Id };

            using var env = new MainEnv(data);
            env.Main.RefreshChatList();

            // Filter to Unread with All Projects: companion matches, regular ChatGroups is empty -> NOT empty state.
            env.Main.ToggleStatusFilterCommand.Execute(RemoteChatStatusFilters.Unread);
            Assert.True(env.Main.ShowMyLumiRow);
            Assert.Empty(env.Main.ChatGroups);
            Assert.False(env.Main.ShowEmptyStatusFilterState);

            // Opening companion marks it read; it stays visible in the My Lumi row while active,
            // and must NEVER be injected into regular ChatGroups.
            await env.Main.OpenChatCommand.ExecuteAsync(companion);
            Assert.False(companion.HasUnreadMessages);
            Assert.Empty(env.Main.ChatGroups);
            Assert.True(env.Main.ShowMyLumiRow);
            Assert.False(env.Main.ShowEmptyStatusFilterState);

            // Opening another chat releases companion retention so My Lumi hides under Unread.
            await env.Main.OpenChatCommand.ExecuteAsync(readOutside);
            Assert.False(env.Main.ShowMyLumiRow);

            // With companion unread again, scoping to Project A hides My Lumi row so empty state shows for Project A.
            companion.HasUnreadMessages = true;
            env.Main.SelectedProjectFilter = project.Id;
            Assert.False(env.Main.ShowMyLumiRow);
            Assert.Empty(env.Main.ChatGroups);
            Assert.True(env.Main.ShowEmptyStatusFilterState);
        }, CancellationToken.None);
    }
}
