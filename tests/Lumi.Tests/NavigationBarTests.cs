using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Transformation;
using Avalonia.Rendering.Composition;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Views.Controls;
using Lumi.UI;
using Lumi.Converters;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views;
using StrataTheme.Animation;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// The bar names five places: Chats, Library, Jobs, Customize and Settings. Projects are set up in
/// Customize and Memories is a Settings page, so each lights the place it belongs to.
/// </summary>
[Collection("Headless UI")]
public sealed class NavigationBarTests
{
    private static readonly string[] Places = ["NavChat", "NavLibrary", "NavJobs", "NavCustomize", "NavSettings"];

    private static MainViewModel CreateMainViewModel(AppData data, string? skillsDirectory = null)
    {
        Loc.Load("en");
        data.Settings.IsOnboarded = true;
        data.Settings.AutoSaveChats = false;
        data.Settings.EnableMemoryAutoSave = false;
        return new MainViewModel(
            skillsDirectory is null ? new DataStore(data) : new DataStore(data, skillsDirectory),
            TestCopilot.Shared,
            new UpdateService(),
            startBackgroundJobs: false,
            initializeCopilotOnStartup: false);
    }

    [Fact]
    public void Jobs_OpensOnTheJobAWakeNamed_AndKeepsEditsWhenAlreadyOpen()
    {
        var chat = new Chat { Title = "Pull requests" };
        var first = Job("A first watcher", chat.Id);
        var second = Job("B second watcher", chat.Id);
        using var vm = CreateMainViewModel(new AppData { Chats = [chat], BackgroundJobs = [first, second] });

        vm.ShowAutomations(second.Id);
        Assert.Equal(1, vm.SelectedNavIndex);
        Assert.Same(second, vm.JobsVM.SelectedJob);

        // Asked again from a detached chat window while Jobs is open: edits in progress stay.
        vm.JobsVM.EditName = "Unsaved name";
        vm.ShowAutomations();
        vm.ShowAutomations(second.Id);
        Assert.Same(second, vm.JobsVM.SelectedJob);
        Assert.Equal("Unsaved name", vm.JobsVM.EditName);

        vm.ShowAutomations(first.Id);
        Assert.Same(first, vm.JobsVM.SelectedJob);
        Assert.Equal("A first watcher", vm.JobsVM.EditName);

        static BackgroundJob Job(string name, Guid chatId) => new()
        {
            Name = name, ChatId = chatId, Prompt = "Check something.",
            TriggerType = BackgroundJobTriggerTypes.Time, ScheduleType = BackgroundJobScheduleTypes.Interval,
        };
    }

    [Fact]
    public void Settings_ReopensMemories_WhenItWasTheLastSettingsPage()
    {
        using var vm = CreateMainViewModel(new AppData());

        // Choosing a Settings page while elsewhere does not navigate.
        vm.SettingsVM.SelectedPageIndex = SettingsViewModel.MemoriesPageIndex;
        Assert.Equal(0, vm.SelectedNavIndex);

        vm.OpenSettingsCommand.Execute(null);
        Assert.Equal(MainViewModel.MemoriesNavIndex, vm.SelectedNavIndex);

        // Another page from the Settings list returns to Settings; Memories in the list opens its page.
        vm.SettingsVM.SelectedPageIndex = 3;
        Assert.Equal(7, vm.SelectedNavIndex);
        vm.SettingsVM.SelectedPageIndex = SettingsViewModel.MemoriesPageIndex;
        Assert.Equal(MainViewModel.MemoriesNavIndex, vm.SelectedNavIndex);

        // Every route to Settings lands on Memories while it was the page used last.
        vm.SelectedNavIndex = 0;
        vm.SetNavCommand.Execute("7");
        Assert.Equal(MainViewModel.MemoriesNavIndex, vm.SelectedNavIndex);
        vm.SelectedNavIndex = 0;
        vm.SelectedNavIndex = 7;
        Assert.Equal(MainViewModel.MemoriesNavIndex, vm.SelectedNavIndex);
        Assert.Equal(MainViewModel.MemoriesNavIndex, MainWindow.PageForNavButton(vm, MainWindow.NavSettingsButton));

        // Opening Memories directly (search, the debug bridge) selects it in the Settings list too.
        vm.SettingsVM.SelectedPageIndex = 0;
        Assert.Equal(7, vm.SelectedNavIndex);
        Assert.Equal(7, MainWindow.PageForNavButton(vm, MainWindow.NavSettingsButton));
        vm.SelectedNavIndex = 0;
        vm.SelectedNavIndex = MainViewModel.MemoriesNavIndex;
        Assert.Equal(SettingsViewModel.MemoriesPageIndex, vm.SettingsVM.SelectedPageIndex);
        Assert.Equal(MainViewModel.MemoriesNavIndex, vm.SelectedNavIndex);
    }

    [Fact]
    public void SettingsList_ShowsMemoriesUnderProfile_AndMapsEveryRowToItsPage()
    {
        var converter = SettingsSidebarPositionConverter.Instance;
        int Row(int page) => (int)converter.Convert(page, typeof(int), null, CultureInfo.InvariantCulture)!;
        int Page(int row) => (int)converter.ConvertBack(row, typeof(int), null, CultureInfo.InvariantCulture)!;

        Assert.Equal(0, Row(0));
        Assert.Equal(1, Row(SettingsViewModel.MemoriesPageIndex));
        Assert.Equal(2, Row(1));
        // Permissions follows Chat, AI Features follows AI & Models; About stays the last row.
        Assert.Equal(Row(4) + 1, Row(SettingsViewModel.PermissionsPageIndex));
        Assert.Equal(Row(SettingsViewModel.AiModelsPageIndex) + 1, Row(SettingsViewModel.AiFeaturesPageIndex));
        var lastPage = SettingsViewModel.AiFeaturesPageIndex;
        Assert.Equal(lastPage, Row(SettingsViewModel.AboutPageIndex));

        var rows = Enumerable.Range(0, lastPage + 1).Select(Row).ToList();
        Assert.Equal(rows.Count, rows.Distinct().Count());
        foreach (var page in Enumerable.Range(0, lastPage + 1))
            Assert.Equal(page, Page(Row(page)));

        Assert.Equal(-1, Page(-1));
        Assert.Equal(-1, Row(-1));
    }

    [Fact]
    public void ProjectSwitcher_CreatesEditsAndManagesProjects()
    {
        var project = new Project { Name = "Lumi" };
        var other = new Project { Name = "Strata" };
        using var vm = CreateMainViewModel(new AppData { Projects = [project, other] });

        // A project's gear in the switcher opens it in Customize → Projects, without switching the
        // chat list to it.
        vm.SelectProjectFilterCommand.Execute(project);
        vm.EditProjectCommand.Execute(other);
        Assert.Equal(2, vm.SelectedNavIndex);
        Assert.Same(other, vm.ProjectsVM.SelectedProject);
        Assert.Equal(project.Id, vm.SelectedProjectFilter);
        Assert.Equal(MainWindow.NavCustomizeButton, MainWindow.NavButtonForPage(vm.SelectedNavIndex));
        Assert.True(vm.IsProjectsSection);

        // Choosing the open section's row again returns to every project.
        vm.OpenCustomizeSectionCommand.Execute("2");
        Assert.Null(vm.ProjectsVM.SelectedProject);
        Assert.False(vm.ProjectsVM.IsEditing);

        vm.SelectedNavIndex = 0;
        vm.ManageProjectsCommand.Execute(null);
        Assert.Equal(2, vm.SelectedNavIndex);
        Assert.Null(vm.ProjectsVM.SelectedProject);
        Assert.False(vm.ProjectsVM.IsEditing);

        vm.SelectedNavIndex = 0;
        vm.NewProjectFromSwitcherCommand.Execute(null);
        Assert.Equal(2, vm.SelectedNavIndex);
        Assert.Null(vm.ProjectsVM.SelectedProject);
        Assert.True(vm.ProjectsVM.IsEditing);

        vm.ClearProjectFilterCommand.Execute(null);
        Assert.Null(vm.SelectedProjectFilter);
    }

