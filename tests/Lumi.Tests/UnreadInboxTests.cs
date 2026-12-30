using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.UI;
using Lumi.ViewModels;
using Lumi.Views;
using Lumi.Views.Controls;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// Coverage for the sidebar unread inbox. Chats run concurrently across projects, so a reply can
/// land in a project the sidebar is filtered away from — the aggregates here are what make that
/// visible, and revealing a chat has to move the project filter or the opened chat stays hidden
/// behind the filter.
/// </summary>
[Collection("Headless UI")]
public sealed class UnreadInboxTests
{
    [Fact]
    public async Task UnreadAggregates_CountAllUnreadChatsRegardlessOfProject()
    {
        await RunAsync(() =>
        {
            var work = new Project { Name = "Work" };
            var home = new Project { Name = "Home" };
            var a = new Chat { Title = "A", ProjectId = work.Id, HasUnreadMessages = true };
            var b = new Chat { Title = "B", ProjectId = home.Id, HasUnreadMessages = true };
            var c = new Chat { Title = "C", ProjectId = home.Id };
            using var vm = CreateViewModel([work, home], a, b, c);

            Assert.True(vm.HasUnreadChats);
            Assert.Equal(2, vm.UnreadChatCount);
            Assert.Equal("2", vm.UnreadBadgeText);
            Assert.Equal(2, vm.UnreadChats.Count);
            Assert.Equal(1, vm.GetProjectUnreadCount(work.Id));
            Assert.Equal(1, vm.GetProjectUnreadCount(home.Id));
        });
    }

