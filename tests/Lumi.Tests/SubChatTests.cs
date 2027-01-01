using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.Services.Storage;
using Lumi.ViewModels;
using Lumi.Views;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class SubChatTests
{
    private static AppData CreateData(params Chat[] chats)
    {
        var data = new AppData
        {
            Settings = new UserSettings
            {
                AutoSaveChats = false,
                EnableMemoryAutoSave = false,
                AutoGenerateTitles = false
            }
        };
        foreach (var chat in chats)
            data.Chats.Add(chat);
        return data;
    }

    private static (DataStore Store, ChatSurfaceRegistry Registry, ChatSessionStore SessionStore, MainViewModel Main)
        CreateMainEnvironment(AppData data)
    {
        var store = new DataStore(data);
        var registry = new ChatSurfaceRegistry();
        var sessionStore = new ChatSessionStore(
            store,
            TestCopilot.Shared,
            registry,
            static (surface, chat) =>
            {
                surface.CurrentChat = chat;
                surface.RebuildTranscript();
                return Task.CompletedTask;
            });
        var main = new MainViewModel(
            store,
            TestCopilot.Shared,
            new UpdateService(),
            chatSurfaceRegistry: registry,
            chatSessionStore: sessionStore);
        return (store, registry, sessionStore, main);
    }

    [Fact]
    public void ChatStorageJson_RoundTripsParentChatIdAndOmitsWhenNull()
    {
        var parentId = Guid.NewGuid();
        var sub = new Chat { Title = "Sub", ParentChatId = parentId };
        var top = new Chat { Title = "Top" };

        var subJson = ChatStorageJson.SerializeChat(sub);
        var topJson = ChatStorageJson.SerializeChat(top);

        Assert.Contains("parentChatId", subJson);
        Assert.DoesNotContain("parentChatId", topJson);
        Assert.Equal(parentId, ChatStorageJson.DeserializeChat(subJson).ParentChatId);
        Assert.Null(ChatStorageJson.DeserializeChat(topJson).ParentChatId);
    }

    [Fact]
    public async Task CreateSubChat_InheritsContext_CapsAtOneLevel_AndPreAttachesParentReference()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var project = new Project { Name = "Lumi" };
            var agent = new LumiAgent { Name = "Reviewer" };
            var parent = new Chat
            {
                Title = "Implement caching",
                ProjectId = project.Id,
                AgentId = agent.Id,
                SdkAgentName = "Plan",
                LastModelUsed = "gpt-5",
                LastReasoningEffortUsed = "high"
            };
            var data = CreateData(parent);
            data.Projects.Add(project);
            data.Agents.Add(agent);

            using var env = new DisposableMainEnv(CreateMainEnvironment(data));

            var sub1 = await env.Main.CreateSubChatAsync(parent);
            Assert.NotNull(sub1);
            Assert.Equal(parent.Id, sub1!.ParentChatId);
            Assert.True(sub1.IsSubChat);
            Assert.Equal(project.Id, sub1.ProjectId);
            Assert.Equal(agent.Id, sub1.AgentId);
            Assert.Equal("Plan", sub1.SdkAgentName);
            Assert.Equal("gpt-5", sub1.LastModelUsed);
            Assert.Equal("high", sub1.LastReasoningEffortUsed);
            Assert.Equal(sub1.Id, env.Main.ChatVM.CurrentChat?.Id);

            // Parent chat is transparently pre-attached in the composer as a removable reference chip.
            var refChip = Assert.Single(env.Main.ChatVM.ReferencedChatChips.OfType<StrataComposerChip>());
            Assert.Equal(parent.Id.ToString(), refChip.Value);
            Assert.Equal(parent.Title, refChip.Name);

            // Origin chip at the top of the sub-chat transcript links back to the parent.
            var originItem = env.Main.ChatVM.TranscriptTurns
                .SelectMany(static turn => turn.Items)
                .OfType<LinkedChatItem>()
                .FirstOrDefault();
            Assert.NotNull(originItem);
            Assert.Equal(parent.Id, originItem!.Chip.ChatId);
            Assert.Contains(parent.Title, originItem.Chip.Title);

            // A sub-chat isn't a draft: New Chat leaves it, even before its first message.
            env.Main.NewChatCommand.Execute(null);
            Assert.NotEqual(sub1.Id, env.Main.ChatVM.CurrentChat?.Id);
            Assert.Contains(sub1, env.Store.Data.Chats);

            // Calling CreateSubChat on a sub-chat caps nesting at 1 level (sibling under root parent).
            var sub2 = await env.Main.CreateSubChatAsync(sub1);
            Assert.NotNull(sub2);
            Assert.Equal(parent.Id, sub2!.ParentChatId);
            Assert.NotEqual(sub1.Id, sub2.ParentChatId);

            // Forking a sub-chat always creates a top-level chat.
            var fork = ChatForkFactory.CreateFork(sub1, []).Chat;
            Assert.Null(fork.ParentChatId);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SidebarGrouping_NestsChildren_SortsFamilyByLatestActivity_AndBubblesCollapsedState()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Loc.Load("en");
            var now = DateTimeOffset.Now;
            var project = new Project { Name = "Lumi" };
            var oldParent = new Chat
            {
                Title = "Yesterday parent",
                ProjectId = project.Id,
                UpdatedAt = now.AddDays(-1)
            };
            var activeSub = new Chat
            {
                Title = "Active sub-chat",
                ParentChatId = oldParent.Id,
                ProjectId = project.Id,
                UpdatedAt = now
            };
            var olderSub = new Chat
            {
                Title = "Earlier sub-chat",
                ParentChatId = oldParent.Id,
                ProjectId = project.Id,
                UpdatedAt = now.AddMinutes(-10)
            };
            var data = CreateData(oldParent, olderSub, activeSub);
            data.Projects.Add(project);

            using var env = new DisposableMainEnv(CreateMainEnvironment(data));
            env.Main.RefreshChatList();

            // Family moves into Today because activeSub was updated today.
            var todayGroup = Assert.Single(env.Main.ChatGroups, g => g.Label == Loc.ChatGroup_Today);
            Assert.Equal([oldParent.Id, activeSub.Id, olderSub.Id], todayGroup.Chats.Select(c => c.Id).ToArray());
            Assert.Equal(2, oldParent.SubChatCount);
            Assert.True(oldParent.HasSubChats);
            Assert.True(oldParent.IsSubChatsExpanded);
            Assert.True(oldParent.ShowProjectBadge);
            Assert.False(activeSub.ShowProjectBadge);
            Assert.False(activeSub.IsLastSubChat);
            Assert.True(olderSub.IsLastSubChat);

            // Collapse parent: children hide from sidebar, and child NeedsYouNow state bubbles onto collapsed badge.
            activeSub.IsAwaitingInput = true;
            env.Main.ToggleSubChatsExpandedCommand.Execute(oldParent);
            Assert.False(oldParent.IsSubChatsExpanded);
            Assert.Equal([oldParent.Id], todayGroup.Chats.Select(c => c.Id).ToArray());
            Assert.Equal(ChatListState.NeedsYouNow, oldParent.CollapsedSubChatState);

            // Live child state update refreshes collapsed parent badge without needing a full rebuild.
            activeSub.IsAwaitingInput = false;
            activeSub.IsRunning = true;
            Assert.Equal(ChatListState.Working, oldParent.CollapsedSubChatState);

            activeSub.IsRunning = false;
            activeSub.HasUnreadMessages = true;
            Assert.Equal(ChatListState.Unread, oldParent.CollapsedSubChatState);

            // A paused sibling, which the pill can't show, never hides one that it can.
            olderSub.IsPaused = true;
            Assert.Equal(ChatListState.Unread, oldParent.CollapsedSubChatState);
            activeSub.ReplyAwaitsInput = true;
            Assert.Equal(ChatListState.ReplyNeedsInput, oldParent.CollapsedSubChatState);

            // Unfolded, the children show their own state, so the pill shows none.
            env.Main.ToggleSubChatsExpandedCommand.Execute(oldParent);
            Assert.Equal(ChatListState.Idle, oldParent.CollapsedSubChatState);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ClickingTheOpenParent_FoldsAndUnfolds_AndOnlyUnfoldingAsksForTheReveal()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var parent = new Chat { Title = "Parent" };
            var child = new Chat { Title = "Child", ParentChatId = parent.Id };
            var other = new Chat { Title = "Other" };
            var data = CreateData(parent, child, other);

            using var env = new DisposableMainEnv(CreateMainEnvironment(data));
            env.Main.RefreshChatList();
            var revealed = new List<Guid>();
            env.Main.SubChatsExpanded += expanded => revealed.Add(expanded.Id);

            // Until the parent is the open chat, a click on it just opens it.
            Assert.False(env.Main.TryToggleOpenParent(parent));
            await env.Main.OpenChatCommand.ExecuteAsync(parent);
            Assert.Equal(parent.Id, env.Main.ActiveChatId);

            Assert.True(env.Main.TryToggleOpenParent(parent));
            Assert.False(parent.IsSubChatsExpanded);
            Assert.Empty(revealed);

            Assert.True(env.Main.TryToggleOpenParent(parent));
            Assert.True(parent.IsSubChatsExpanded);
            Assert.Equal([parent.Id], revealed);

            // A chat without sub-chats, or the open sub-chat itself, never folds anything.
            await env.Main.OpenChatCommand.ExecuteAsync(other);
            Assert.False(env.Main.TryToggleOpenParent(other));
            await env.Main.OpenChatCommand.ExecuteAsync(child);
            Assert.False(env.Main.TryToggleOpenParent(child));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task OpenSubChat_MarksItsParent_SoTheFoldedPillCanSayWhereItIs()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var parent = new Chat { Title = "Parent" };
            var child = new Chat { Title = "Child", ParentChatId = parent.Id };
            var data = CreateData(parent, child);

            using var env = new DisposableMainEnv(CreateMainEnvironment(data));
            env.Main.RefreshChatList();

            await env.Main.OpenChatCommand.ExecuteAsync(child);
            Assert.True(parent.HoldsActiveSubChat);

            // Folding the parent keeps the mark, since the open chat is now hidden under it.
            env.Main.SetSubChatsExpanded(parent, expanded: false);
            Assert.True(parent.HoldsActiveSubChat);

            await env.Main.OpenChatCommand.ExecuteAsync(parent);
            Assert.False(parent.HoldsActiveSubChat);

            // A sub-chat moved to the top level no longer marks its old parent.
            await env.Main.OpenChatCommand.ExecuteAsync(child);
            Assert.True(parent.HoldsActiveSubChat);
            env.Main.PromoteSubChatCommand.Execute(child);
            Assert.False(parent.HoldsActiveSubChat);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FoldingAFamily_FoldsItInEveryWindow()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Loc.Load("en");
            var parent = new Chat { Title = "Parent" };
            var child = new Chat { Title = "Child", ParentChatId = parent.Id };
            var data = CreateData(parent, child);

            using var env = new DisposableMainEnv(CreateMainEnvironment(data));
            using var secondWindow = new MainViewModel(env.Store, TestCopilot.Shared, new UpdateService(),
                chatSurfaceRegistry: env.Registry, chatSessionStore: env.SessionStore);

            static bool Shows(MainViewModel window, Chat chat) => window.ChatGroups.Any(group => group.Chats.Contains(chat));
            Assert.True(Shows(env.Main, child));
            Assert.True(Shows(secondWindow, child));

            env.Main.ToggleSubChatsExpandedCommand.Execute(parent);
            Assert.False(Shows(env.Main, child));
            Assert.False(Shows(secondWindow, child));

            // Either window brings them back.
            secondWindow.SetSubChatsExpanded(parent, expanded: true);
            Assert.True(Shows(env.Main, child));
            Assert.True(Shows(secondWindow, child));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SidebarRows_FoldOnTheOpenParentsClick_ThePillTogglesOnce_AndArrowKeysWalkTheTree()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var parent = new Chat { Title = "Parent" };
            var first = new Chat { Title = "First sub-chat", ParentChatId = parent.Id };
            var second = new Chat { Title = "Second sub-chat", ParentChatId = parent.Id };
            var data = CreateData(parent, first, second);
            data.Settings.IsOnboarded = true;
            data.Settings.ShowAnimations = false;
            using var vm = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            var window = new MainWindow { DataContext = vm, Width = 1100, Height = 820 };
            window.Show();
            try
            {
                async Task Settle()
                {
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    window.UpdateLayout();
                }

                ListBoxItem? RowFor(Chat chat) => window.GetVisualDescendants().OfType<ListBoxItem>()
                    .SingleOrDefault(row => row.IsEffectivelyVisible && ReferenceEquals(row.DataContext, chat));

                void Click(Visual target, double x)
                {
                    var point = target.TranslatePoint(new Point(x, target.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }

                async Task Press(Key key)
                {
                    window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
                    await Settle();
                }

                await vm.OpenChatCommand.ExecuteAsync(parent);
                await Settle();
                Assert.NotNull(RowFor(first));

                // A click on the open parent folds its sub-chats, and another (too far away to be a double-click) unfolds them.
                Click(RowFor(parent)!, 24);
                await Settle();
                Assert.False(parent.IsSubChatsExpanded);
                Assert.Null(RowFor(first));

                Click(RowFor(parent)!, 64);
                await Settle();
                Assert.True(parent.IsSubChatsExpanded);
                Assert.NotNull(RowFor(second));
                Assert.Equal(parent.Id, vm.ActiveChatId);

                // The pill folds them once: its row doesn't fold them again under it.
                var pill = RowFor(parent)!.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == "SubChatsToggleButton");
                Click(pill, pill.Bounds.Width / 2);
                await Settle();
                Assert.False(parent.IsSubChatsExpanded);

                // → and ← unfold and fold the parent; ← on a sub-chat goes up to its parent without opening it.
                Assert.True(RowFor(parent)!.Focus(NavigationMethod.Tab));
                await Press(Key.Right);
                Assert.True(parent.IsSubChatsExpanded);
                await Press(Key.Left);
                Assert.False(parent.IsSubChatsExpanded);

                await Press(Key.Right);
                Assert.True(RowFor(second)!.Focus(NavigationMethod.Tab));
                await Press(Key.Left);
                Assert.Same(RowFor(parent), window.FocusManager?.GetFocusedElement());
                Assert.True(parent.IsSubChatsExpanded);
                Assert.Equal(parent.Id, vm.ActiveChatId);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SubChatScrollbars_ShowOnlyForTheParentOrFamilyUnderThePointer()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var now = new DateTimeOffset(DateTime.Today.AddHours(12));
            var first = new Chat { Title = "First", UpdatedAt = now };
            var second = new Chat { Title = "Second", UpdatedAt = now.AddMinutes(-1) };
            var other = new Chat { Title = "Other", UpdatedAt = now.AddMinutes(-2) };
            IEnumerable<Chat> Children(Chat parent) => Enumerable.Range(1, 12).Select(i => new Chat
            {
                Title = $"Child {i}", ParentChatId = parent.Id, UpdatedAt = now.AddMinutes(-i - 2)
            });
            var data = CreateData([first, .. Children(first), second, .. Children(second), other,
                .. Enumerable.Range(1, 16).Select(i => new Chat { Title = $"Other {i}", UpdatedAt = now.AddMinutes(-i - 3) })]);
            data.Settings.IsOnboarded = true;
            data.Settings.ShowAnimations = false;
            using var vm = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            var window = new MainWindow { DataContext = vm, Width = 1100, Height = 860 };
            window.Show();
            try
            {
                async Task Render()
                {
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    window.UpdateLayout();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                }

                await Render();
                var sidebar = window.FindControl<ScrollViewer>("ChatListScroller")!;
                ListBox Family(Chat parent) => sidebar.GetVisualDescendants().OfType<ListBox>()
                    .Single(box => box.ItemCount > 0 && box.Items[0] is Chat child && child.ParentChatId == parent.Id);
                double BarOpacity(Chat parent) => Family(parent).GetVisualDescendants().OfType<ScrollBar>()
                    .Single(bar => bar.Name == "PART_VerticalScrollBar" && bar.IsVisible).GetBaseValue(Visual.OpacityProperty).GetValueOrDefault(1);
                ListBoxItem Row(Chat chat) => sidebar.GetVisualDescendants().OfType<ListBoxItem>().Single(row => row.DataContext == chat);
                void Hover(Control target) => window.MouseMove(target.TranslatePoint(new Point(40, 12), window)!.Value);
                void CheckBars(double firstOpacity, double secondOpacity)
                {
                    Assert.Equal(firstOpacity, BarOpacity(first));
                    Assert.Equal(secondOpacity, BarOpacity(second));
                }

                Hover(Family(first));
                CheckBars(1, 0);
                Hover(Row(second));
                CheckBars(0, 1);
                Hover(Family(second));
                CheckBars(0, 1);
                Hover(Row(other));
                CheckBars(0, 0);

                // Folding the first family replaces the second parent's row, but keeps its child list.
                Assert.True(Row(first).Focus(NavigationMethod.Tab));
                Hover(Row(second));
                CheckBars(0, 1);
                window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.None, null);
                await Render();
                Assert.False(first.IsSubChatsExpanded);
                Hover(Row(other));
                Assert.Equal(0, BarOpacity(second));

                // Unfolding under the pointer creates the list without another pointer entry on the parent.
                Hover(Row(first));
                window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.None, null);
                await Render();
                Assert.True(Row(first).IsPointerOver);
                CheckBars(1, 0);

                // The list can move under a stationary pointer.
                var secondFamily = Family(second);
                sidebar.Offset = new Vector(0, secondFamily.TranslatePoint(default, Row(first))!.Value.Y);
                for (var i = 0; i < 30 && !secondFamily.IsPointerOver; i++)
                {
                    await Render();
                    await Task.Delay(16);
                }
                Assert.True(secondFamily.IsPointerOver);
                CheckBars(0, 1);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LongSubChatLists_ScrollIndependently_AndKeysReachEverySibling()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var now = new DateTimeOffset(DateTime.Today.AddHours(12));
            var previous = new Chat { Title = "Previous", UpdatedAt = now.AddMinutes(1) };
            var previousChild = new Chat { Title = "Earlier family", ParentChatId = previous.Id, UpdatedAt = now };
            var parent = new Chat { Title = "Parent", UpdatedAt = now };
            var children = Enumerable.Range(1, 24).Select(i => new Chat
            {
                Title = $"Child {i}", ParentChatId = parent.Id, UpdatedAt = now.AddMinutes(-i)
            }).ToArray();
            var next = new Chat { Title = "Next", UpdatedAt = now.AddMinutes(-30) };
            var only = new Chat { Title = "Only child", ParentChatId = next.Id, UpdatedAt = now.AddMinutes(-31) };
            var others = Enumerable.Range(1, 24).Select(i => new Chat { Title = $"Other {i}", UpdatedAt = now.AddHours(-i) });
            var data = CreateData([previous, previousChild, parent, .. children, next, only, .. others]);
            data.Settings.IsOnboarded = true;
            data.Settings.ShowAnimations = false;
            using var vm = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            var window = new MainWindow { DataContext = vm, Width = 1100, Height = 820 };
            window.Show();
            try
            {
                async Task Settle()
                {
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    window.UpdateLayout();
                }

                await Settle();
                var sidebar = window.FindControl<ScrollViewer>("ChatListScroller")!;
                ListBox ListFor(Chat chat) => sidebar.GetVisualDescendants().OfType<ListBox>().Single(box => box.Items.Contains(chat));
                var family = ListFor(children[0]);
                var inner = family.GetVisualDescendants().OfType<ScrollViewer>().Single();
                var shortList = ListFor(only).GetVisualDescendants().OfType<ScrollViewer>().Single();
                Assert.True(inner.ScrollBarMaximum.Y > 0);
                Assert.Equal(0, shortList.ScrollBarMaximum.Y);
                var nextTop = shortList.TranslatePoint(default, sidebar)!.Value.Y;
                async Task WheelDown()
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    var point = inner.TranslatePoint(new Point(80, 60), window)!.Value;
                    var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(point));
                    Assert.Same(family, hit.FindAncestorOfType<ListBox>());
                    window.MouseMove(point);
                    window.MouseWheel(point, new Vector(0, -1), RawInputModifiers.None);
                    await Settle();
                }

                await WheelDown();
                Assert.True(inner.Offset.Y > 0);
                Assert.Equal(0, sidebar.Offset.Y);
                Assert.Equal(nextTop, shortList.TranslatePoint(default, sidebar)!.Value.Y);

                var offset = inner.Offset;
                vm.SetSubChatsExpanded(previous, expanded: false);
                await Settle();
                Assert.Same(family, ListFor(children[0]));
                Assert.Equal(offset, inner.Offset);

                inner.ScrollToEnd();
                await Settle();
                await WheelDown();
                Assert.True(sidebar.Offset.Y > 0);

                Assert.True(ListFor(next).ContainerFromItem(next)!.Focus(NavigationMethod.Tab));
                window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.None, null);
                await Settle();
                Assert.Same(children[^1], Assert.IsType<ListBoxItem>(window.FocusManager!.GetFocusedElement()).DataContext);
                window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.None, null);
                await Settle();
                Assert.Same(parent, Assert.IsType<ListBoxItem>(window.FocusManager.GetFocusedElement()).DataContext);
                window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.None, null);
                await Settle();
                var first = Assert.IsType<ListBoxItem>(window.FocusManager.GetFocusedElement());
                Assert.Same(children[0], first.DataContext);
                Assert.InRange(first.TranslatePoint(default, inner)!.Value.Y, 0, inner.Viewport.Height - first.Bounds.Height);

                await vm.OpenChatCommand.ExecuteAsync(children[^1]);
                await Settle();
                Assert.Same(children[^1], family.SelectedItem);
                var last = Assert.IsType<ListBoxItem>(family.ContainerFromItem(children[^1]));
                Assert.InRange(last.TranslatePoint(default, inner)!.Value.Y, 0, inner.Viewport.Height - last.Bounds.Height);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DeleteParentChat_ConfirmsAndDeletesChildrenToo_WhileDeletingChildKeepsParent()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var parent = new Chat { Title = "Main task" };
            var child1 = new Chat { Title = "Sub 1", ParentChatId = parent.Id };
            var child2 = new Chat { Title = "Sub 2", ParentChatId = parent.Id };
            var data = CreateData(parent, child1, child2);

            using var env = new DisposableMainEnv(CreateMainEnvironment(data));
            var deletedIds = new List<Guid>();
            env.Main.ChatDeleted += deletedIds.Add;

            // Deleting a single sub-chat deletes immediately and keeps the parent.
            await env.Main.DeleteChatCommand.ExecuteAsync(child2);
            Assert.False(env.Main.IsSubChatDeleteDialogOpen);
            Assert.DoesNotContain(child2, env.Store.Data.Chats);
            Assert.Contains(parent, env.Store.Data.Chats);
            Assert.Contains(child1, env.Store.Data.Chats);

            // A phone's confirmation names one chat, so a phone can't delete a parent with its sub-chats.
            var refused = await new RemoteCommandRouter(env.Store, env.Main).ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.DeleteChat).With("chatId", parent.Id.ToString()),
                CancellationToken.None);
            Assert.False(refused.Ok);
            Assert.Contains(parent, env.Store.Data.Chats);
            Assert.Contains(child1, env.Store.Data.Chats);

            // Deleting the parent opens confirmation mentioning its remaining sub-chat.
            await env.Main.DeleteChatCommand.ExecuteAsync(parent);
            Assert.True(env.Main.IsSubChatDeleteDialogOpen);
            Assert.Contains("Main task", env.Main.SubChatDeleteMessage);
            Assert.Contains(parent, env.Store.Data.Chats);
            Assert.Contains(child1, env.Store.Data.Chats);

            // A sub-chat started meanwhile (from a phone, say) isn't taken by a confirmation that didn't name it:
            // confirming asks again, naming the family as it is now.
            var startedSince = (await env.Main.AddSubChatAsync(parent))!;
            await env.Main.ConfirmDeleteSubChatsCommand.ExecuteAsync(null);
            Assert.True(env.Main.IsSubChatDeleteDialogOpen);
            Assert.Contains("2 sub-chats", env.Main.SubChatDeleteMessage);
            Assert.Contains(startedSince, env.Store.Data.Chats);

            // Confirming deletes the parent and both sub-chats.
            await env.Main.ConfirmDeleteSubChatsCommand.ExecuteAsync(null);
            Assert.False(env.Main.IsSubChatDeleteDialogOpen);
            Assert.Empty(env.Store.Data.Chats);
            Assert.Contains(parent.Id, deletedIds);
            Assert.Contains(child1.Id, deletedIds);
            Assert.Contains(startedSince.Id, deletedIds);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task NeedsWorktreeDeleteConfirmation_TreatsFamilySharedWorktreeAsExclusiveToDeleteFamily()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var tempWorktree = Path.Combine(Path.GetTempPath(), "Lumi-subchat-wt-" + Guid.NewGuid().ToString("N")[..8]);
            var otherWorktree = tempWorktree + "-other";
            Directory.CreateDirectory(tempWorktree);
            Directory.CreateDirectory(otherWorktree);
            try
            {
                var parent = new Chat { Title = "Parent", WorktreePath = tempWorktree };
                var child = new Chat { Title = "Child", ParentChatId = parent.Id, WorktreePath = tempWorktree };
                var data = CreateData(parent, child);

                using var env = new DisposableMainEnv(CreateMainEnvironment(data));

                // Deleting just the child leaves parent using the worktree -> no worktree delete prompt.
                Assert.False(env.Main.NeedsWorktreeDeleteConfirmation(child));

                // Deleting the parent deletes the child too, so nobody outside the family uses the worktree -> prompt!
                Assert.True(env.Main.NeedsWorktreeDeleteConfirmation(parent));

                // A family working in two worktrees keeps them: the prompt asks about "the git worktree".
                child.WorktreePath = otherWorktree;
                Assert.False(env.Main.NeedsWorktreeDeleteConfirmation(parent));
            }
            finally
            {
                foreach (var worktree in new[] { tempWorktree, otherWorktree })
                {
                    if (Directory.Exists(worktree))
                        Directory.Delete(worktree, recursive: true);
                }
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PromoteSubChat_DetachesToTopLevel_AndMoveParentMovesChildren()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Loc.Load("en");
            var projectA = new Project { Name = "Project A" };
            var projectB = new Project { Name = "Project B" };
            var parent = new Chat { Title = "Parent", ProjectId = projectA.Id };
            var child1 = new Chat { Title = "Child 1", ParentChatId = parent.Id, ProjectId = projectA.Id };
            var child2 = new Chat { Title = "Child 2", ParentChatId = parent.Id, ProjectId = projectA.Id };
            var data = CreateData(parent, child1, child2);
            data.Projects.Add(projectA);
            data.Projects.Add(projectB);

            using var env = new DisposableMainEnv(CreateMainEnvironment(data));

            // Pinning a sub-chat is ignored.
            env.Main.ToggleChatPinCommand.Execute(child1);
            Assert.False(child1.IsPinned);

            // A family moves together: while a send is reserved for a sub-chat, its parent stays put too.
            using (env.Main.ChatVM.TryReserveExternalSend(child2.Id))
            {
                env.Main.AssignChatToProjectCommand.Execute(new object[] { parent, projectB });
                Assert.Equal(projectA.Id, parent.ProjectId);
                Assert.Equal(projectA.Id, child2.ProjectId);
            }

            // Moving parent to Project B moves its sub-chats with it.
            env.Main.AssignChatToProjectCommand.Execute(new object[] { parent, projectB });
            Assert.Equal(projectB.Id, parent.ProjectId);
            Assert.Equal(projectB.Id, child1.ProjectId);
            Assert.Equal(projectB.Id, child2.ProjectId);

            // Promoting child1 detaches it to top level.
            env.Main.PromoteSubChatCommand.Execute(child1);
            Assert.Null(child1.ParentChatId);
            Assert.False(child1.IsSubChat);
            Assert.Equal(1, parent.SubChatCount);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task UnsentSubChat_StaysInItsFamily_WhenTheSidebarSwitchesProjects()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var projectA = new Project { Name = "Project A" };
            var projectB = new Project { Name = "Project B" };
            var parent = new Chat { Title = "Parent", ProjectId = projectA.Id };
            var data = CreateData(parent);
            data.Projects.Add(projectA);
            data.Projects.Add(projectB);

            using var env = new DisposableMainEnv(CreateMainEnvironment(data));
            var subChat = await env.Main.CreateSubChatAsync(parent);

            // The sidebar's filter takes a new chat's draft along into its project, but an unsent sub-chat is no draft.
            env.Main.SelectProjectFilterCommand.Execute(projectB);
            Assert.Equal(projectA.Id, subChat!.ProjectId);
            Assert.Equal(parent.Id, subChat.ParentChatId);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ComposerProjectChange_MovesTheFamily_AndASubChatMovedAloneLeavesIt()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var projectA = new Project { Name = "Project A" };
            var projectB = new Project { Name = "Project B" };
            var parent = new Chat { Title = "Parent", ProjectId = projectA.Id };
            var child = new Chat { Title = "Child", ParentChatId = parent.Id, ProjectId = projectA.Id };
            var data = CreateData(parent, child);
            data.Projects.Add(projectA);
            data.Projects.Add(projectB);

            using var env = new DisposableMainEnv(CreateMainEnvironment(data));

            // Choosing another project in the open parent's composer takes its sub-chat along.
            await env.Main.OpenChatCommand.ExecuteAsync(parent);
            env.Main.ChatVM.SetProjectId(projectB.Id);
            Assert.Equal(projectB.Id, child.ProjectId);
            Assert.Equal(parent.Id, child.ParentChatId);

            // So does a phone's send that changes the project.
            var phone = new RemoteCommandRouter(env.Store, env.Main, (_, _, _, _, _, _) => Task.FromResult<string?>(null));
            var sent = await phone.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("chatId", parent.Id.ToString())
                    .With("message", "Back to A")
                    .With("projectId", projectA.Id.ToString()),
                CancellationToken.None);
            Assert.True(sent.Ok, sent.Error);
            Assert.Equal(projectA.Id, parent.ProjectId);
            Assert.Equal(projectA.Id, child.ProjectId);

            // A sub-chat moved on its own leaves its parent for the top level.
            await env.Main.OpenChatCommand.ExecuteAsync(child);
            env.Main.ChatVM.SetProjectId(projectB.Id);
            Assert.Null(child.ParentChatId);
            Assert.Equal(projectA.Id, parent.ProjectId);
            Assert.False(parent.HasSubChats);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Phone_StartsSubChatsInTheFamily_MovesOneUp_CannotPinOne_AndDeletesOnlyAFamilyItCounted()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var project = new Project { Name = "Lumi" };
            var parent = new Chat { Title = "Feature design", ProjectId = project.Id, LastModelUsed = "gpt-5.5" };
            var other = new Chat { Title = "Elsewhere" };
            var companion = new Chat { Title = "My Lumi", IsCompanion = true };
            var data = CreateData(parent, other, companion);
            data.Projects.Add(project);
            using var env = new DisposableMainEnv(CreateMainEnvironment(data));
            await env.Main.OpenChatByIdAsync(other.Id);
            var phone = new RemoteCommandRouter(env.Store, env.Main);
            // What phones hear of a chat's row changing in place.
            var told = new List<Guid>();
            env.Main.ChatActivityOrReadStateChanged += told.Add;
            Task<RemoteCommandResult> Run(string action, Chat chat, params (string Key, string Value)[] arguments)
            {
                var command = new RemoteCommand(action).With("chatId", chat.Id.ToString());
                foreach (var (key, value) in arguments)
                    command.With(key, value);
                return phone.ExecuteAsync(command, CancellationToken.None);
            }

            // A sub-chat starts in the parent's family and context, and the PC stays where it was.
            var created = await Run(RemoteProtocol.Actions.CreateSubChat, parent);
            Assert.True(created.Ok, created.Error);
            var first = env.Store.FindChat(created.ChatId)!;
            Assert.Equal(parent.Id, first.ParentChatId);
            Assert.Equal(project.Id, first.ProjectId);
            Assert.Equal("gpt-5.5", first.LastModelUsed);
            Assert.Empty(first.Messages);
            Assert.Equal(other.Id, env.Main.ActiveChatId);
            // Other phones list it at once, under its parent, though nothing opened it or wrote to it.
            Assert.Contains(first.Id, told);

            // From a sub-chat, one starts beside it, under the same parent. My Lumi has none.
            var sibling = env.Store.FindChat((await Run(RemoteProtocol.Actions.CreateSubChat, first)).ChatId)!;
            Assert.Equal(parent.Id, sibling.ParentChatId);
            Assert.False((await Run(RemoteProtocol.Actions.CreateSubChat, companion)).Ok);
            Assert.Equal(2, env.Store.GetSubChats(parent.Id).Count);
            // A sub-chat whose parent is gone, as while its family is deleted, starts none rather than becoming a parent.
            var orphan = new Chat { Title = "Leaving", ParentChatId = Guid.NewGuid() };
            env.Store.Data.Chats.Add(orphan);
            Assert.False((await Run(RemoteProtocol.Actions.CreateSubChat, orphan)).Ok);
            Assert.Empty(env.Store.GetSubChats(orphan.Id));
            env.Store.Data.Chats.Remove(orphan);

            // A sub-chat stays under its parent: a phone from before sub-chats can't pin one.
            var pin = await Run(RemoteProtocol.Actions.PinChat, first, ("pinned", "true"));
            Assert.False(pin.Ok);
            Assert.Equal(Loc.Remote_SubChatPinBlocked, pin.Error);
            Assert.False(first.IsPinned);

            told.Clear();
            Assert.True((await Run(RemoteProtocol.Actions.PromoteSubChat, first)).Ok);
            Assert.Null(first.ParentChatId);
            Assert.Contains(first.Id, told);

            // A parent goes with its sub-chats only when the phone counted them, as many as there are now.
            var uncounted = await Run(RemoteProtocol.Actions.DeleteChat, parent);
            Assert.Equal(Loc.Remote_SubChatsDeleteBlocked, uncounted.Error);
            var stale = await Run(RemoteProtocol.Actions.DeleteChat, parent, ("subChatCount", "2"));
            Assert.Equal(Loc.Remote_SubChatsChangedDeleteBlocked, stale.Error);
            // It says how many there are now, so the phone can ask again for exactly those.
            Assert.Equal(1, stale.SubChatCount);
            // A count that changed to none is refused too: the confirmation said a sub-chat goes with it.
            var noneLeft = await Run(RemoteProtocol.Actions.DeleteChat, other, ("subChatCount", "1"));
            Assert.Equal(Loc.Remote_SubChatsChangedDeleteBlocked, noneLeft.Error);
            Assert.Equal(0, noneLeft.SubChatCount);
            Assert.Contains(other, env.Store.Data.Chats);
            Assert.Contains(parent, env.Store.Data.Chats);
            Assert.Contains(sibling, env.Store.Data.Chats);

            var deleted = await Run(RemoteProtocol.Actions.DeleteChat, parent, ("subChatCount", "1"));
            Assert.True(deleted.Ok, deleted.Error);
            Assert.DoesNotContain(parent, env.Store.Data.Chats);
            Assert.DoesNotContain(sibling, env.Store.Data.Chats);
            Assert.Contains(first, env.Store.Data.Chats);
            // The phone lets go of exactly the chats the PC deleted.
            Assert.Equal([parent.Id, sibling.Id], deleted.RemovedChatIds);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PhoneChatPages_ListFamiliesWholeAsTheSidebarDoes_NamingParents_WhileSearchListsChatsAlone()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Loc.Load("en");
            // Midday, so whenever the test runs, what is meant to be today is today.
            var now = new DateTimeOffset(DateTime.Today.AddHours(12));
            // On its own the parent is days old; its busy sub-chat brings the family into Today.
            var parent = new Chat { Title = "Quiet parent", UpdatedAt = now.AddDays(-3) };
            var busy = new Chat { Title = "Busy sub", ParentChatId = parent.Id, UpdatedAt = now };
            var older = new Chat { Title = "Older sub", ParentChatId = parent.Id, UpdatedAt = now.AddDays(-2) };
            var recent = new Chat { Title = "Recent", UpdatedAt = now.AddMinutes(-1) };
            using var env = new DisposableMainEnv(CreateMainEnvironment(CreateData(recent, older, parent, busy)));
            List<string> Titles(RemoteChatPage page) => [.. page.Groups.SelectMany(group => group.Chats).Select(chat => chat.Title)];

            var page = RemoteProjector.BuildChatPage(env.Store, env.Main, 0, 50, null, null);
            var today = Assert.Single(page.Groups);
            Assert.Equal(Loc.ChatGroup_Today, today.Label);
            Assert.Equal(["Quiet parent", "Busy sub", "Older sub", "Recent"], Titles(page));
            Assert.Equal(2, today.Chats[0].SubChatCount);
            Assert.Null(today.Chats[0].ParentChatId);
            Assert.All(today.Chats.Skip(1).Take(2), sub =>
            {
                Assert.Equal(parent.Id, sub.ParentChatId);
                Assert.Equal("Quiet parent", sub.ParentChatTitle);
            });
            Assert.Null(today.Chats[3].ParentChatId);

            // A page that would end inside a family takes the rest of it, and the next page goes on after it.
            var first = RemoteProjector.BuildChatPage(env.Store, env.Main, 0, 2, null, null);
            Assert.Equal(["Quiet parent", "Busy sub", "Older sub"], Titles(first));
            Assert.True(first.HasMore);
            var rest = RemoteProjector.BuildChatPage(env.Store, env.Main, 3, 2, null, null);
            Assert.Equal(["Recent"], Titles(rest));
            Assert.False(rest.HasMore);

            // Search lists matches alone, each where its own activity puts it, naming its parent.
            var search = RemoteProjector.BuildChatPage(env.Store, env.Main, 0, 50, "sub", null);
            Assert.Equal(["Busy sub", "Older sub"], Titles(search));
            Assert.Equal([Loc.ChatGroup_Today, Loc.ChatGroup_Previous7Days], search.Groups.Select(group => group.Label));
            Assert.All(search.Groups.SelectMany(group => group.Chats), sub => Assert.Equal(parent.Id, sub.ParentChatId));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Orchestration_CreateSubChat_LinksParent_InheritsProject_AndNestsUnderTheRootParent()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var project = new Project { Name = "Lumi" };
            var agent = new LumiAgent { Name = "Reviewer" };
            var parent = new Chat
            {
                Title = "Feature design",
                ProjectId = project.Id,
                AgentId = agent.Id,
                LastModelUsed = "parent-model",
                LastReasoningEffortUsed = "high"
            };
            var companion = new Chat { Title = "My Lumi", IsCompanion = true };
            var data = CreateData(parent, companion);
            data.Projects.Add(project);
            data.Agents.Add(agent);

            var store = new DataStore(data);
            var registry = new ChatSurfaceRegistry();
            using var sessionStore = new ChatSessionStore(
                store,
                TestCopilot.Shared,
                registry,
                static (surface, chat) =>
                {
                    surface.CurrentChat = chat;
                    return Task.CompletedTask;
                });

            Chat? capturedTarget = null;
            using var service = new ChatOrchestrationService(
                store,
                registry,
                sessionStore,
                sendOverride: (_, chat, _, _, _, _, _, _) =>
                {
                    capturedTarget = chat;
                    return Task.CompletedTask;
                });

            var output = await service.ManageChatsAsync(
                action: "create",
                title: "Write unit tests",
                message: "Cover the caching layer",
                sourceChatId: parent.Id,
                subChat: true,
                wait: true);

            Assert.Contains("Created sub-chat \"Write unit tests\"", output);
            Assert.NotNull(capturedTarget);
            Assert.Equal(parent.Id, capturedTarget!.ParentChatId);
            Assert.Equal(project.Id, capturedTarget.ProjectId);
            // It continues with the parent's agent and model, as one started from the sidebar does.
            Assert.Contains("with Lumi \"Reviewer\"", output);
            Assert.Equal(agent.Id, capturedTarget.AgentId);
            Assert.Equal("parent-model", capturedTarget.LastModelUsed);
            Assert.Equal("high", capturedTarget.LastReasoningEffortUsed);

            // Nesting from a sub-chat resolves to the root parent (1 level max); a model given wins.
            var siblingOutput = await service.ManageChatsAsync(
                action: "create",
                title: "Write docs",
                model: "other-model",
                sourceChatId: capturedTarget.Id,
                subChat: true);
            Assert.Contains($"under \"{parent.Title}\"", siblingOutput);
            var sibling = store.Data.Chats.Single(c => c.Title == "Write docs");
            Assert.Equal(parent.Id, sibling.ParentChatId);
            Assert.Equal("other-model", sibling.LastModelUsed);
            Assert.Equal(agent.Id, sibling.AgentId);

            // List metadata identifies sub-chat relationship and parent count.
            var listOutput = await service.ManageChatsAsync(action: "list");
            Assert.Contains($"sub-chat of \"{parent.Title}\"", listOutput);
            Assert.Contains("2 sub-chats", listOutput);

            // Sub-chats under My Lumi are rejected cleanly.
            var companionResult = await service.ManageChatsAsync(
                action: "create",
                title: "Should fail",
                sourceChatId: companion.Id,
                subChat: true);
            Assert.Contains("not supported under My Lumi", companionResult);

            // Pinning a sub-chat via manage_chats is rejected cleanly.
            var pinResult = await service.ManageChatsAsync(
                action: "pin",
                identifier: capturedTarget.Id.ToString());
            Assert.Contains("Pin the parent chat instead", pinResult);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ExternalSend_ASubChatsFirstMessage_BringsItsParent_BesideItsOwnReferences_OnlyOnce()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            var parent = new Chat { Title = "Feature design" };
            var budget = new Chat { Title = "Budget" };
            var fromPhone = new Chat { Title = "New Sub-Chat", ParentChatId = parent.Id };
            var namingItsParent = new Chat { Title = "New Sub-Chat", ParentChatId = parent.Id };
            var started = new Chat
            {
                Title = "Started",
                ParentChatId = parent.Id,
                Messages = [new ChatMessage { Role = "user", Content = "Earlier" }],
                MessageCount = 1
            };
            var store = new DataStore(CreateData(parent, budget, fromPhone, namingItsParent, started));

            // A phone's own reference comes along, after the parent the sub-chat continues.
            var references = await SendAndReadReferencesAsync(store, fromPhone, "Weigh #[Budget] too",
                [new ChatReference { ChatId = budget.Id, Title = budget.Title, InlineText = "#[Budget]" }]);
            Assert.NotNull(references);
            Assert.Equal([parent.Id, budget.Id], references.Select(reference => reference.ChatId));
            Assert.Equal(parent.Title, references[0].Title);

            // A message that names the parent itself keeps its own reference, without a second one, and reads it
            // first, so a long chat named before it can't take all the room referenced transcripts get.
            references = await SendAndReadReferencesAsync(store, namingItsParent, "Weigh #[Budget] against #[Feature design]",
            [
                new ChatReference { ChatId = budget.Id, Title = budget.Title, InlineText = "#[Budget]" },
                new ChatReference { ChatId = parent.Id, Title = parent.Title, InlineText = "#[Feature design]" }
            ]);
            Assert.NotNull(references);
            Assert.Equal([parent.Id, budget.Id], references.Select(reference => reference.ChatId));
            Assert.Equal("#[Feature design]", references[0].InlineText);

            // A sub-chat that has started brings nothing on its own.
            Assert.Null(await SendAndReadReferencesAsync(store, started, "Next step", null));
        }, CancellationToken.None);

        // Sends as a phone does, and reads the message's chats once it is taken, before any model request.
        static async Task<List<ChatReference>?> SendAndReadReferencesAsync(
            DataStore store, Chat chat, string prompt, List<ChatReference>? references)
        {
            using var viewModel = new ChatViewModel(store, TestCopilot.Shared) { CurrentChat = chat };
            using var cancellation = new CancellationTokenSource();
            List<ChatReference>? taken = null;
            try
            {
                await viewModel.SendExternalMessageAsync(
                    chat, prompt, "Lumi Mobile", cancellation.Token,
                    onAccepted: () =>
                    {
                        taken = chat.Messages.Last(message => message.Role == "user").ReferencedChats;
                        cancellation.Cancel();
                    },
                    remoteDeviceId: "phone",
                    remoteRequestId: Guid.NewGuid().ToString("N"),
                    referencedChats: references);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }

            return taken;
        }
    }

    private sealed class DisposableMainEnv : IDisposable
    {
        public DataStore Store { get; }
        public ChatSurfaceRegistry Registry { get; }
        public ChatSessionStore SessionStore { get; }
        public MainViewModel Main { get; }

        public DisposableMainEnv((DataStore Store, ChatSurfaceRegistry Registry, ChatSessionStore SessionStore, MainViewModel Main) env)
        {
            Store = env.Store;
            Registry = env.Registry;
            SessionStore = env.SessionStore;
            Main = env.Main;
        }

        public void Dispose()
        {
            Main.Dispose();
            SessionStore.Dispose();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