    [Theory]
    [InlineData("en", 280, 1160)]
    [InlineData("he", 240, 720)]
    [InlineData("ru", 280, 1160)]
    public async Task ProjectShelf_CombinesTagsStatusAndProject_WithoutOpeningAResult(
        string language, int sidebarWidth, int windowWidth)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var work = new Project { Name = "A long project name for a narrow sidebar" };
            var tag = new ChatTag { Name = "Review" };
            var bug = new ChatTag { Name = "Bug" };
            var reply = new Chat { Title = "New reply", ProjectId = work.Id, TagId = tag.Id, HasUnreadMessages = true };
            var bugReply = new Chat { Title = "Fix ready", ProjectId = work.Id, TagId = bug.Id, HasUnreadMessages = true };
            var other = new Chat { Title = "Outside the project", TagId = tag.Id, IsRunning = true };
            var data = new AppData
            {
                Projects = [work], ChatTags = [tag, bug], Chats = [reply, bugReply, other, new Chat { ProjectId = work.Id }],
                Settings = new UserSettings { SidebarWidth = sidebarWidth, WindowWidth = windowWidth, WindowHeight = 540, ShowAnimations = false }
            };
            using var vm = CreateMainViewModel(data);
            Loc.Load(language);
            var window = new MainWindow
            {
                DataContext = vm, Width = windowWidth, Height = 540,
                FlowDirection = Loc.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight
            };
            window.Show();
            try
            {
                T Find<T>(string name) where T : Control => window.FindControl<T>(name)
                    ?? window.FindControl<ChatFilterShelf>("ProjectSwitchRevealHost")!.Choices.FindControl<T>(name)!;
                Point Center(Control c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value;
                async Task Settle()
                {
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    window.UpdateLayout();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                }
                async Task Click(Control control)
                {
                    var at = Center(control);
                    window.MouseDown(at, MouseButton.Left);
                    window.MouseUp(at, MouseButton.Left);
                    await Settle();
                }

                vm.ChatVM.PromptText = "Unsent";
                await Settle();
                var trigger = Find<Button>("ProjectSwitchButton");
                var shelf = Find<Border>("ProjectSwitchRevealHost");
                var search = Find<TextBox>("ProjectFilterSearchBox");
                var statuses = Find<UniformGrid>("ShelfStatusFilters");
                var tags = Find<WrapPanel>("ShelfTagFilters");
                ToggleButton Tag(ChatTag choice) => tags.Children.OfType<ToggleButton>().Single(b => b.Tag is ChatFilterOption option && option.Id == choice.Id);
                ToggleButton Status(ChatFilterStatus status) =>
                    statuses.Children.OfType<ToggleButton>().Single(b => b.Tag is ChatFilterOption option && option.Kind.ToString() == status.ToString());

                window.MouseDown(Center(trigger), MouseButton.Left);
                await Settle();
                Assert.True(shelf.IsEffectivelyVisible);
                foreach (var status in Enum.GetValues<ChatFilterStatus>())
                {
                    var label = Assert.Single(Status(status).GetVisualDescendants().OfType<TextBlock>(),
                        t => t.Classes.Contains("filter-name"));
                    Assert.Equal(ChatListFilter.Label(status), label.Text);
                    Assert.DoesNotContain(label.TextLayout.TextLines, line => line.HasCollapsed);
                }
                var tagPoint = Center(Tag(tag));
                window.MouseMove(tagPoint);
                await Settle();
                var rows = Find<ItemsControl>("ProjectChatPreview").Items.Cast<ProjectChatPreviewRow>().ToArray();
                Assert.Equal(2, rows.Length);
                Assert.Contains(rows, row => row.Chat == reply && row.ProjectName == work.Name);
                Assert.False(vm.HasChatFilters);
                window.MouseUp(tagPoint, MouseButton.Left);
                await Settle();
                Assert.False(shelf.IsVisible);
                Assert.Equal(tag.Name, Find<TextBlock>("ProjectSwitchTitleText").Text);

                await Click(trigger);
                await Click(Tag(bug));
                Assert.True(Tag(tag).IsChecked);
                Assert.True(Tag(bug).IsChecked);
                Assert.Equal(3, vm.ChatGroups.Sum(g => g.Chats.Count));
                Assert.Equal(2, vm.GetChatFilterCounts().Projects[work.Id]);
                Assert.Equal(2, vm.GetChatFilterCounts().Statuses[ChatFilterStatus.Unread]);
                Assert.StartsWith(tag.Name, Find<TextBlock>("ProjectSwitchTitleText").Text);
                await Click(Status(ChatFilterStatus.Unread));
                Assert.True(shelf.IsVisible);
                var replies = vm.ChatGroups.SelectMany(g => g.Chats).ToArray();
                Assert.Equal(2, replies.Length);
                Assert.Contains(reply, replies);
                Assert.Contains(bugReply, replies);
                Assert.True(Status(ChatFilterStatus.Unread).IsChecked);
                await Click(Find<ItemsControl>("ProjectFilterResults").GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Tag is ChatFilterOption { Kind: ChatFilterKind.Project }));
                Assert.Equal(work.Id, vm.SelectedProjectFilter);
                Assert.Equal("+3", Find<TextBlock>("ChatFilterMore").Text);
                Assert.True(reply.HasUnreadMessages);
                Assert.True(bugReply.HasUnreadMessages);
                Assert.Null(vm.ActiveChatId);
                Assert.Equal("Unsent", vm.ChatVM.PromptText);

                await Click(trigger);
                await Click(Tag(bug));
                Assert.True(Tag(tag).IsChecked);
                Assert.False(Tag(bug).IsChecked);
                Assert.Same(reply, Assert.Single(vm.ChatGroups.SelectMany(g => g.Chats)));
                Assert.True(await vm.TryNavigateHistoryAsync(-1));
                await Settle();
                Assert.Equal(new[] { tag, bug }, vm.FilterTags);
                Assert.True(Tag(bug).IsChecked);
                Assert.True(await vm.TryNavigateHistoryAsync(1));
                await Settle();
                Assert.Same(tag, Assert.Single(vm.FilterTags));
                await Click(Status(ChatFilterStatus.Working));
                Assert.True(Find<StackPanel>("ChatFilterEmpty").IsEffectivelyVisible);
                Assert.False(Status(ChatFilterStatus.Unread).IsChecked);
                reply.IsRunning = true;
                await Settle();
                Assert.False(vm.ShowChatFilterEmpty);
                Assert.Same(reply, Assert.Single(vm.ChatGroups.SelectMany(g => g.Chats)));
                Assert.Contains(Status(ChatFilterStatus.Working).GetVisualDescendants().OfType<TextBlock>(),
                    t => t.Classes.Contains("filter-count") && t.Text == "1");
                await Click(Find<Button>("ClearProjectFilterButton"));
                Assert.False(vm.HasChatFilters);
                Assert.Equal(work.Id, vm.SelectedProjectFilter);

                await Click(trigger);
                search.Text = "review";
                search.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = search });
                await Settle();
                Assert.Same(tag, Assert.Single(vm.FilterTags));
                Assert.Same(reply, Assert.Single(vm.ChatGroups.SelectMany(g => g.Chats)));
                await Click(trigger);
                await Click(Tag(tag));
                Assert.False(vm.HasChatFilters);
                Assert.Equal(3, vm.ChatGroups.Sum(g => g.Chats.Count));
                await Click(Tag(tag));
                Assert.True(Find<Button>("ShelfClearAllButton").Focus(NavigationMethod.Tab));
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                await Settle();
                Assert.False(shelf.IsVisible);
                Assert.False(vm.HasChatFilters);
                Assert.Null(vm.SelectedProjectFilter);
                Assert.Equal(4, vm.ChatGroups.Sum(g => g.Chats.Count));
            }
            finally
            {
                window.Close();
                Loc.Load("en");
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ProjectShelf_FiltersBeforePaging_AndGroupsMatchingFamiliesByPriority()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var tag = new ChatTag { Name = "Review" };
            var bug = new ChatTag { Name = "Bug" };
            var pinned = new Chat { IsPinned = true, TagId = tag.Id };
            var parent = new Chat { TagId = tag.Id, IsSubChatsFolded = true };
            var child = new Chat { ParentChatId = parent.Id, IsAwaitingApproval = true };
            var paused = new Chat { TagId = tag.Id, IsPaused = true };
            var background = new Chat { IsSessionActive = true };
            var unread = new Chat { HasUnreadMessages = true, UpdatedAt = DateTimeOffset.UnixEpoch, TagId = tag.Id };
            var form = new Chat { HasUnreadMessages = true, ReplyAwaitsInput = true, TagId = bug.Id };
            var data = new AppData
            {
                ChatTags = [tag, bug],
                Chats = [pinned, parent, child, paused, background, unread, form, new Chat { IsCompanion = true },
                    .. Enumerable.Range(0, 60).Select(i => new Chat { Title = $"Chat {i}" })]
            };
            using var vm = CreateMainViewModel(data);
            Assert.True(vm.HasMoreChats);
            Assert.DoesNotContain(unread, vm.ChatGroups.SelectMany(g => g.Chats));
            vm.ChatListGroupByStatus = true;
            Assert.True(AppDataSnapshotFactory.CreateIndexSnapshot(data).Settings.ChatListGroupByStatus);
            Assert.Equal(new[] { Loc.ChatGroup_Pinned, "Needs you", "Working", "Unread", "Read" },
                vm.ChatGroups.Select(g => g.Label));
            Assert.Contains(parent, vm.ChatGroups[1].Chats);
            Assert.DoesNotContain(child, vm.ChatGroups[1].Chats);
            Assert.Same(unread, Assert.Single(vm.ChatGroups[3].Chats));
            var counts = vm.GetChatFilterCounts();
            Assert.Equal(2, counts.Statuses[ChatFilterStatus.NeedsYou]);
            Assert.Equal(2, counts.Statuses[ChatFilterStatus.Working]);
            Assert.Equal(62, counts.Statuses[ChatFilterStatus.Read]);

            // A tagged parent and a waiting child aren't a tagged waiting chat.
            vm.SetChatFilter(new([tag.Id], ChatFilterStatus.NeedsYou));
            Assert.True(vm.ShowChatFilterEmpty);
            Assert.False(vm.HasMoreChats);
            Assert.Equal(1, vm.GetChatFilterCounts().Statuses[ChatFilterStatus.Unread]);
            await vm.ChatTagsVM.AssignTagCommand.ExecuteAsync(new ChatTagAssignment(child, tag));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Same(parent, Assert.Single(vm.ChatGroups.SelectMany(g => g.Chats)));
            Assert.True(parent.IsSubChatsFolded);
            Assert.Equal(1, vm.GetChatFilterCounts().Tags[tag.Id]);

            var combined = vm.ChatFilter.Toggle(bug);
            Assert.Equal(2, vm.PreviewProjectChats(null, combined, 10).Count);
            Assert.Same(tag, Assert.Single(vm.FilterTags));
            vm.SetChatFilter(combined);
            vm.ChatTagsVM.OpenManagerCommand.Execute(null);
            vm.ChatTagsVM.SelectedTag = tag;
            await vm.ChatTagsVM.DeleteTagCommand.ExecuteAsync(null);
            Assert.Same(bug, Assert.Single(vm.FilterTags));
            Assert.Same(form, Assert.Single(vm.ChatGroups.SelectMany(g => g.Chats)));
            vm.SetChatFilter(combined);
            Assert.Same(bug, Assert.Single(vm.FilterTags));
            await vm.ChatTagsVM.DeleteTagCommand.ExecuteAsync(null);
            Assert.False(vm.ChatFilter.HasTags);
            Assert.Equal(ChatFilterStatus.NeedsYou, vm.ChatFilter.Status);
            Assert.Contains(form, vm.ChatGroups.SelectMany(g => g.Chats));
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(250)]
    public async Task Devices_LongNamesLeaveTheCaptionClearAndOpenThePickerBelow(int zoom)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            using var vm = CreateMainViewModel(new AppData
            {
                Settings = new UserSettings { HubEnabled = true, ShowAnimations = false, WindowWidth = 720, WindowHeight = 480 }
            });
            UiScaleService.Apply(zoom);
            var window = new MainWindow { DataContext = vm, Width = 720, Height = 480 };
            try
            {
                window.Show();
                var switcher = window.FindControl<HubSwitcher>("HubSwitcher")!;
                switcher.FindControl<TextBlock>("HubSelectedName")!.Text = "Engineering workstation in the home office";
                window.UpdateLayout();
                var button = switcher.FindControl<Button>("HubButton")!;
                var topLeft = button.TranslatePoint(default, window)!.Value;
                var bottomRight = button.TranslatePoint(new Point(button.Bounds.Width, button.Bounds.Height), window)!.Value;
                Assert.True(topLeft.X >= 160 && bottomRight.X <= window.Bounds.Width - 144);
                var point = new Point((topLeft.X + bottomRight.X) / 2, (topLeft.Y + bottomRight.Y) / 2);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                window.UpdateLayout();
                Assert.True(vm.Hub.IsOpen);
                var choice = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "HubLocalButton");
                Assert.True(choice.TranslatePoint(default, window)!.Value.Y >= bottomRight.Y);
                // Its name takes a second line, as the other computers' do. Still no row for a finger.
                Assert.InRange(choice.Bounds.Height, 24, 47);
                vm.Hub.ShowAddress = true;
                window.UpdateLayout();
                var picker = window.GetVisualDescendants().OfType<Lumi.Mobile.Views.HubPickerView>().Single();
                Assert.Equal(zoom / 100d, picker.TransformToVisual(window)!.Value.M11, 3);
                Assert.True(picker.TranslatePoint(new Point(0, picker.Bounds.Height), window)!.Value.Y < window.Bounds.Height);
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
                Assert.False(vm.Hub.IsOpen);
            }
            finally
            {
                window.Close();
                UiScaleService.Apply(100);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task GroupByStatus_ShowsSemanticStatusDotsInSidebarAndShelfPreview()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var work = new Project { Name = "Work" };
            var pinned = new Chat { Title = "Pinned chat", ProjectId = work.Id, IsPinned = true };
            var needsYou = new Chat { Title = "Waiting chat", ProjectId = work.Id, IsAwaitingApproval = true };
            var working = new Chat { Title = "Working chat", ProjectId = work.Id, IsRunning = true };
            var unread = new Chat { Title = "Unread chat", ProjectId = work.Id, HasUnreadMessages = true };
            var read = new Chat { Title = "Read chat", ProjectId = work.Id };
            var secondRead = new Chat { Title = "Second read chat", ProjectId = work.Id, UpdatedAt = read.UpdatedAt.AddMinutes(-5) };
            var data = new AppData
            {
                Projects = [work],
                Chats = [pinned, needsYou, working, unread, read, secondRead],
                Settings = new UserSettings { ShowAnimations = false }
            };
            using var vm = CreateMainViewModel(data);
            vm.IsAgentDebugMapDismissed = true;
            var window = new MainWindow { DataContext = vm, Width = 1100, Height = 820 };
            window.Show();
            try
            {
                async Task Settle()
                {
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    window.UpdateLayout();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                }

                await Settle();
                var host = window.FindControl<ItemsControl>("ChatGroupsHost")!;
                ChatGroupHeading[] Headings() => host.GetVisualDescendants().OfType<ChatGroupHeading>().ToArray();
                static ChatStateMark Mark(ChatGroupHeading heading) => heading.GetVisualDescendants().OfType<ChatStateMark>().Single();
                double Left(Visual visual) => visual.TranslatePoint(default, host)!.Value.X;

                // Date mode keeps every group heading free of a dot.
                Assert.All(vm.ChatGroups, g => Assert.Null(g.Status));
                Assert.NotEmpty(Headings());
                Assert.All(Headings(), heading => Assert.False(Mark(heading).IsVisible));

                vm.ChatListGroupByStatus = true;
                await Settle();

                Assert.Equal(
                    new ChatFilterStatus?[] { null, ChatFilterStatus.NeedsYou, ChatFilterStatus.Working, ChatFilterStatus.Unread, ChatFilterStatus.Read },
                    vm.ChatGroups.Select(g => g.Status));

                // Pinned has no status dot; each status heading ends with that status's own.
                var headings = Headings();
                Assert.Equal(5, headings.Length);
                Assert.False(Mark(headings[0]).IsVisible);
                var dots = headings.Skip(1).Select(heading => Assert.Single(Mark(heading).Children)).ToArray();
                Assert.Equal(["ReplyNeedsInputIndicator", "BusyIndicator", "UnreadIndicator", "IdleIndicator"],
                    dots.Select(dot => dot.Name));
                Assert.All(dots, dot => Assert.True(dot.IsEffectivelyVisible));
                Assert.Equal([false, true, false, false], dots.Select(LifecycleOpacityPulse.GetIsActive));

                // Headings start where titles do, and a status heading's dot closes it in the rows' state column.
                var row = host.GetVisualDescendants().OfType<ListBoxItem>().Single(item => ReferenceEquals(item.DataContext, working));
                var rowTitle = row.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "ChatTitleText");
                var rowDot = row.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "BusyIndicator");
                Assert.All(headings.Skip(1), heading => Assert.Equal(Left(rowTitle),
                    Left(heading.GetVisualDescendants().OfType<TextBlock>().Single()), 1));
                Assert.All(dots, dot => Assert.Equal(Left(rowDot), Left(dot), 1));

                // The shelf's preview has a heading, and its dot, on the first row of each status group only.
                Assert.Equal(
                    new ChatListState?[] { null, ChatListState.ReplyNeedsInput, ChatListState.Working, ChatListState.Unread, ChatListState.Idle, null },
                    vm.PreviewProjectChats(work.Id, default, 20).Select(preview => preview.HeadingState));
            }
            finally
            {
                window.Close();
                Loc.Load("en");
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ProjectShelf_ZoomedSmallWindowKeepsProjectsAndStatusReachable()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var vm = CreateMainViewModel(new AppData
            {
                Projects = Enumerable.Range(1, 36).Select(i => new Project { Name = $"Project {i}" }).ToList(),
                ChatTags = Enumerable.Range(1, 9).Select(i => new ChatTag { Name = $"Tag {i}" }).ToList(),
                Settings = new UserSettings { WindowWidth = 720, WindowHeight = 480, ShowAnimations = false }
            });
            vm.IsAgentDebugMapDismissed = true;
            UiScaleService.Apply(150);
            var window = new MainWindow { DataContext = vm, Width = 720, Height = 480 };
            window.Show();
            try
            {
                async Task Settle()
                {
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    window.UpdateLayout();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                }

                await Settle();
                new ButtonAutomationPeer(window.FindControl<Button>("ProjectSwitchButton")!).Invoke();
                await Settle();
                var projects = window.FindControl<ChatFilterShelf>("ProjectSwitchRevealHost")!.Choices.FindControl<ScrollViewer>("ProjectShelfScroller")!;
                Assert.True(projects.Viewport.Height >= 40, $"Project viewport: {projects.Viewport}");
                var project = projects.GetVisualDescendants().OfType<Button>().First(b => b.Tag is ChatFilterOption { Kind: ChatFilterKind.Project });
                AssertReachable(project);
                var status = window.FindControl<ChatFilterShelf>("ProjectSwitchRevealHost")!.Choices.FindControl<UniformGrid>("ShelfStatusFilters")!.Children.Last();
                status.BringIntoView();
                await Settle();
                AssertReachable(status);

                void AssertReachable(Control control)
                {
                    var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
                    var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(center));
                    Assert.True(hit.GetSelfAndVisualAncestors().Contains(control),
                        $"Expected {control} at {center}, hit {hit}.");
                }
            }
            finally
            {
                window.Close();
                UiScaleService.Apply(100);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ProjectShelf_ScrollsEveryProjectBelowTheSearchField_AndDismissesOnOutsideFocus()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var projects = Enumerable.Range(1, 101).Select(index => new Project
            {
                Name = $"Atlas workspace {index:000}",
                CreatedAt = DateTimeOffset.UnixEpoch.AddDays(index),
            }).ToList();
            projects[0].Name = "Atlas workspace archive";
            using var vm = CreateMainViewModel(new AppData { Projects = projects });
            vm.SettingsVM.ShowAnimations = false;
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 860 };
            window.Show();

            try
            {
                var results = window.FindControl<ChatFilterShelf>("ProjectSwitchRevealHost")!.Choices.FindControl<ItemsControl>("ProjectFilterResults")!;
                var scroll = window.FindControl<ChatFilterShelf>("ProjectSwitchRevealHost")!.Choices.FindControl<ScrollViewer>("ProjectShelfScroller")!;
                var search = window.FindControl<ChatFilterShelf>("ProjectSwitchRevealHost")!.Choices.FindControl<TextBox>("ProjectFilterSearchBox")!;
                var shelf = window.FindControl<Border>("ProjectSwitchRevealHost")!;
                var trigger = new ButtonAutomationPeer(window.FindControl<Button>("ProjectSwitchButton")!);
                var manage = window.FindControl<ChatFilterShelf>("ProjectSwitchRevealHost")!.Choices.FindControl<Button>("ProjectSwitcherManageButton")!;
                Button[] Pills() => results.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.Tag is ChatFilterOption { Kind: ChatFilterKind.Project } && button.IsEffectivelyVisible).ToArray();

                trigger.Invoke();
                await Settle();
                Assert.True(search.IsFocused);
                Assert.False(window.FindControl<ChatFilterShelf>("ProjectSwitchRevealHost")!.Choices.FindControl<StackPanel>("ShelfTagsSection")!.IsVisible);
                // The loading window's hand-off can finish after the user opens search.
                window.FocusFirstScreen();
                await Settle();
                Assert.True(search.IsFocused);
                var line = search.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "FocusAccentBar");
                Assert.Equal(Avalonia.Layout.VerticalAlignment.Bottom, line.VerticalAlignment);
                Assert.Equal(default, line.BorderThickness);
                var frame = search.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Border");
                Assert.Equal(default, frame.BorderThickness);
                Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
                Assert.InRange(Pills().Length, 1, projects.Count - 1);
                var searchPosition = search.TranslatePoint(default, window);
                var footerPosition = manage.TranslatePoint(default, window);
                for (var i = 0; i < 7; i++)
                {
                    search.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down, Source = search });
                    await Settle();
                }
                var highlighted = Assert.Single(Pills(), button => button.Classes.Contains("hot"));
                Assert.True(scroll.Offset.Y > 0);
                Assert.True(new Rect(scroll.Bounds.Size).Contains(highlighted.TranslatePoint(
                    new Point(highlighted.Bounds.Width / 2, highlighted.Bounds.Height / 2), scroll)!.Value));
                var beforeWheel = scroll.Offset.Y;
                // An unrelated job update also reloads the project's catalog.
                var highlightedId = Assert.IsType<ChatFilterOption>(highlighted.Tag).Id;
                vm.RefreshProjects();
                await Settle();
                Assert.Equal(beforeWheel, scroll.Offset.Y);
                var afterRefresh = Assert.Single(Pills(), button => button.Classes.Contains("hot"));
                Assert.Equal(highlightedId, Assert.IsType<ChatFilterOption>(afterRefresh.Tag).Id);
                var pointInGrid = scroll.TranslatePoint(new Point(scroll.Bounds.Width / 2, 45), window)!.Value;
                window.MouseWheel(pointInGrid, new Vector(0, -2), RawInputModifiers.None);
                await Settle();
                Assert.True(scroll.Offset.Y > beforeWheel);
                scroll.ScrollToEnd();
                await Settle();
                Assert.True(scroll.Offset.Y > 0);
                Assert.Equal(searchPosition, search.TranslatePoint(default, window));
                Assert.Equal(footerPosition, manage.TranslatePoint(default, window));
                var last = Pills().Single(b => b.Tag is ChatFilterOption item && item.Id == projects[0].Id);
                var center = last.TranslatePoint(new Point(last.Bounds.Width / 2, last.Bounds.Height / 2), scroll);
                Assert.True(new Rect(scroll.Bounds.Size).Contains(center!.Value));
                var lastPoint = scroll.TranslatePoint(center.Value, window)!.Value;
                window.MouseDown(lastPoint, MouseButton.Left);
                window.MouseUp(lastPoint, MouseButton.Left);
                await Settle();
                Assert.Equal(projects[0].Id, vm.SelectedProjectFilter);

                trigger.Invoke();
                await Settle();
                Assert.True(search.IsFocused);
                Assert.Equal(0, scroll.Offset.Y);
                scroll.ScrollToEnd();
                await Settle();
                search.Text = "archive";
                await Settle();
                Assert.Equal(0, scroll.Offset.Y);
                var archive = Assert.Single(Pills());
                Assert.Contains(archive.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == projects[0].Name);
                Assert.True(manage.Focus(NavigationMethod.Tab));
                Assert.True(shelf.IsVisible);
                var outside = window.FindControl<Button>("SidebarNewChatButton")!;
                Assert.True(outside.Focus(NavigationMethod.Tab));
                await Settle();
                Assert.False(shelf.IsVisible);
                Assert.True(outside.IsFocused);

                trigger.Invoke();
                await Settle();
                var outsidePoint = new Point(window.Bounds.Width - 80, window.Bounds.Height / 2);
                window.MouseDown(outsidePoint, MouseButton.Left);
                window.MouseUp(outsidePoint, MouseButton.Left);
                Assert.False(shelf.IsVisible);

                trigger.Invoke();
                await Settle();
                search.Text = projects[43].Name;
                search.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = search });
                Assert.Equal(projects[43].Id, vm.SelectedProjectFilter);

                async Task Settle()
                {
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    window.UpdateLayout();
                }
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("en", 280, 1280, true)]
    [InlineData("he", 240, 720, false)]
    public async Task ProjectShelf_PreviewsWithoutNavigating_AndCommitsOnlyOnRelease(
        string language, double width, int windowWidth, bool animations)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var work = new Project { Name = "Work" };
            var home = new Project { Name = "Home" };
            var tag = new ChatTag { Name = "Review" };
            var current = new Chat { Title = "A draft", ProjectId = home.Id, Messages = [new() { Role = "user", Content = "Hi" }] };
            var target = new Chat
            {
                Title = "Read this later", ProjectId = work.Id, TagId = tag.Id, HasUnreadMessages = true,
                Messages = [new() { Role = "assistant", Content = "A reply" }]
            };
            var data = new AppData { Projects = [work, home], Chats = [current, target], ChatTags = [tag] };
            data.Settings.SidebarWidth = width;
            data.Settings.ShowAnimations = animations;
            using var vm = CreateMainViewModel(data);
            Loc.Load(language);
            var window = new MainWindow
            {
                Width = windowWidth, Height = 640, DataContext = vm,
                FlowDirection = Loc.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight
            };
            window.Show();
            try
            {
                async Task Settle()
                {
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    window.UpdateLayout();
                }
                Point Center(Control c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value;
                Assert.True(await vm.OpenChatByIdAsync(current.Id));
                vm.ChatVM.PromptText = "Unsent";
                await Settle();
                var trigger = window.FindControl<Button>("ProjectSwitchButton")!;
                var preview = window.FindControl<ItemsControl>("ProjectChatPreview")!;
                var shelf = window.FindControl<Border>("ProjectSwitchRevealHost")!;
                var grid = window.FindControl<ChatFilterShelf>("ProjectSwitchRevealHost")!.Choices.FindControl<ItemsControl>("ProjectFilterResults")!;
                var origin = Center(trigger);

                async Task<Point> Slide()
                {
                    window.MouseDown(origin, MouseButton.Left);
                    await Settle();
                    Assert.True(shelf.IsEffectivelyVisible);
                    var workPill = grid.GetVisualDescendants().OfType<Button>()
                        .Single(b => b.Tag is ChatFilterOption item && item.Id == work.Id);
                    var point = Center(workPill);
                    Assert.InRange(point.X, 0, window.Bounds.Width);
                    window.MouseMove(point);
                    await Settle();
                    Assert.True(preview.IsVisible);
                    var row = Assert.IsType<ProjectChatPreviewRow>(Assert.Single(preview.Items));
                    Assert.Same(target, row.Chat);
                    Assert.Same(tag, row.Tag);
                    Assert.Same(current, vm.ChatVM.CurrentChat);
                    Assert.Null(vm.SelectedProjectFilter);
                    Assert.True(target.HasUnreadMessages);
                    Assert.True(target.ShowProjectBadge);
                    return point;
                }

                await Slide();
                window.MouseUp(new Point(window.Bounds.Width / 2, window.Bounds.Height - 30), MouseButton.Left);
                await Settle();
                Assert.False(shelf.IsVisible);
                Assert.False(preview.IsVisible);
                Assert.Null(vm.SelectedProjectFilter);
                Assert.Equal("Unsent", vm.ChatVM.PromptText);
                Assert.True(target.HasUnreadMessages);

                var destination = await Slide();
                window.MouseUp(destination, MouseButton.Left);
                await Settle();
                Assert.Equal(work.Id, vm.SelectedProjectFilter);
                Assert.Same(target, vm.ChatVM.CurrentChat);
                Assert.False(target.HasUnreadMessages);
                Assert.False(target.ShowProjectBadge);
                Assert.True(target.HasTag);
                Assert.False(shelf.IsVisible);
                new ButtonAutomationPeer(window.FindControl<Button>("ClearProjectFilterButton")!).Invoke();
                await Settle();
                Assert.Null(vm.SelectedProjectFilter);
                Assert.Same(current, vm.ChatVM.CurrentChat);
                Assert.Equal("Unsent", vm.ChatVM.PromptText);

                // A project's label in All chats belongs to the row, not the switcher.
                var badge = window.FindControl<ItemsControl>("ChatGroupsHost")!.GetVisualDescendants()
                    .OfType<Border>().Single(b => b.Name == "ProjectBadge" && b.DataContext == target);
                var badgePoint = Center(badge);
                window.MouseDown(badgePoint, MouseButton.Left);
                window.MouseUp(badgePoint, MouseButton.Left);
                if (vm.OpenChatCommand.ExecutionTask is { } opening)
                    await opening;
                await Settle();
                Assert.Same(target, vm.ChatVM.CurrentChat);
                Assert.Null(vm.SelectedProjectFilter);
            }
            finally
            {
                window.Close();
                Loc.Load("en");
            }
        }, CancellationToken.None);
    }

    [Fact]
    public void Jobs_ShowsHowManyAreRunning()
    {
        var idle = new BackgroundJob { Name = "Digest" };
        var running = new BackgroundJob { Name = "Watcher", IsRunning = true };

        using (var quiet = CreateMainViewModel(new AppData { BackgroundJobs = [idle] }))
        {
            Assert.False(quiet.HasRunningJobs);
            Assert.Equal(Loc.NavTip_Jobs, quiet.JobsNavTip);
        }

        using var busy = CreateMainViewModel(new AppData { BackgroundJobs = [idle, running] });
        Assert.True(busy.HasRunningJobs);
        Assert.Equal(1, busy.RunningJobCount);
        Assert.Equal(string.Format(Loc.Culture, Loc.NavTip_JobsRunning, 1), busy.JobsNavTip);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bar_FrostsOnlyThePill_LeavingItsSurroundingsClear(bool isDark)
    {
        using var session = HeadlessTestSession.Start(typeof(SkiaHeadlessTestApp));

        await session.Dispatch(() =>
        {
            var window = new MainWindow
            {
                RequestedThemeVariant = isDark ? ThemeVariant.Dark : ThemeVariant.Light,
            };
            try
            {
                var nav = window.FindControl<Panel>("SidebarNav")!;
                var pill = window.FindControl<Border>("NavPill")!;
                Assert.IsAssignableFrom<Panel>(nav.Parent).Children.Remove(nav);
                nav.Width = 280;
                nav.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
                // Do not warm shared icon geometry on this separate raster-rendering UI thread.
                pill.Child = null;
                pill.Width = 200;
                pill.Height = 40;
                pill.Opacity = 0;

                var surface = new Panel();
                for (var x = 0; x < 560; x += 8)
                {
                    var shade = (byte)(x % 16 == 0 ? 64 : 192);
                    surface.Children.Add(new Border
                    {
                        Width = 8,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                        Margin = new Thickness(x, 0, 0, 0),
                        Background = new SolidColorBrush(Color.FromArgb(128, shade, shade, shade)),
                    });
                }
                surface.Children.Add(nav);
                window.Content = surface;
                surface.Measure(new Size(560, 96));
                surface.Arrange(new Rect(0, 0, 560, 96));

                using var rendered = new RenderTargetBitmap(new PixelSize(560, 96));
                rendered.Render(surface);
                using var stream = new MemoryStream();
                rendered.Save(stream, PngBitmapEncoderOptions.Default);
                stream.Position = 0;
                using var pixels = SkiaSharp.SKBitmap.Decode(stream);
                Assert.NotNull(pixels);

                var origin = pill.TranslatePoint(default, surface)!.Value;
                var centreX = (int)(origin.X + pill.Bounds.Width / 2);
                var centreY = (int)(origin.Y + pill.Bounds.Height / 2);
                var clearPoints = new[]
                {
                    new PixelPoint(2, centreY),
                    new PixelPoint(277, centreY),
                    new PixelPoint(283, centreY),
                    new PixelPoint(centreX, (int)origin.Y - 8),
                    new PixelPoint(centreX, 94),
                    new PixelPoint((int)origin.X + 1, (int)origin.Y + 1),
                };
                foreach (var point in clearPoints)
                {
                    var expected = pixels.GetPixel(point.X, 10);
                    Assert.InRange(expected.Alpha, 1, 254);
                    Assert.Equal(expected, pixels.GetPixel(point.X, point.Y));
                }
                Assert.NotEqual(pixels.GetPixel(centreX, 10), pixels.GetPixel(centreX, centreY));
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Bar_FrostsChatsScrollingUnderneath_WhileTheLastChatStaysReachable()
    {
        using var session = HeadlessTestSession.Start();
        var skillsDirectory = Path.Combine(Path.GetTempPath(), $"lumi-nav-glass-{Guid.NewGuid():N}");

        try
        {
            await session.Dispatch(async () =>
            {
                var emptyProject = new Project { Name = "Empty project" };
                using var vm = CreateMainViewModel(new AppData
                {
                    Projects = [emptyProject],
                    Chats = Enumerable.Range(0, 30).Select(index => new Chat { Title = $"Chat {index:D2}" }).ToList()
                }, skillsDirectory);
                vm.SettingsVM.ShowAnimations = false;
                var window = new MainWindow { DataContext = vm, Width = 1280, Height = 740 };
                window.Show();

                try
                {
                    async Task Settle()
                    {
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        window.UpdateLayout();
                    }

                    T Named<T>(string name) where T : Control
                        => window.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

                    double Top(Control control) => control.TranslatePoint(default, window)!.Value.Y;
                    double Bottom(Control control) => Top(control) + control.Bounds.Height;

                    await Settle();
                    var sidebar = Named<Border>("SidebarBorder");
                    var nav = Named<Panel>("SidebarNav");
                    var material = Named<Panel>("NavPillMaterial");
                    var pill = Named<Border>("NavPill");
                    var scroll = Named<ScrollViewer>("ChatListScroller");
                    var spacer = Named<Border>("SidebarNavSpacer");
                    var frost = Assert.Single(nav.GetVisualDescendants().OfType<StrataBackdropBlur>());

                    Assert.Equal(sidebar.Bounds.Width, nav.Bounds.Width, 1);
                    Assert.Equal(Bottom(sidebar), Bottom(nav), 1);
                    Assert.Equal(Bottom(sidebar), Bottom(scroll), 1);
                    Assert.True(Bottom(scroll) > Top(nav));
                    Assert.False(spacer.IsVisible);
                    Assert.Equal(new CornerRadius(20), pill.CornerRadius);
                    Assert.Equal(new Thickness(1), pill.BorderThickness);
                    Assert.NotEqual(default, pill.BoxShadow);
                    var pillFill = Assert.IsAssignableFrom<ISolidColorBrush>(pill.Background);
                    Assert.Equal(0.4, pillFill.Opacity);
                    Assert.True(pillFill.Color.A > 0);
                    Assert.Null(nav.Background);
                    Assert.Same(material, frost.Parent);
                    Assert.False(frost.IsHitTestVisible);
                    Assert.Equal(pill.Bounds.Size, frost.Bounds.Size);
                    Assert.Equal(pill.CornerRadius, frost.CornerRadius);
                    Assert.Equal(Top(pill), Top(frost), 1);
                    Assert.Equal(StrataBackdropFade.None, frost.Fade);
                    Assert.True(frost.SamplesBeyondEdges);
                    Assert.Equal(10, frost.BlurRadius);

                    var lastChat = vm.ChatGroups.Last().Chats.Last();
                    var chatList = Named<ItemsControl>("ChatGroupsHost")
                        .GetVisualDescendants().OfType<ListBox>().Single(list => list.Items.Contains(lastChat));
                    ListBoxItem LastRow() => chatList.GetVisualDescendants().OfType<ListBoxItem>()
                        .Single(row => ReferenceEquals(row.DataContext, lastChat));

                    scroll.ScrollToEnd();
                    await Settle();
                    Assert.True(scroll.Offset.Y > 0);
                    Assert.True(Bottom(LastRow()) <= Top(nav), "The last chat scrolls fully clear of the navigation");

                    scroll.Offset = new Vector(0, Math.Max(0, scroll.ScrollBarMaximum.Y - nav.Bounds.Height));
                    await Settle();
                    Assert.True(Bottom(LastRow()) > Top(nav), "Chats really occupy the space behind the navigation");

                    var jobs = Named<Button>("NavJobs");
                    var point = jobs.TranslatePoint(new Point(jobs.Bounds.Width / 2, jobs.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                    await Settle();
                    Assert.Equal(1, vm.SelectedNavIndex);
                    Assert.True(spacer.IsVisible);
                    Assert.Equal(nav.Bounds.Height, spacer.Bounds.Height, 1);

                    new ButtonAutomationPeer(Named<Button>("NavSettings")).Invoke();
                    await Settle();
                    Assert.True(Bottom(Named<ListBox>("SettingsPagesList")) <= Top(nav) + 1,
                        "Other sidebar pages keep their content above the navigation");

                    new ButtonAutomationPeer(Named<Button>("NavChat")).Invoke();
                    await Settle();
                    scroll.Offset = default;
                    await Settle();
                    chatList.SelectedItem = lastChat;
                    await Settle();
                    await Settle();
                    Assert.True(Bottom(LastRow()) <= Top(nav),
                        "Selecting an offscreen chat brings its row above the floating navigation");

                    window.Height = 560;
                    sidebar.Width = 240;
                    await Settle();
                    scroll.ScrollToEnd();
                    await Settle();
                    Assert.Equal(sidebar.Bounds.Width, nav.Bounds.Width, 1);
                    Assert.Equal(Bottom(sidebar), Bottom(scroll), 1);
                    Assert.True(Bottom(LastRow()) <= Top(nav));

                    vm.SelectProjectFilterCommand.Execute(emptyProject);
                    await Settle();
                    Assert.Empty(vm.ChatGroups);
                    Assert.True(nav.IsEffectivelyVisible);
                    Assert.Equal(Bottom(sidebar), Bottom(nav), 1);
                }
                finally
                {
                    window.Close();
                }
            }, CancellationToken.None);
        }
        finally
        {
            if (Directory.Exists(skillsDirectory))
                Directory.Delete(skillsDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task CollapsedSidebar_AlignsTheExpandButtonWithTheNavigationIcons()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var vm = CreateMainViewModel(new AppData { Settings = new UserSettings { SidebarCollapsed = true } });
            var window = new MainWindow { DataContext = vm, Width = 980, Height = 700 };
            window.Show();
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                window.UpdateLayout();
                double CenterX(Control c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, 0), window)!.Value.X;
                var toggle = window.FindControl<Panel>("SidebarToggleGlyph")!;
                var rail = window.FindControl<StackPanel>("SidebarRail")!;
                Assert.True(rail.IsEffectivelyVisible);
                Assert.All(rail.Children.OfType<Button>(), button => Assert.Equal(CenterX(toggle), CenterX(button), 1));
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BarTips_SitAboveTheBar_AndPauseAfterASwitchUntilThePointerMovesOn()
    {
        using var session = HeadlessTestSession.Start();
        var skillsDirectory = Path.Combine(Path.GetTempPath(), $"lumi-nav-tips-{Guid.NewGuid():N}");

        try
        {
            await session.Dispatch(async () =>
            {
                using var vm = CreateMainViewModel(new AppData(), skillsDirectory);
                var window = new MainWindow { DataContext = vm, Width = 1280, Height = 860 };
                window.Show();

                try
                {
                    async Task Settle()
                    {
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        window.UpdateLayout();
                    }

                    T Named<T>(string name) where T : Control
                        => window.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

                    await Settle();

                    // Tips sit above the bar and beside the rail, clear of the pointer, instead of at it.
                    foreach (var place in Places)
                    {
                        var button = Named<Button>(place);
                        Assert.Equal(PlacementMode.Top, ToolTip.GetPlacement(button));
                        Assert.True(ToolTip.GetVerticalOffset(button) < 0, $"{place}'s tip should clear the bar");
                    }
                    foreach (var rail in new[] { "RailChat", "RailLibrary", "RailJobs", "RailCustomize", "RailSettings" })
                    {
                        var button = window.FindControl<Button>(rail)!;
                        Assert.Equal(PlacementMode.Right, ToolTip.GetPlacement(button));
                        Assert.Equal(0, ToolTip.GetVerticalOffset(button));
                    }

                    // Labelled rows don't repeat their names in tips.
                    foreach (var row in new[] { "CustomizeDiscoverTab", "CustomizeLumisTab", "CustomizeSkillsTab", "CustomizeMcpTab", "CustomizeProjectsTab" })
                        Assert.Null(ToolTip.GetTip(window.FindControl<Button>(row)!));

                    // The selection ring's border is part of every place, so an unnamed place keeps the
                    // width the label fitting assumes.
                    var library = Named<Button>("NavLibrary");
                    Assert.Equal(31, library.Bounds.Width, 1);
                    var pill = Named<Border>("NavPill");

                    // A place's name opens above the bar, over its own place.
                    var tip = new ToolTip { Content = ToolTip.GetTip(library) };
                    ToolTip.SetTip(library, tip);
                    ToolTip.SetIsOpen(library, true);
                    await Settle();
                    Assert.True(tip.IsAttachedToVisualTree());
                    var tipTopLeft = tip.PointToScreen(new Point(0, 0));
                    var tipBottomRight = tip.PointToScreen(new Point(tip.Bounds.Width, tip.Bounds.Height));
                    var placeCentre = library.PointToScreen(new Point(library.Bounds.Width / 2, 0)).X;
                    Assert.True(tipBottomRight.Y <= pill.PointToScreen(new Point(0, 0)).Y,
                        "The tip sits above the bar, never under the pointer on it");
                    Assert.InRange(placeCentre, tipTopLeft.X, tipBottomRight.X);
                    ToolTip.SetIsOpen(library, false);
                    await Settle();

                    var point = library.TranslatePoint(new Point(library.Bounds.Width / 2, library.Bounds.Height / 2), window)!.Value;
                    window.MouseMove(point);
                    window.MouseDown(point, MouseButton.Left);
                    await Settle();
                    Assert.Equal(MainViewModel.LibraryNavIndex, vm.SelectedNavIndex);
                    // The press captures the pointer; as the places resize under it Avalonia reports a
                    // pointer exit although nothing moved. The tips (and hover) must survive that.
                    Assert.False(ToolTip.GetServiceEnabled(pill), "Tips pause while the places resize under the pointer");
                    Assert.False(ToolTip.GetServiceEnabled(library));

                    window.MouseUp(point, MouseButton.Left);
                    window.MouseMove(point + new Vector(4, 0));
                    await Settle();
                    Assert.False(ToolTip.GetServiceEnabled(library), "A jitter isn't moving on");

                    window.MouseMove(point + new Vector(30, 0));
                    await Settle();
                    Assert.True(ToolTip.GetServiceEnabled(library), "Moving on brings the tips back");

                    // Leaving the bar after a switch brings them back too.
                    window.MouseMove(point);
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                    await Settle();
                    Assert.False(ToolTip.GetServiceEnabled(library));
                    window.MouseMove(point - new Vector(0, 300));
                    await Settle();
                    Assert.True(ToolTip.GetServiceEnabled(library), "Leaving the bar brings the tips back");

                    // Pressing a place and dragging off the bar leaves it on release. The press captures
                    // the pointer, and the exit reported while the labels resize is ignored, so no other
                    // exit arrives to undo the hover.
                    var jobs = Named<Button>("NavJobs");
                    var jobsPoint = jobs.TranslatePoint(new Point(jobs.Bounds.Width / 2, jobs.Bounds.Height / 2), window)!.Value;
                    window.MouseMove(jobsPoint);
                    for (var wait = 0; wait < 50 && !jobs.Classes.Contains("hovered"); wait++)
                    {
                        await Task.Delay(20);
                        await Settle();
                    }

                    Assert.Contains("hovered", jobs.Classes);
                    window.MouseDown(jobsPoint, MouseButton.Left);
                    window.MouseMove(jobsPoint - new Vector(0, 300));
                    window.MouseUp(jobsPoint - new Vector(0, 300), MouseButton.Left);
                    await Task.Delay(200);
                    await Settle();
                    Assert.Equal(1, vm.SelectedNavIndex);
                    Assert.DoesNotContain(Places, name => Named<Button>(name).Classes.Contains("hovered"));
                }
                finally
                {
                    window.Close();
                }
            }, CancellationToken.None);
        }
        finally
        {
            try { Directory.Delete(skillsDirectory, recursive: true); }
            catch { }
        }
    }

    [Fact]
    public async Task EveryPlace_ComesAliveOnHover_UnlessAnimationsAreOff()
    {
        using var session = HeadlessTestSession.Start();
        var skillsDirectory = Path.Combine(Path.GetTempPath(), $"lumi-nav-motion-{Guid.NewGuid():N}");

        try
        {
            await session.Dispatch(async () =>
            {
                using var vm = CreateMainViewModel(new AppData(), skillsDirectory);
                var window = new MainWindow { DataContext = vm, Width = 1280, Height = 860 };
                window.Show();

                try
                {
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    window.UpdateLayout();

                    // Every place moves the way its thing does, in the bar and in the rail.
                    (string Bar, string Rail, string Icon, string Still, string Hovered)[] motions =
                    [
                        ("NavChat", "RailChat", "nav-chat", "rotate(0deg) scale(1)", "rotate(-8deg) scale(1.12)"),
                        ("NavLibrary", "RailLibrary", "nav-books", "rotate(0deg) scale(1)", "rotate(-8deg) scale(1.12)"),
                        ("NavJobs", "RailJobs", "nav-clock", "rotate(0deg)", "rotate(360deg)"),
                        ("NavCustomize", "RailCustomize", "nav-knob-left", "translateX(0px)", "translateX(-3.3px)"),
                        ("NavCustomize", "RailCustomize", "nav-knob-right", "translateX(0px)", "translateX(3.3px)"),
                        ("NavSettings", "RailSettings", "nav-gear", "rotate(0deg)", "rotate(60deg)"),
                    ];

                    Button Place(string name) => window.FindControl<Button>(name)!;
                    static void Hover(Button place, bool on) => ((IPseudoClasses)place.Classes).Set(":pointerover", on);

                    // The pose a motion ends in (the style's value), not the transition's current frame.
                    static void AssertPose(Button place, string iconClass, string pose)
                    {
                        var icon = place.GetLogicalDescendants().OfType<PathIcon>().Single(i => i.Classes.Contains(iconClass));
                        var transform = Assert.IsType<TransformOperations>(icon.GetBaseValue(Visual.RenderTransformProperty).GetValueOrDefault());
                        Assert.Equal(TransformOperations.Parse(pose).Operations, transform.Operations);
                    }

                    foreach (var (bar, rail, icon, rest, hovered) in motions)
                    {
                        AssertPose(Place(bar), icon, rest);
                        Hover(Place(bar), true);
                        AssertPose(Place(bar), icon, hovered);
                        Hover(Place(bar), false);

                        // The pill's hover can pick a place before the pointer is over its button.
                        Place(bar).Classes.Add("hovered");
                        AssertPose(Place(bar), icon, hovered);
                        Place(bar).Classes.Remove("hovered");
                        AssertPose(Place(bar), icon, rest);

                        AssertPose(Place(rail), icon, rest);
                        Hover(Place(rail), true);
                        AssertPose(Place(rail), icon, hovered);
                        Hover(Place(rail), false);
                    }

                    // The sliders are stacked layers sharing one frame, so they register as a single glyph.
                    foreach (var name in new[] { "NavCustomize", "RailCustomize" })
                    {
                        var layers = Place(name).GetLogicalDescendants().OfType<PathIcon>().ToArray();
                        Assert.Equal(3, layers.Length);
                        Assert.All(layers, layer => Assert.Equal(new Rect(3, 4, 18, 16), layer.Data!.Bounds));
                    }

                    // Hover must animate the shared glass, not leave the frost behind the scaled pill.
                    var pill = window.FindControl<Border>("NavPill")!;
                    var material = window.FindControl<Panel>("NavPillMaterial")!;
                    var materialVisual = ElementComposition.GetElementVisual(material);
                    var pillVisual = ElementComposition.GetElementVisual(pill);
                    Assert.NotNull(materialVisual);
                    Assert.NotNull(pillVisual);
                    var point = pill.TranslatePoint(new Point(pill.Bounds.Width / 2, pill.Bounds.Height / 2), window)!.Value;
                    window.MouseMove(point);
                    Assert.NotEqual(default, materialVisual.CenterPoint);
                    Assert.Equal(default, pillVisual.CenterPoint);
                    window.MouseMove(point - new Vector(0, 300));

                    // With animations off in Settings, the places keep still.
                    vm.SettingsVM.ShowAnimations = false;
                    foreach (var (bar, rail, icon, rest, _) in motions)
                    {
                        Hover(Place(bar), true);
                        Place(bar).Classes.Add("hovered");
                        Hover(Place(rail), true);
                        AssertPose(Place(bar), icon, rest);
                        AssertPose(Place(rail), icon, rest);
                        Hover(Place(bar), false);
                        Place(bar).Classes.Remove("hovered");
                        Hover(Place(rail), false);
                    }
                }
                finally
                {
                    window.Close();
                }
            }, CancellationToken.None);
        }
        finally
        {
            try { Directory.Delete(skillsDirectory, recursive: true); }
            catch { }
        }
    }

    [Fact]
    public async Task Bar_LightsOnePlace_AndTheProjectSwitcherReachesProjects()
    {
        using var session = HeadlessTestSession.Start();
        var skillsDirectory = Path.Combine(Path.GetTempPath(), $"lumi-nav-ui-{Guid.NewGuid():N}");

        try
        {
            await session.Dispatch(async () =>
            {
                var project = new Project { Name = "Lumi", Instructions = "Keep it simple." };
                var data = new AppData
                {
                    Projects = [project],
                    Memories = [new Memory { Key = "Name", Content = "Adir", Category = "Personal" }],
                    Chats = [new Chat { Title = "Planning", ProjectId = project.Id }]
                };
                using var vm = CreateMainViewModel(data, skillsDirectory);
                var window = new MainWindow { DataContext = vm, Width = 1280, Height = 860 };
                window.Show();

                try
                {
                    async Task Settle()
                    {
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        window.UpdateLayout();
                    }

                    T Named<T>(string name) where T : Control
                        => window.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

                    async Task Click(string name)
                    {
                        var button = Named<Button>(name);
                        Assert.True(button.IsEffectivelyVisible, $"{name} should be visible");
                        new ButtonAutomationPeer(button).Invoke();
                        await Settle();
                    }

                    // One place is lit, and only the lit place may carry its name.
                    void AssertLit(string place)
                    {
                        foreach (var name in Places)
                        {
                            var classes = Named<Button>(name).Classes;
                            Assert.Equal(name == place, classes.Contains("active"));
                            if (name != place)
                                Assert.DoesNotContain("labeled", classes);
                        }
                    }

                    await Settle();
                    Assert.Equal(Places, Named<StackPanel>("NavRow").Children.OfType<Button>().Select(button => button.Name));
                    Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(),
                        button => button.Name is "NavProjects" or "NavMemories" or "LibraryEntryButton" or "LibraryBackButton");
                    AssertLit("NavChat");

                    await Click("NavLibrary");
                    Assert.Equal(MainViewModel.LibraryNavIndex, vm.SelectedNavIndex);
                    AssertLit("NavLibrary");

                    await Click("NavJobs");
                    Assert.Equal(1, vm.SelectedNavIndex);
                    AssertLit("NavJobs");

                    await Click("NavCustomize");
                    Assert.True(MainViewModel.IsCustomizeIndex(vm.SelectedNavIndex));
                    Assert.True(Named<Border>("CustomizeSwitcher").IsVisible);
                    AssertLit("NavCustomize");

                    // Settings remembers Memories: leaving and coming back reopens it.
                    await Click("NavSettings");
                    Assert.Equal(7, vm.SelectedNavIndex);
                    AssertLit("NavSettings");
                    Named<ListBox>("SettingsPagesList").SelectedItem = Named<ListBoxItem>("SettingsMemoriesItem");
                    await Settle();
                    Assert.Equal(MainViewModel.MemoriesNavIndex, vm.SelectedNavIndex);
                    AssertLit("NavSettings");
                    await Click("NavChat");
                    AssertLit("NavChat");
                    await Click("NavSettings");
                    Assert.Equal(MainViewModel.MemoriesNavIndex, vm.SelectedNavIndex);
                    Assert.True(Named<Panel>("MemoriesOverview").IsVisible);
                    await Click("NavChat");

                    var switcher = Named<Panel>("ProjectSwitcherRoot");
                    var shelf = Named<Border>("ProjectSwitchRevealHost");
                    var frost = Assert.Single(shelf.GetVisualDescendants().OfType<StrataBackdropBlur>());
                    Assert.False(shelf.IsVisible);
                    Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), button => button.Name == "ProjectEditButton");
                    await Click("ProjectSwitchButton");
                    Assert.Contains("open", switcher.Classes);
                    new ButtonAutomationPeer(Named<Button>("ProjectSwitcherManageButton")).Invoke();
                    await Settle();
                    Assert.Equal(2, vm.SelectedNavIndex);
                    Assert.DoesNotContain("open", switcher.Classes);
                    Assert.True(Named<Panel>("ProjectsOverview").IsVisible);
                    Assert.True(Named<Border>("CustomizeSwitcher").IsVisible);
                    Assert.Contains("selected", Named<Button>("CustomizeProjectsTab").Classes);
                    AssertLit("NavCustomize");

                    await Click("NavChat");
                    vm.SelectProjectFilterCommand.Execute(project);
                    await Settle();
                    Assert.Equal(project.Name, Named<TextBlock>("ProjectSwitchTitleText").Text);
                    Assert.Contains("scoped", switcher.Classes);
                    Assert.True(Named<Button>("ClearProjectFilterButton").IsVisible);
                    await Click("ProjectSwitchButton");
                    new ButtonAutomationPeer(Named<Button>("ProjectEditButton")).Invoke();
                    await Settle();
                    Assert.Equal(2, vm.SelectedNavIndex);
                    Assert.Same(project, vm.ProjectsVM.SelectedProject);
                    Assert.True(Named<Panel>("ProjectDetail").IsVisible);
                    Assert.DoesNotContain("open", switcher.Classes);
                    AssertLit("NavCustomize");

                    await Click("NavChat");
                    vm.ClearProjectFilterCommand.Execute(null);
                    await Settle();
                    Assert.Equal(Loc.ProjectSwitcher_AllChats, Named<TextBlock>("ProjectSwitchTitleText").Text);
                    Assert.DoesNotContain("scoped", switcher.Classes);
                    Assert.False(Named<Button>("ClearProjectFilterButton").IsVisible);
                    vm.ProjectsVM.CloseDetailCommand.Execute(null);
                    var chatList = Named<ScrollViewer>("ChatListScroller");
                    var original = chatList.TranslatePoint(default, window);
                    await Click("ProjectSwitchButton");
                    Assert.Equal(Loc.ProjectSwitcher_CountOne, Named<TextBlock>("ProjectSwitchMetaText").Text);
                    Assert.Equal(original, chatList.TranslatePoint(default, window));
                    Assert.True(shelf.TranslatePoint(default, window)!.Value.X >= Named<Border>("SidebarBorder").Bounds.Right);
                    Assert.True(frost.BlurRadius > 0);
                    Assert.True(SlideFadeEntrance.IsCompositedRunning(shelf));
                    // Hover the pill at its resting position.
                    for (var i = 0; i < 30 && SlideFadeEntrance.IsCompositedRunning(shelf); i++)
                    {
                        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                        await Task.Delay(20);
                        await Settle();
                    }
                    Assert.False(SlideFadeEntrance.IsCompositedRunning(shelf));

                    var row = window.GetVisualDescendants().OfType<Button>().Single(button =>
                        button.Classes.Contains("project-switcher-row")
                        && button.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == project.Name));
                    var rowPoint = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
                    window.MouseMove(rowPoint);
                    await Settle();
                    var gear = row.GetVisualDescendants().OfType<Button>()
                        .Single(button => button.Classes.Contains("project-switcher-row-edit"));
                    Assert.True(gear.IsEffectivelyVisible);
                    new ButtonAutomationPeer(gear).Invoke();
                    await Settle();
                    Assert.Equal(2, vm.SelectedNavIndex);
                    Assert.Same(project, vm.ProjectsVM.SelectedProject);
                    Assert.Null(vm.SelectedProjectFilter);
                    Assert.DoesNotContain("open", switcher.Classes);
                    AssertLit("NavCustomize");

                    // With animations off, the list simply opens.
                    vm.SettingsVM.ShowAnimations = false;
                    await Click("NavChat");
                    await Click("ProjectSwitchButton");
                    Assert.Contains("open", switcher.Classes);
                    Assert.False(SlideFadeEntrance.IsCompositedRunning(shelf));
                }
                finally
                {
                    window.Close();
                }
            }, CancellationToken.None);
        }
        finally
        {
            try { Directory.Delete(skillsDirectory, recursive: true); }
            catch { }
        }
    }
}