    [Fact]
    public async Task MarkingAChatUnreadUpdatesAggregatesWithoutAnExplicitRefresh()
    {
        await RunAsync(() =>
        {
            var chat = new Chat { Title = "Background reply" };
            using var vm = CreateViewModel([], chat);

            Assert.False(vm.HasUnreadChats);

            chat.HasUnreadMessages = true;

            Assert.True(vm.HasUnreadChats);
            Assert.Equal(1, vm.UnreadChatCount);
            Assert.Equal(Loc.Unread_SummaryOne, vm.UnreadSummaryText);
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchingChatsAcknowledgesAnUnseenReplyButKeepsManualMarks(bool? manuallyMarkedFromMobile)
    {
        await RunAsync(async () =>
        {
            var current = new Chat { Title = "Open while away" };
            var next = new Chat { Title = "Next conversation" };
            var unseen = new Chat { Title = "Another unseen reply", HasUnreadMessages = true };
            using var vm = CreateViewModel([], current, next, unseen);
            vm.IsOnboarded = true;
            var window = new MainWindow { DataContext = vm, Width = 1100, Height = 820 };
            window.Show();
            try
            {
                Assert.True(await vm.OpenChatByIdAsync(current.Id));
                await DrainUiThreadAsync();
                window.UpdateLayout();
                var row = Assert.Single(window.GetVisualDescendants().OfType<ListBoxItem>(),
                    item => item.IsEffectivelyVisible && ReferenceEquals(item.DataContext, next));

                // The reply arrived after the chat was already open. A manual mark can also be added
                // on top of an unread reply, without changing the visible unread state at that point.
                current.HasUnreadMessages = true;
                if (manuallyMarkedFromMobile is { } fromMobile)
                    vm.SetChatUnread(current, true, fromMobile);
                var mobileMark = current.MobileUnreadMark;
                Assert.True(current.HasUnreadMessages);

                var point = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                if (vm.OpenChatCommand.ExecutionTask is { } open)
                    await open;
                await DrainUiThreadAsync();

                Assert.Equal(next.Id, vm.ActiveChatId);
                Assert.Equal(manuallyMarkedFromMobile.HasValue, current.HasUnreadMessages);
                Assert.Equal(mobileMark, current.MobileUnreadMark);
                Assert.True(unseen.HasUnreadMessages);
                Assert.Equal(manuallyMarkedFromMobile.HasValue ? 2 : 1, vm.UnreadChatCount);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task NewChatAcknowledgesOnlyTheVisibleAutomaticReply()
    {
        await RunAsync(async () =>
        {
            var current = new Chat { Title = "Visible", Messages = [new() { Role = "assistant", Content = "Ready" }] };
            var other = new Chat { Title = "Elsewhere", HasUnreadMessages = true };
            using var vm = CreateViewModel([], current, other);
            vm.IsOnboarded = true;
            Assert.True(await vm.OpenChatByIdAsync(current.Id));
            current.HasUnreadMessages = true;

            vm.NewChatCommand.Execute(null);

            Assert.Null(vm.ActiveChatId);
            Assert.False(current.HasUnreadMessages);
            Assert.Same(other, Assert.Single(vm.UnreadChats).Chat);

            Assert.True(await vm.OpenChatByIdAsync(current.Id));
            vm.MarkChatUnreadCommand.Execute(current);
            vm.NewChatCommand.Execute(null);
            Assert.True(current.HasUnreadMessages);

            Assert.True(await vm.OpenChatByIdAsync(current.Id));
            vm.SelectedNavIndex = 7;
            current.HasUnreadMessages = true;
            vm.NewChatCommand.Execute(null);
            Assert.True(current.HasUnreadMessages);
        });
    }

    [Fact]
    public async Task NewChatClickAcknowledgesAReplyArrivingBeforeTheButtonActivates()
    {
        await RunAsync(async () =>
        {
            var chat = new Chat { Messages = [new() { Role = "assistant", Content = "Ready" }] };
            using var vm = CreateViewModel([], chat);
            vm.IsOnboarded = true;
            var window = new MainWindow { DataContext = vm, Width = 1100, Height = 820 };
            window.Show();
            try
            {
                Assert.True(await vm.OpenChatByIdAsync(chat.Id));
                await DrainUiThreadAsync();
                window.UpdateLayout();
                var button = window.FindControl<Button>("SidebarNewChatButton")!;
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                chat.HasUnreadMessages = true;
                window.MouseUp(point, MouseButton.Left);
                await DrainUiThreadAsync();

                Assert.Null(vm.ActiveChatId);
                Assert.False(chat.HasUnreadMessages);
                Assert.False(vm.HasUnreadChats);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task TypingInSearchDoesNotAcknowledgeAReplyBehindTheOverlay()
    {
        await RunAsync(async () =>
        {
            var chat = new Chat { Title = "Open while away" };
            using var vm = CreateViewModel([], chat);
            vm.IsOnboarded = true;
            var window = new MainWindow { DataContext = vm, Width = 1100, Height = 820 };
            window.Show();
            try
            {
                Assert.True(await vm.OpenChatByIdAsync(chat.Id));
                Assert.Same(chat, DesktopPresence.VisibleTranscriptChat(window));
                vm.SearchOverlayVM.Open();
                await DrainUiThreadAsync();
                var overlay = window.FindControl<SearchOverlay>("SearchOverlay")!;
                var input = overlay.FindControl<TextBox>("SearchOverlayInput")!;
                Assert.True(input.IsEffectivelyVisible);
                Assert.True(input.Focus());
                Assert.Null(DesktopPresence.VisibleTranscriptChat(window));

                chat.HasUnreadMessages = true;
                window.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
                await DrainUiThreadAsync();

                Assert.True(vm.SearchOverlayVM.IsOpen);
                Assert.True(chat.HasUnreadMessages);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task AcknowledgingTheOpenChatDoesNotMoveAnotherInboxRowDuringItsClick()
    {
        await RunAsync(async () =>
        {
            var now = DateTimeOffset.Now;
            var current = new Chat { Title = "Open while away", UpdatedAt = now };
            var next = new Chat { Title = "Older unread reply", UpdatedAt = now.AddMinutes(-1), HasUnreadMessages = true };
            using var vm = CreateViewModel([], current, next);
            vm.IsOnboarded = true;
            vm.SettingsVM.ShowAnimations = false;
            var window = new MainWindow { DataContext = vm, Width = 1100, Height = 820 };
            window.Show();
            try
            {
                Assert.True(await vm.OpenChatByIdAsync(current.Id));
                vm.ToggleUnreadPanelCommand.Execute(null);
                current.HasUnreadMessages = true;
                await DrainUiThreadAsync();
                window.UpdateLayout();
                Assert.Equal(new[] { current.Id, next.Id }, vm.NotificationChats.Select(entry => entry.Chat.Id));
                var list = window.FindControl<InboxPanel>("UnreadPanel")!.FindControl<ItemsControl>("NotificationList")!;
                var row = Assert.Single(list.GetVisualDescendants().OfType<Button>(),
                    item => item.Name == "NotificationRow" && item.DataContext is UnreadChatEntry entry && entry.Chat == next);
                Assert.True(row.IsEffectivelyVisible, "Deferred composer focus must not dismiss an inbox opened just after switching chats.");
                var point = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;

                window.MouseDown(point, MouseButton.Left);
                await DrainUiThreadAsync();
                window.UpdateLayout();
                Assert.True(row.IsEffectivelyVisible);
                Assert.Equal(point, row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value);
                window.MouseUp(point, MouseButton.Left);
                if (vm.OpenUnreadChatCommand.ExecutionTask is { } open)
                    await open;
                await DrainUiThreadAsync();

                Assert.Equal(next.Id, vm.ActiveChatId);
                Assert.False(current.HasUnreadMessages);
                Assert.False(next.HasUnreadMessages);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkChatUnread_KeepsTheCurrentChatAndUpdatesTheInboxUntilReopened(bool markCurrentChat)
    {
        await RunAsync(async () =>
        {
            var project = new Project { Name = "Work" };
            var target = new Chat { Title = "Read later", ProjectId = project.Id };
            var other = new Chat { Title = "Other chat" };
            using var vm = CreateViewModel([project], target, other);
            var current = markCurrentChat ? target : other;
            Assert.True(await vm.OpenChatByIdAsync(current.Id));
            var surface = vm.ChatVM;
            var updatedAt = target.UpdatedAt;
            var chatOrder = vm.ChatGroups.SelectMany(group => group.Chats).ToArray();
            var changedChats = new List<Guid>();
            vm.ChatActivityOrReadStateChanged += changedChats.Add;

            vm.MarkChatUnreadCommand.Execute(target);
            vm.MarkChatUnreadCommand.Execute(target);
            await DrainUiThreadAsync();

            Assert.True(target.HasUnreadMessages);
            Assert.False(other.HasUnreadMessages);
            Assert.Same(surface, vm.ChatVM);
            Assert.Equal(current.Id, vm.ActiveChatId);
            Assert.Equal(updatedAt, target.UpdatedAt);
            Assert.Equal(chatOrder, vm.ChatGroups.SelectMany(group => group.Chats).ToArray());
            Assert.Equal([target.Id], changedChats);
            Assert.True(vm.HasUnreadChats);
            Assert.Equal(1, vm.UnreadChatCount);
            Assert.Equal("1", vm.UnreadBadgeText);
            Assert.Equal(1, vm.GetProjectUnreadCount(project.Id));
            var entry = Assert.Single(vm.UnreadChats);
            Assert.Same(target, entry.Chat);

            await vm.OpenUnreadChatCommand.ExecuteAsync(entry);

            Assert.Equal(target.Id, vm.ActiveChatId);
            Assert.False(target.HasUnreadMessages);
            Assert.False(vm.HasUnreadChats);
            Assert.Empty(vm.UnreadChats);
        });
    }

    [Fact]
    public async Task MarkChatUnread_TracksAChatAddedAfterTheViewModelWasCreated()
    {
        await RunAsync(async () =>
        {
            using var vm = CreateViewModel([]);
            var chat = new Chat { Title = "New chat" };
            vm.DataStore.Data.Chats.Add(chat);
            vm.RefreshChatList();

            vm.MarkChatUnreadCommand.Execute(chat);

            Assert.True(chat.HasUnreadMessages);
            Assert.Equal(1, vm.UnreadChatCount);
            Assert.Same(chat, Assert.Single(vm.UnreadChats).Chat);

            Assert.True(await vm.OpenChatByIdAsync(chat.Id));

            Assert.False(chat.HasUnreadMessages);
            Assert.False(vm.HasUnreadChats);
            Assert.Empty(vm.UnreadChats);
        });
    }

    [Fact]
    public async Task OpeningAManuallyUnreadDetachedChatClearsItsMarkWhenFocused()
    {
        await RunAsync(async () =>
        {
            var target = new Chat { Title = "Detached chat" };
            using var vm = CreateViewModel([], target);
            var focused = false;
            vm.DetachedChatFocusRequested += chat => focused = ReferenceEquals(chat, target);

            vm.MarkChatUnreadCommand.Execute(target);
            Assert.True(target.HasUnreadMessages);

            Assert.True(await vm.OpenChatByIdAsync(target.Id));

            Assert.True(focused);
            Assert.False(target.HasUnreadMessages);
            Assert.False(vm.HasUnreadChats);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadStateCommands_WithoutATargetDoNotChangeUnreadState(bool isUnread)
    {
        await RunAsync(() =>
        {
            var chat = new Chat { Title = "Chat", HasUnreadMessages = isUnread };
            using var vm = CreateViewModel([], chat);

            vm.MarkChatUnreadCommand.Execute(null);
            vm.MarkChatReadCommand.Execute(null);

            Assert.Equal(isUnread, chat.HasUnreadMessages);
            Assert.Equal(isUnread, vm.HasUnreadChats);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkChatRead_ClearsOnlyTheTargetWithoutNavigation(bool markCurrentChat)
    {
        await RunAsync(async () =>
        {
            var project = new Project { Name = "Work" };
            var target = new Chat { Title = "Read now", ProjectId = project.Id };
            var other = new Chat { Title = "Read later" };
            using var vm = CreateViewModel([project], target, other);
            var current = markCurrentChat ? target : other;
            Assert.True(await vm.OpenChatByIdAsync(current.Id));
            var surface = vm.ChatVM;
            var updatedAt = target.UpdatedAt;
            var chatOrder = vm.ChatGroups.SelectMany(group => group.Chats).ToArray();
            vm.MarkChatUnreadCommand.Execute(target);
            vm.MarkChatUnreadCommand.Execute(other);
            vm.ToggleUnreadPanelCommand.Execute(null);
            var changedChats = new List<Guid>();
            vm.ChatActivityOrReadStateChanged += changedChats.Add;

            vm.MarkChatReadCommand.Execute(target);
            vm.MarkChatReadCommand.Execute(target);
            await DrainUiThreadAsync();

            Assert.False(target.HasUnreadMessages);
            Assert.True(other.HasUnreadMessages);
            Assert.Same(surface, vm.ChatVM);
            Assert.Equal(current.Id, vm.ActiveChatId);
            Assert.Equal(updatedAt, target.UpdatedAt);
            Assert.Equal(chatOrder, vm.ChatGroups.SelectMany(group => group.Chats).ToArray());
            Assert.Equal([target.Id], changedChats);
            Assert.Equal(1, vm.UnreadChatCount);
            Assert.Equal(0, vm.GetProjectUnreadCount(project.Id));
            Assert.Same(other, Assert.Single(vm.UnreadChats).Chat);
            Assert.True(vm.IsUnreadPanelOpen);

            vm.MarkChatReadCommand.Execute(other);

            Assert.False(vm.HasUnreadChats);
            Assert.Empty(vm.UnreadChats);
            Assert.False(vm.IsUnreadPanelOpen);
        });
    }

    [Fact]
    public async Task ReadStateMenu_ShowsOnlyTheApplicableActionAndTracksChangesWhileOpen()
    {
        await RunAsync(async () =>
        {
            var chat = new Chat { Title = "Read state menu" };
            using var vm = CreateViewModel([], chat);
            vm.IsOnboarded = true;
            var window = new MainWindow { DataContext = vm };
            window.Show();
            try
            {
                await DrainUiThreadAsync();
                window.UpdateLayout();
                var row = window.GetVisualDescendants().OfType<ListBoxItem>()
                    .Single(item => ReferenceEquals(item.DataContext, chat));
                var owner = row.GetVisualDescendants().OfType<Panel>()
                    .Single(panel => panel.ContextMenu is not null);
                var menu = owner.ContextMenu!;
                menu.Open(owner);
                await DrainUiThreadAsync();

                var markUnread = menu.Items.OfType<MenuItem>()
                    .Single(item => item.Name == "MarkChatUnreadMenuItem");
                var markRead = menu.Items.OfType<MenuItem>()
                    .Single(item => item.Name == "MarkChatReadMenuItem");
                Assert.Equal(Loc.Menu_MarkAsUnread, markUnread.Header);
                Assert.Equal(Loc.Menu_MarkAsRead, markRead.Header);
                Assert.Same(vm.MarkChatUnreadCommand, markUnread.Command);
                Assert.Same(vm.MarkChatReadCommand, markRead.Command);
                Assert.Same(chat, markUnread.CommandParameter);
                Assert.Same(chat, markRead.CommandParameter);
                Assert.Same(window.FindResource("Icon.MailClosed"), Assert.IsType<PathIcon>(markUnread.Icon).Data);
                Assert.Same(window.FindResource("Icon.MailOpen"), Assert.IsType<PathIcon>(markRead.Icon).Data);
                Assert.True(markUnread.IsVisible);
                Assert.False(markRead.IsVisible);

                markUnread.Command!.Execute(markUnread.CommandParameter);
                await DrainUiThreadAsync();

                Assert.True(chat.HasUnreadMessages);
                Assert.False(markUnread.IsVisible);
                Assert.True(markRead.IsVisible);

                markRead.Command!.Execute(markRead.CommandParameter);
                await DrainUiThreadAsync();

                Assert.False(chat.HasUnreadMessages);
                Assert.True(markUnread.IsVisible);
                Assert.False(markRead.IsVisible);
                Assert.False(vm.HasUnreadChats);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task ActiveProjectFilter_ReportsUnreadItHides()
    {
        await RunAsync(() =>
        {
            var work = new Project { Name = "Work" };
            var home = new Project { Name = "Home" };
            var inWork = new Chat { Title = "In work", ProjectId = work.Id, HasUnreadMessages = true };
            var inHome = new Chat { Title = "In home", ProjectId = home.Id, HasUnreadMessages = true };
            using var vm = CreateViewModel([work, home], inWork, inHome);

            Assert.False(vm.HasUnreadOutsideFilter);

            vm.SelectProjectFilterCommand.Execute(work);

            Assert.True(vm.HasUnreadOutsideFilter);
            Assert.Equal(1, vm.UnreadOutsideFilterCount);
            Assert.Equal(2, vm.UnreadChatCount);

            var hidden = vm.UnreadChats.Single(entry => entry.Chat.Id == inHome.Id);
            Assert.True(hidden.IsOutsideActiveFilter);
            Assert.Equal("Home", hidden.ProjectName);
            Assert.Equal(ChatMark.HueFor(home.Id).ToString(), hidden.ProjectColor);

            var visible = vm.UnreadChats.Single(entry => entry.Chat.Id == inWork.Id);
            Assert.False(visible.IsOutsideActiveFilter);
        });
    }

    [Theory]
    [InlineData(1, 0, "1 unread chat")]
    [InlineData(3, 0, "3 unread chats")]
    [InlineData(1, 1, "1 unread in another project")]
    [InlineData(3, 3, "3 unread in other projects")]
    [InlineData(3, 2, "3 unread \u00b7 2 in other projects")]
    public void Summary_NamesWhereTheUnreadChatsAreRelativeToTheFilter(int total, int outside, string expected)
    {
        Loc.Load("en");
        Assert.Equal(expected, MainViewModel.BuildUnreadSummary(total, outside));
    }

    [Fact]
    public async Task HiddenUnreadChatsExplainWhyTheyAreNotInTheList()
    {
        await RunAsync(() =>
        {
            var work = new Project { Name = "Work" };
            var home = new Project { Name = "Home" };
            var inWork = new Chat { Title = "In work", ProjectId = work.Id, HasUnreadMessages = true };
            var inHome = new Chat { Title = "In home", ProjectId = home.Id, HasUnreadMessages = true };
            using var vm = CreateViewModel([work, home], inWork, inHome);

            // Unfiltered: nothing is hidden, so neither the pill nor any row claims otherwise.
            Assert.StartsWith(Loc.Unread_OpenTooltip, vm.UnreadTooltipText);
            Assert.All(vm.UnreadChats, entry => Assert.Equal(entry.Title, entry.TooltipText));

            vm.SelectProjectFilterCommand.Execute(work);

            Assert.Contains("1", vm.UnreadTooltipText);
            Assert.Contains("not viewing right now", vm.UnreadTooltipText);

            var hidden = vm.UnreadChats.Single(entry => entry.Chat.Id == inHome.Id);
            Assert.Contains("In home", hidden.TooltipText);
            Assert.Contains("Home", hidden.TooltipText);
            Assert.Contains("hidden", hidden.TooltipText);

            var visible = vm.UnreadChats.Single(entry => entry.Chat.Id == inWork.Id);
            Assert.Equal(visible.Title, visible.TooltipText);
        });
    }

    [Fact]
    public void Summary_IsEmptyWhenNothingIsUnread()
    {
        Loc.Load("en");
        Assert.Equal("", MainViewModel.BuildUnreadSummary(0, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpeningAnUnreadChatMovesOnlyAnActiveProjectFilter(bool startFiltered)
    {
        await RunAsync(async () =>
        {
            var work = new Project { Name = "Work" };
            var home = new Project { Name = "Home" };
            var workChat = new Chat { Title = "Work chat", ProjectId = work.Id };
            var homeChat = new Chat { Title = "Home reply", ProjectId = home.Id, HasUnreadMessages = true };
            using var vm = CreateViewModel([work, home], workChat, homeChat);

            if (startFiltered)
                vm.SelectProjectFilterCommand.Execute(work);

            var entry = vm.UnreadChats.Single(candidate => candidate.Chat.Id == homeChat.Id);
            await vm.OpenUnreadChatCommand.ExecuteAsync(entry);

            // The chat is opened AND revealed — switching the filter must not auto-open some other
            // chat from the destination project instead.
            Assert.Equal(startFiltered ? home.Id : null, vm.SelectedProjectFilter);
            Assert.Equal(homeChat.Id, vm.ChatVM.CurrentChat?.Id);
            Assert.False(homeChat.HasUnreadMessages);
            Assert.False(vm.IsUnreadPanelOpen);
        });
    }

    [Fact]
    public async Task RevealingAChatDoesNotOpenADifferentChatFromTheTargetProject()
    {
        await RunAsync(async () =>
        {
            var home = new Project { Name = "Home" };
            var work = new Project { Name = "Work" };
            // Newer than the unread chat, so the project filter's "open most recent" path picks this.
            var recent = new Chat
            {
                Title = "Recent",
                ProjectId = home.Id,
                UpdatedAt = DateTimeOffset.Now,
                MessageCount = 4,
            };
            var stale = new Chat
            {
                Title = "Stale but unread",
                ProjectId = home.Id,
                UpdatedAt = DateTimeOffset.Now.AddHours(-3),
                MessageCount = 2,
                HasUnreadMessages = true,
            };
            // The displayed chat must hold LOADED messages, not just a persisted MessageCount:
            // OnSelectedProjectFilterChanged treats an empty in-memory Messages list as a draft and
            // returns early, which would skip the auto-open branch this guard exists to suppress.
            var elsewhere = new Chat { Title = "Elsewhere", ProjectId = work.Id, MessageCount = 1 };
            elsewhere.Messages.Add(new ChatMessage { Role = "user", Content = "hello" });
            using var vm = CreateViewModel([home, work], recent, stale, elsewhere);
            vm.SelectProjectFilterCommand.Execute(work);

            Assert.True(await vm.OpenChatByIdAsync(elsewhere.Id));
            Assert.NotEmpty(vm.ChatVM.CurrentChat!.Messages);

            // Which chat "wins" a competing open is a timing race, so assert on the deterministic
            // signal instead: the reveal must never navigate through, or even realize, another chat.
            var visited = new List<Guid?>();
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainViewModel.ActiveChatId))
                    visited.Add(vm.ActiveChatId);
            };

            Assert.True(await vm.RevealChatAsync(stale));

            // The competing open is fire-and-forget, so let it land before asserting.
            await DrainUiThreadAsync();

            Assert.Equal(home.Id, vm.SelectedProjectFilter);
            Assert.Equal(stale.Id, vm.ChatVM.CurrentChat?.Id);
            Assert.DoesNotContain(recent.Id, visited);
            Assert.False(vm.ChatSurfaceRegistry.TryGetOwner(recent.Id, out _));
        });
    }

    [Fact]
    public async Task MarkAllRead_ClearsEveryChatAndClosesThePanel()
    {
        await RunAsync(() =>
        {
            var a = new Chat { Title = "A", HasUnreadMessages = true };
            var b = new Chat { Title = "B", HasUnreadMessages = true };
            using var vm = CreateViewModel([], a, b);

            vm.ToggleUnreadPanelCommand.Execute(null);
            Assert.True(vm.IsUnreadPanelOpen);

            vm.MarkAllChatsReadCommand.Execute(null);

            Assert.False(a.HasUnreadMessages);
            Assert.False(b.HasUnreadMessages);
            Assert.False(vm.HasUnreadChats);
            Assert.Empty(vm.UnreadChats);
            Assert.False(vm.IsUnreadPanelOpen);
        });
    }

    [Fact]
    public async Task InboxClosesWhenTheLastChatIsReadAndCanBeReopenedEmpty()
    {
        await RunAsync(() =>
        {
            var chat = new Chat { Title = "Only", HasUnreadMessages = true };
            using var vm = CreateViewModel([], chat);

            vm.ToggleUnreadPanelCommand.Execute(null);
            Assert.True(vm.IsUnreadPanelOpen);

            chat.HasUnreadMessages = false;

            Assert.False(vm.HasUnreadChats);
            Assert.False(vm.IsUnreadPanelOpen);

            vm.ToggleUnreadPanelCommand.Execute(null);
            vm.RefreshUnreadState();
            Assert.True(vm.IsUnreadPanelOpen);
            Assert.Empty(vm.NotificationChats);
            Assert.Equal(Loc.Get("NeedsYou_Inbox"), vm.NotificationButtonText);
        });
    }

    [Fact]
    public async Task TheDrawerListIsCappedAndReportsTheRemainder()
    {
        await RunAsync(() =>
        {
            var chats = Enumerable.Range(0, 11)
                .Select(index => new Chat
                {
                    Title = $"Chat {index}",
                    HasUnreadMessages = true,
                    UpdatedAt = DateTimeOffset.Now.AddMinutes(-index),
                })
                .ToArray();
            using var vm = CreateViewModel([], chats);

            Assert.Equal(11, vm.UnreadChatCount);
            Assert.Equal(8, vm.UnreadChats.Count);
            Assert.True(vm.HasUnreadOverflow);
            Assert.Equal("3 more unread", vm.UnreadOverflowText);
            // Newest first, so the cap keeps the replies most likely to still matter.
            Assert.Equal("Chat 0", vm.UnreadChats[0].Title);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClickingUnreadOverflow_FiltersAllProjectsToUnreadWithoutOpeningAnyChat(bool oneIsArchived)
    {
        await RunAsync(async () =>
        {
            var work = new Project { Name = "Work" };
            var home = new Project { Name = "Home" };
            var tag = new ChatTag { Name = "Review" };
            var current = new Chat { Title = "Open work chat", ProjectId = work.Id, MessageCount = 1 };
            var unread = Enumerable.Range(0, 11)
                .Select(index => new Chat
                {
                    Title = $"Unread {index}",
                    ProjectId = index % 2 == 0 ? work.Id : home.Id,
                    TagId = index % 3 == 0 ? tag.Id : null,
                    HasUnreadMessages = true,
                    UpdatedAt = DateTimeOffset.Now.AddMinutes(-index),
                })
                .ToArray();
            unread[^1].IsArchived = oneIsArchived;
            using var vm = CreateViewModel([work, home], [tag], [current, .. unread]);
            vm.IsOnboarded = true;
            vm.IsAgentDebugMapDismissed = true;

            Assert.True(await vm.OpenChatByIdAsync(current.Id));
            vm.ChatVM.PromptText = "Keep draft";
            vm.SelectProjectFilterCommand.Execute(work);
            vm.SetChatFilter(new([tag.Id], null));

            var window = new MainWindow { DataContext = vm, Width = 1100, Height = 820 };
            window.Show();
            try
            {
                await DrainUiThreadAsync();
                vm.ToggleUnreadPanelCommand.Execute(null);
                await DrainUiThreadAsync();
                window.UpdateLayout();

                var overflowButton = window.FindControl<InboxPanel>("UnreadPanel")!.FindControl<Button>("UnreadOverflowButton")!;
                Assert.True(overflowButton.Focus(NavigationMethod.Tab));
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await DrainUiThreadAsync();
                window.UpdateLayout();

                Assert.False(vm.IsUnreadPanelOpen);
                Assert.Same(window.FindControl<Button>("UnreadInboxToggle"), window.FocusManager?.GetFocusedElement());
                Assert.Null(vm.SelectedProjectFilter);
                Assert.Equal(new ChatListFilter(Status: ChatFilterStatus.Unread), vm.ChatFilter);
                Assert.Equal(oneIsArchived, vm.IsArchiveExpanded);
                Assert.Equal(unread.Where(chat => !chat.IsArchived), vm.ChatGroups.SelectMany(group => group.Chats));
                Assert.Equal(unread.Where(chat => chat.IsArchived), vm.ArchivedChatGroups.SelectMany(group => group.Chats));
                Assert.All(unread, chat => Assert.True(chat.HasUnreadMessages));
                Assert.Equal(current.Id, vm.ActiveChatId);
                Assert.Equal("Keep draft", vm.ChatVM.PromptText);
                Assert.Equal(ChatListFilter.Label(ChatFilterStatus.Unread), window.FindControl<TextBlock>("ProjectSwitchTitleText")!.Text);

                // History back returns to the project + tag view the user jumped from.
                Assert.True(await vm.TryNavigateHistoryAsync(-1));
                await DrainUiThreadAsync();
                Assert.Equal(work.Id, vm.SelectedProjectFilter);
                Assert.Equal(new ChatListFilter([tag.Id], null), vm.ChatFilter);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task TheBadgeClampsLargeCounts()
    {
        await RunAsync(() =>
        {
            var chats = Enumerable.Range(0, 12)
                .Select(index => new Chat { Title = $"Chat {index}", HasUnreadMessages = true })
                .ToArray();
            using var vm = CreateViewModel([], chats);

            Assert.Equal("9+", vm.UnreadBadgeText);
        });
    }

    [Fact]
    public async Task OpeningAnUnreadChatNormallyAlsoDropsItFromTheInbox()
    {
        await RunAsync(async () =>
        {
            var chat = new Chat { Title = "Reply", HasUnreadMessages = true, MessageCount = 1 };
            using var vm = CreateViewModel([], chat);

            Assert.True(vm.HasUnreadChats);

            Assert.True(await vm.OpenChatByIdAsync(chat.Id));

            Assert.False(vm.HasUnreadChats);
            Assert.Empty(vm.UnreadChats);
        });
    }

    [Fact]
    public async Task RefreshingUnchangedUnreadStateKeepsEntriesWithoutCollectionNotifications()
    {
        await RunAsync(() =>
        {
            var first = new Chat { Title = "First", HasUnreadMessages = true };
            var second = new Chat
            {
                Title = "Second",
                HasUnreadMessages = true,
                UpdatedAt = first.UpdatedAt.AddMinutes(-10),
            };
            using var vm = CreateViewModel([], first, second);
            var entries = vm.UnreadChats.ToArray();
            var changes = 0;
            vm.UnreadChats.CollectionChanged += (_, _) => changes++;

            vm.RefreshUnreadState();
            vm.RefreshChatList();

            Assert.Equal(0, changes);
            Assert.Same(entries[0], vm.UnreadChats[0]);
            Assert.Same(entries[1], vm.UnreadChats[1]);
        });
    }

    [Fact]
    public async Task ReadingOneReplyKeepsTheOtherUnreadEntries()
    {
        await RunAsync(() =>
        {
            var first = new Chat { Title = "First", HasUnreadMessages = true };
            var second = new Chat
            {
                Title = "Second",
                HasUnreadMessages = true,
                UpdatedAt = first.UpdatedAt.AddMinutes(-10),
            };
            using var vm = CreateViewModel([], first, second);
            var retained = vm.UnreadChats.Single(entry => ReferenceEquals(entry.Chat, second));

            first.HasUnreadMessages = false;

            Assert.Same(retained, Assert.Single(vm.UnreadChats));
            Assert.Equal(1, vm.UnreadChatCount);
        });
    }

    [Fact]
    public async Task RefreshingUnreadStateUpdatesChangedMetadataWithTheSameCounts()
    {
        await RunAsync(() =>
        {
            var project = new Project { Name = "Before" };
            var chat = new Chat { Title = "Before", ProjectId = project.Id, HasUnreadMessages = true };
            using var vm = CreateViewModel([project], chat);
            var entry = Assert.Single(vm.UnreadChats);
            project.Name = "After";
            chat.Title = "New title";
            chat.UpdatedAt = chat.UpdatedAt.AddHours(-2);

            vm.RefreshUnreadState();

            var updated = Assert.Single(vm.UnreadChats);
            Assert.NotSame(entry, updated);
            Assert.Equal("New title", updated.Title);
            Assert.Equal("After", updated.ProjectName);
            Assert.Equal(LibraryViewModel.FormatRelativeTime(chat.UpdatedAt), updated.TimeLabel);
            Assert.Equal(1, vm.UnreadChatCount);
        });
    }

    private static async Task RunAsync(Action body)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Loc.Load("en");
            body();
        }, CancellationToken.None);
    }

    /// <summary>
    /// Async variant. <see cref="HeadlessTestSession.Dispatch(Func{Task}, CancellationToken)"/> awaits
    /// the body but swallows the exception it faults with, so an assertion failure inside an async
    /// body would silently leave the test green. Capture the failure and rethrow it out here.
    /// </summary>
    private static async Task RunAsync(Func<Task> body)
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;

        await session.Dispatch(async () =>
        {
            try
            {
                Loc.Load("en");
                await body();
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    /// <summary>
    /// Lets already-queued UI-thread continuations finish. Needed wherever the code under test
    /// fire-and-forgets a chat open (<c>_ = OpenChat(...)</c>) — without draining, a regression that
    /// starts a competing open would land after the assertions and go unnoticed.
    /// </summary>
    private static async Task DrainUiThreadAsync()
    {
        for (var i = 0; i < 4; i++)
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
    }

    private static MainViewModel CreateViewModel(Project[] projects, params Chat[] chats) =>
        CreateViewModel(projects, [], chats);

    private static MainViewModel CreateViewModel(Project[] projects, ChatTag[] tags, params Chat[] chats)
    {
        var data = new AppData
        {
            Settings = new UserSettings
            {
                AutoSaveChats = false,
                EnableMemoryAutoSave = false
            },
            Projects = [.. projects],
            ChatTags = [.. tags],
            Chats = [.. chats]
        };

        return new MainViewModel(
            new DataStore(data),
            TestCopilot.Shared,
            new UpdateService(),
            startBackgroundJobs: false);
    }
}
