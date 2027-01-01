using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views;
using Lumi.Views.Controls;
using Lumi.Views.Management;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class ManagementPageLifetimeTests
{
    [Fact]
    public async Task ResumingJobsFillsTheEnabledGroupAfterThePausedGroupHasAlreadyLoaded()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var main = CreateMain();
            var chat = new Chat { Title = "Monitoring" };
            main.DataStore.Data.Chats.Add(chat);
            main.DataStore.Data.BackgroundJobs.Clear();
            var scheduled = Enumerable.Range(0, 6).Select(index =>
            {
                var at = DateTimeOffset.Now.AddYears(1).AddDays(index);
                return new BackgroundJob
                {
                    Name = $"Scheduled {index}", ChatId = chat.Id, IsEnabled = index < 2,
                    ScheduleType = BackgroundJobScheduleTypes.Once, RunAt = at,
                    NextRunAt = index < 2 ? at : null
                };
            }).ToArray();
            main.DataStore.Data.BackgroundJobs.AddRange(scheduled);
            for (var index = 0; index < 20; index++)
                main.DataStore.Data.BackgroundJobs.Add(new BackgroundJob
                {
                    Name = $"Watcher {index:D2}", ChatId = chat.Id, IsEnabled = false
                });
            var window = Show(main);
            try
            {
                main.SelectedNavIndex = 1;
                Pump(window);
                var page = Page(window, "PageJobsHost");
                var enabled = page.FindControl<ProgressiveItemsControl>("JobsGallery")!;
                var paused = page.FindControl<ProgressiveItemsControl>("JobsPausedGallery")!;
                var scroll = page.FindControl<ScrollViewer>("JobsOverviewScroll")!;
                await paused.ShowThroughAsync(main.JobsVM.PausedCards[^1]);
                Assert.Equal(24, paused.ShownCount);
                Assert.True(scroll.Extent.Height > scroll.Viewport.Height * 2);

                foreach (var job in scheduled.Skip(2))
                    main.JobsVM.ToggleJobCommand.Execute(job);
                Pump(window);
                Assert.Equal(6, main.JobsVM.EnabledCards.Count);
                for (var attempt = 0; attempt < 150 && enabled.ShownCount < 6; attempt++)
                {
                    await Task.Delay(10);
                    window.UpdateLayout();
                }
                Assert.Equal(6, enabled.ShownCount);
                Assert.Equal(main.JobsVM.EnabledCards, enabled.Items.Cast<JobCard>());
                Assert.Equal(20, paused.ShownCount);
                Assert.Equal(0, scroll.Offset.Y);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task JobsOverviewDefersTheEditorAndOffscreenCardsIncludingAfterFiltering()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var main = CreateMain();
            var chat = new Chat { Title = "Monitoring" };
            main.DataStore.Data.Chats.Add(chat);
            main.DataStore.Data.BackgroundJobs.Clear();
            for (var index = 0; index < 36; index++)
                main.DataStore.Data.BackgroundJobs.Add(new BackgroundJob
                {
                    Name = $"Watcher {index:D2}", ChatId = chat.Id, IsEnabled = false
                });
            var window = Show(main);
            try
            {
                main.SelectedNavIndex = 1;
                Pump(window);
                var page = Page(window, "PageJobsHost");
                var gallery = page.FindControl<ProgressiveItemsControl>("JobsPausedGallery")!;
                Assert.Equal(36, main.JobsVM.PausedCards.Count);
                Assert.Equal(gallery.InitialItemCount, gallery.ShownCount);
                Assert.DoesNotContain(page.GetVisualDescendants().OfType<Control>(), control => control.Name == "JobNameInput");

                main.JobsVM.EnabledFacet.SelectCommand.Execute(null);
                Assert.Empty(gallery.Items);
                main.JobsVM.AllFacet.SelectCommand.Execute(null);
                // Check the synchronous first page before pumping any pending fill timer.
                Assert.Equal(gallery.InitialItemCount, gallery.ShownCount);
                Pump(window);

                var scroll = page.FindControl<ScrollViewer>("JobsOverviewScroll")!;
                for (var attempt = 0; attempt < 150 && gallery.ShownCount < 36; attempt++)
                {
                    scroll.Offset = new Vector(0, scroll.Extent.Height);
                    await Task.Delay(20);
                    window.UpdateLayout();
                }
                Assert.Equal(36, gallery.ShownCount);
                Assert.Equal(main.JobsVM.PausedCards, gallery.Items.Cast<JobCard>());

                scroll.Offset = new Vector(0, scroll.Extent.Height - scroll.Viewport.Height);
                var previousOffset = scroll.Offset.Y;
                main.SelectedNavIndex = 0;
                Pump(window);
                main.SelectedNavIndex = 1;
                Pump(window);
                page = Page(window, "PageJobsHost");
                scroll = page.FindControl<ScrollViewer>("JobsOverviewScroll")!;
                for (var attempt = 0; attempt < 150 && Math.Abs(scroll.Offset.Y - previousOffset) > 1; attempt++)
                {
                    await Task.Delay(10);
                    window.UpdateLayout();
                }
                Assert.InRange(scroll.Offset.Y, previousOffset - 1, previousOffset + 1);

                main.JobsVM.PausedCards[^1].OpenCommand.Execute(null);
                Pump(window);
                var input = page.GetVisualDescendants().OfType<TextBox>().Single(control => control.Name == "JobNameInput");
                Assert.Equal("Watcher 35", input.Text);
                input.Text = "Unsaved watcher";
                main.JobsVM.RefreshFromStore(preserveEditorBuffer: true);
                Assert.Equal("Unsaved watcher", input.Text);
                Assert.Equal("Unsaved watcher", main.JobsVM.EditName);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(1, "PageJobsHost")]
    [InlineData(2, "PageProjectsHost")]
    [InlineData(3, "PageSkillsHost")]
    [InlineData(4, "PageAgentsHost")]
    [InlineData(5, "PageMemoriesHost")]
    [InlineData(6, "PageMcpServersHost")]
    [InlineData(8, "PageLibraryHost")]
    [InlineData(9, "PageDiscoverHost")]
    public async Task LeavingAPageReleasesItsViewWhileKeepingItsModel(int index, string hostName)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var main = CreateMain();
            var window = Show(main);
            try
            {
                main.SelectedNavIndex = index;
                Pump(window);
                var model = PageModel(window, hostName);
                Assert.NotNull(model);
                var released = LeavePage(window, main, hostName);
                Assert.Null(Host(window, hostName).Content);
                main.SelectedNavIndex = index;
                Pump(window);
                Assert.Same(model, Assert.IsAssignableFrom<Control>(Host(window, hostName).Content).DataContext);
                main.SelectedNavIndex = 0;
                Pump(window);
                await CollectAsync();
                Assert.All(released, reference => Assert.False(reference.IsAlive));
                GC.KeepAlive(main);
                GC.KeepAlive(window);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(1, "PageJobsHost", "JobNameInput")]
    [InlineData(2, "PageProjectsHost", "ProjectNameInput")]
    [InlineData(3, "PageSkillsHost", "SkillNameInput")]
    [InlineData(4, "PageAgentsHost", "LumiNameInput")]
    [InlineData(5, "PageMemoriesHost", "MemoryKeyInput")]
    [InlineData(6, "PageMcpServersHost", "McpNameInput")]
    public async Task ReopeningAnEditorKeepsItsSelectionAndDraft(int index, string hostName, string fieldName)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            using var main = CreateMain();
            var window = Show(main);
            try
            {
                main.SelectedNavIndex = index;
                SelectDetail(main, index);
                Pump(window);
                var field = Page(window, hostName).GetVisualDescendants().OfType<TextBox>().Single(input => input.Name == fieldName);
                Assert.NotNull(field);
                field.Text = "Unsaved draft";
                Pump(window);
                main.SelectedNavIndex = 0;
                Pump(window);
                Assert.Null(Host(window, hostName).Content);
                main.SelectedNavIndex = index;
                Pump(window);
                Assert.Equal("Unsaved draft", Page(window, hostName).GetVisualDescendants().OfType<TextBox>().Single(input => input.Name == fieldName).Text);
                Assert.NotNull(SelectedItem(main, index));
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(1, "PageJobsHost", "JobNameInput")]
    [InlineData(2, "PageProjectsHost", "ProjectNameInput")]
    [InlineData(3, "PageSkillsHost", "SkillNameInput")]
    [InlineData(4, "PageAgentsHost", "LumiNameInput")]
    [InlineData(5, "PageMemoriesHost", "MemoryKeyInput")]
    [InlineData(6, "PageMcpServersHost", "McpNameInput")]
    public async Task ANewUnsavedItemSurvivesLeavingAndReopening(int index, string hostName, string fieldName)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            using var main = CreateMain();
            var window = Show(main);
            try
            {
                main.SelectedNavIndex = index;
                switch (index)
                {
                    case 1: main.JobsVM.NewJobCommand.Execute(null); break;
                    case 2: main.ProjectsVM.NewProjectCommand.Execute(null); break;
                    case 3: main.SkillsVM.NewSkillCommand.Execute(null); break;
                    case 4: main.AgentsVM.NewAgentCommand.Execute(null); break;
                    case 5: main.MemoriesVM.NewMemoryCommand.Execute(null); break;
                    case 6: main.McpServersVM.NewServerCommand.Execute(null); break;
                }
                Pump(window);
                Page(window, hostName).GetVisualDescendants().OfType<TextBox>().Single(input => input.Name == fieldName).Text = "New unsaved item";
                Pump(window);
                main.SelectedNavIndex = 0;
                Pump(window);
                main.SelectedNavIndex = index;
                Pump(window);
                Assert.Equal("New unsaved item", Page(window, hostName).GetVisualDescendants().OfType<TextBox>().Single(input => input.Name == fieldName).Text);
                Assert.Null(SelectedItem(main, index));
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DiscardingALumisChangesKeepsThePlaceInItsTools()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var main = CreateMain();
            var window = Show(main);
            try
            {
                main.SelectedNavIndex = 4;
                SelectDetail(main, 4);
                Pump(window);
                var page = Page(window, "PageAgentsHost");
                await ManagementPage.Find<ProgressiveItemsControl>(page, "LumiToolGroups")!.ShowThroughAsync(main.AgentsVM.ToolGroups[^1]);
                window.UpdateLayout();
                var scroll = ManagementPage.Find<ScrollViewer>(page, "LumiDetailScroll")!;
                scroll.Offset = new Vector(0, scroll.Extent.Height);
                var place = scroll.Offset.Y;
                Assert.True(place > scroll.Viewport.Height);

                main.AgentsVM.AvailableTools[^1].IsSelected = false;
                Assert.True(main.AgentsVM.HasUnsavedChanges);
                main.AgentsVM.DiscardChangesCommand.Execute(null);
                Pump(window);

                Assert.False(main.AgentsVM.HasUnsavedChanges);
                Assert.True(main.AgentsVM.AvailableTools[^1].IsSelected);
                Assert.Equal(place, scroll.Offset.Y);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ReleasingTheJobEditorDoesNotChangeNumericOrTextBuffers()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            using var main = CreateMain();
            var window = Show(main);
            try
            {
                main.SelectedNavIndex = 1;
                main.JobsVM.SelectedJob = main.DataStore.Data.BackgroundJobs[0];
                main.JobsVM.IsEditing = true;
                main.JobsVM.EditName = "Unsent job edit";
                main.JobsVM.EditIntervalMinutes = 37;
                main.JobsVM.EditMonthlyDay = 23;
                Pump(window);
                main.SelectedNavIndex = 0;
                Pump(window);
                Assert.Equal("Unsent job edit", main.JobsVM.EditName);
                Assert.Equal(37, main.JobsVM.EditIntervalMinutes);
                Assert.Equal(23, main.JobsVM.EditMonthlyDay);
                Assert.True(main.JobsVM.IsEditing);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TheSaveShortcutSavesAJobOnlyWhenItWasEdited()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            using var main = CreateMain();
            var chat = new Chat { Id = Guid.NewGuid(), Title = "Builds" };
            main.DataStore.Data.Chats.Add(chat);
            var job = main.DataStore.Data.BackgroundJobs[0];
            job.ChatId = chat.Id;
            job.Prompt = "Check the nightly build.";
            var stored = job.UpdatedAt;
            var window = Show(main);
            try
            {
                main.SelectedNavIndex = 1;
                main.JobsVM.SelectedJob = job;
                Pump(window);
                var page = Page(window, "PageJobsHost");

                // Saving moves a job's schedule anchor, so an unedited job is left as it is.
                PressSave(page);
                Assert.Equal(stored, job.UpdatedAt);
                Assert.False(main.JobsVM.ShowSavedToast);

                main.JobsVM.EditName = "Nightly build check";
                PressSave(page);
                Assert.Equal("Nightly build check", job.Name);
                Assert.False(main.JobsVM.HasUnsavedWork);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LibraryKeepsItsSelectionAndTwoWayFilters()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var main = CreateMain();
            main.DataStore.Data.Chats.Add(new Chat
            {
                Title = "Sources",
                Messages = [new ChatMessage
                {
                    Role = "assistant", Content = "A reference.",
                    Sources = [new SearchSource { Url = "https://example.com/reference", Title = "Reference" }]
                }]
            });
            await main.LibraryVM.RefreshCommand.ExecuteAsync(null);
            var window = Show(main);
            try
            {
                main.SelectedNavIndex = 8;
                main.LibraryVM.SelectedSortIndex = 1;
                main.LibraryVM.SelectedTimeRangeOption = main.LibraryVM.TimeRanges[1];
                var selected = Assert.Single(main.LibraryVM.Items);
                main.LibraryVM.SelectedItem = selected;
                Pump(window);
                main.SelectedNavIndex = 0;
                Pump(window);
                Assert.Same(selected, main.LibraryVM.SelectedItem);
                Assert.Equal(1, main.LibraryVM.SelectedSortIndex);
                Assert.Same(main.LibraryVM.TimeRanges[1], main.LibraryVM.SelectedTimeRangeOption);
                main.SelectedNavIndex = 8;
                Pump(window);
                Assert.Same(selected, Page(window, "PageLibraryHost").FindControl<ListBox>("LibraryList")!.SelectedItem);
                Assert.Equal(1, main.LibraryVM.SelectedSortIndex);
                Assert.Same(main.LibraryVM.TimeRanges[1], main.LibraryVM.SelectedTimeRangeOption);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PopulatedLibraryReleasesPooledGridOwnershipWhileKeepingItsState()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var main = CreateMain(showAnimations: true);
            AddLibraryArtifacts(main);
            await main.LibraryVM.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(2192, main.LibraryVM.ScannedChats);
            Assert.Equal(6278, main.LibraryVM.Items.Count);
            Assert.Equal(7, main.LibraryVM.Highlights.Count);
            var window = Show(main);
            window.Width = 1000;
            try
            {
                var ownership = VisitAndLeavePopulatedLibrary(window, main);
                var released = ownership.Released.ToList();
                for (var visit = 0; visit < 2; visit++)
                {
                    main.SelectedNavIndex = MainViewModel.LibraryNavIndex;
                    Pump(window);
                    AssertPopulatedLibraryState(window, main, ownership.Selected, ownership.Offset);
                    released.AddRange(LeavePage(window, main, "PageLibraryHost"));
                }

                await CollectAsync();
                Assert.Null(typeof(ColumnDefinition).BaseType!
                    .GetProperty("Parent", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(ownership.Column));
                Assert.Null(typeof(AvaloniaObject)
                    .GetProperty("InheritanceParent", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(ownership.Column));
                Assert.All(released, reference => Assert.False(reference.IsAlive));
                Assert.Equal(6271, main.LibraryVM.Items.Count);
                Assert.Same(ownership.Selected, main.LibraryVM.SelectedItem);
                Assert.True(main.DataStore.Data.Settings.ShowAnimations);
                // An active Grid can reuse this real layout buffer without overwriting its upper half.
                GC.KeepAlive(ownership.Buffer);
                GC.KeepAlive(ownership.Column);
                GC.KeepAlive(main);
                GC.KeepAlive(window);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task InactiveSidebarLetsGoOfRowsWithoutClearingTheSelection()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            using var main = CreateMain();
            var window = Show(main);
            try
            {
                var sidebar = window.FindControl<Panel>("SidebarProjects")!;
                var list = window.FindControl<ListBox>("ProjectsListBox")!;
                Assert.Null(sidebar.DataContext);
                Assert.Empty(list.Items);
                main.SelectedNavIndex = 2;
                SelectDetail(main, 2);
                main.ProjectsVM.SearchQuery = "Project";
                Pump(window);
                var selected = main.ProjectsVM.SelectedProject;
                Assert.Same(main.ProjectsVM, sidebar.DataContext);
                Assert.Same(selected, list.SelectedItem);
                Assert.NotEmpty(list.Items);
                main.SelectedNavIndex = 0;
                Pump(window);
                Assert.Null(sidebar.DataContext);
                Assert.Empty(list.Items);
                Assert.Same(selected, main.ProjectsVM.SelectedProject);
                Assert.Equal("Project", main.ProjectsVM.SearchQuery);
                main.SelectedNavIndex = 2;
                Pump(window);
                Assert.Same(selected, list.SelectedItem);
                Assert.Equal("Project", window.FindControl<TextBox>("ProjectsSidebarSearchBox")!.Text);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ReopeningTheSameDetailRestoresScrollButAnotherItemStartsAtTheTop()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            using var main = CreateMain();
            var window = Show(main);
            try
            {
                main.SelectedNavIndex = 2;
                SelectDetail(main, 2);
                Pump(window);
                var scroll = ProjectScroll(window);
                scroll.Offset = new Vector(0, 250);
                Pump(window);
                var offset = scroll.Offset.Y;
                Assert.True(offset > 100);
                main.SelectedNavIndex = 0;
                Pump(window);
                main.SelectedNavIndex = 2;
                Pump(window);
                Assert.InRange(ProjectScroll(window).Offset.Y,
                    offset - 1, offset + 1);
                main.SelectedNavIndex = 0;
                Pump(window);
                main.ProjectsVM.SelectedProject = main.ProjectsVM.Projects[1];
                main.SelectedNavIndex = 2;
                Pump(window);
                Assert.Equal(0, ProjectScroll(window).Offset.Y);

                ProjectScroll(window).Offset = new Vector(0, 250);
                Pump(window);
                Assert.True(ProjectScroll(window).Offset.Y > 100);
                main.ProjectsVM.SelectedProject = main.ProjectsVM.Projects[0];
                Pump(window);
                Assert.Equal(0, ProjectScroll(window).Offset.Y);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    /// <summary>A page's editor is more than half of its elements. A visit that opens nothing doesn't pay for it.</summary>
    [Theory]
    [InlineData(2, "PageProjectsHost", "ProjectDetail", "ProjectNameInput")]
    [InlineData(3, "PageSkillsHost", "SkillDetail", "SkillNameInput")]
    [InlineData(4, "PageAgentsHost", "LumiDetail", "LumiNameInput")]
    [InlineData(5, "PageMemoriesHost", "MemoryDetail", "MemoryKeyInput")]
    [InlineData(6, "PageMcpServersHost", "McpDetail", "McpNameInput")]
    public async Task AnEditorIsBuiltWhenItFirstOpensAndThenKept(int index, string hostName, string detailName, string fieldName)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            using var main = CreateMain();
            var window = Show(main);
            try
            {
                main.SelectedNavIndex = index;
                Pump(window);
                var page = Page(window, hostName);
                // Everything a page keeps for later: the editor, a plugin's read-only page, the project briefs.
                Assert.All(page.GetVisualDescendants().OfType<OptionalPart>(), part => Assert.Null(part.Child));
                var detail = page.FindControl<OptionalPart>(detailName)!;
                Assert.False(detail.IsVisible);
                Assert.Null(ManagementPage.Find<TextBox>(page, fieldName));

                SelectDetail(main, index);
                Pump(window);
                Assert.True(detail.IsVisible);
                var editor = detail.Child;
                Assert.True(ManagementPage.Find<TextBox>(page, fieldName)!.IsEffectivelyVisible);

                switch (index)
                {
                    case 2: main.ProjectsVM.CloseDetailCommand.Execute(null); break;
                    case 3: main.SkillsVM.CloseDetailCommand.Execute(null); break;
                    case 4: main.AgentsVM.CloseDetailCommand.Execute(null); break;
                    case 5: main.MemoriesVM.CloseDetailCommand.Execute(null); break;
                    case 6: main.McpServersVM.CloseDetailCommand.Execute(null); break;
                }
                Pump(window);
                Assert.False(detail.IsVisible);
                SelectDetail(main, index);
                Pump(window);
                Assert.Same(editor, detail.Child);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(2, "PageProjectsHost", "ProjectNameInput")]
    [InlineData(3, "PageSkillsHost", "SkillNameInput")]
    [InlineData(4, "PageAgentsHost", "LumiNameInput")]
    public async Task ANewItemTakesTheKeyboardForItsNameAlsoWhenItsEditorIsNew(int index, string hostName, string fieldName)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            using var main = CreateMain();
            var window = Show(main);
            try
            {
                main.SelectedNavIndex = index;
                Pump(window);
                switch (index)
                {
                    case 2: main.ProjectsVM.NewProjectCommand.Execute(null); break;
                    case 3: main.SkillsVM.NewSkillCommand.Execute(null); break;
                    case 4: main.AgentsVM.NewAgentCommand.Execute(null); break;
                }
                Pump(window);
                var name = ManagementPage.Find<TextBox>(Page(window, hostName), fieldName)!;
                Assert.True(name.IsFocused);

                // Saving without a name points at the field instead of doing nothing.
                window.FocusManager.Focus(null);
                Assert.False(name.IsFocused);
                PressSave(Page(window, hostName));
                Assert.True(name.IsFocused);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AskingForAProjectsSandboxScrollsItsNewEditorThere()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            using var main = CreateMain();
            var window = Show(main);
            // Short enough that the section starts below the fold.
            window.Height = 480;
            try
            {
                main.ProjectsVM.OpenSandbox(main.ProjectsVM.Projects[0].Id);
                main.SelectedNavIndex = 2;
                Pump(window);
                Assert.False(main.ProjectsVM.IsRevealingSandbox);
                Assert.True(ProjectScroll(window).Offset.Y > 100);

                main.ProjectsVM.CloseDetailCommand.Execute(null);
                main.ProjectsVM.OpenSandbox(main.ProjectsVM.Projects[1].Id);
                Pump(window);
                Assert.True(ProjectScroll(window).Offset.Y > 100);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AnInactivePageCannotBeConstructedBeforeNavigation()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            using var main = CreateMain();
            var window = Show(main);
            try
            {
                main.SelectedNavIndex = 2;
                Pump(window);
                typeof(MainWindow).GetMethod("EnsurePageViewLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, [MainViewModel.LibraryNavIndex]);
                Pump(window);
                Assert.Equal(2, main.SelectedNavIndex);
                Assert.Null(Host(window, "PageLibraryHost").Content);
                Assert.Null(window.FindControl<Panel>("SidebarLibrary")!.DataContext);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    private static MainViewModel CreateMain(bool showAnimations = false)
    {
        Loc.Load("en");
        var instructions = string.Join('\n', Enumerable.Repeat("Keep the project instructions and the current draft.", 100));
        var data = new AppData
        {
            Settings = new UserSettings
            {
                IsOnboarded = true, AutoSaveChats = false, EnableMemoryAutoSave = false,
                EnableDailyBriefs = false, AllowAppSetupSuggestions = false, ShowAnimations = showAnimations,
            },
            Projects = [new Project { Name = "Project one", Instructions = instructions }, new Project { Name = "Project two", Instructions = instructions }],
            Skills = [new Skill { Name = "Skill", Content = "# Instructions" }],
            Agents = [new LumiAgent { Name = "Agent" }],
            Memories = [new Memory { Key = "Memory", Content = "A saved fact" }],
            McpServers = [new McpServer { Name = "Connector", Command = "example" }],
            BackgroundJobs = [new BackgroundJob { Name = "Watcher", IsEnabled = false }],
        };
        return new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
    }

    private static MainWindow Show(MainViewModel main)
    {
        var window = new MainWindow { DataContext = main, Width = 1100, Height = 820 };
        window.Show();
        return window;
    }

    private static ContentControl Host(MainWindow window, string name) => window.FindControl<ContentControl>(name)!;
    private static Control Page(MainWindow window, string hostName) => (Control)Host(window, hostName).Content!;
    private static ScrollViewer ProjectScroll(MainWindow window)
        => ManagementPage.Find<ScrollViewer>(Page(window, "PageProjectsHost"), "ProjectDetailScroll")!;

    private static void AddLibraryArtifacts(MainViewModel main)
    {
        var now = DateTimeOffset.UtcNow;
        var nextArtifact = 0;
        for (var chatIndex = 0; chatIndex < 2192; chatIndex++)
        {
            var sources = new List<SearchSource>();
            for (var item = 0; item < (chatIndex < 1887 ? 3 : 2); item++)
            {
                var artifact = nextArtifact++;
                sources.Add(new SearchSource
                {
                    Url = $"https://example.com/library/{artifact}",
                    Title = $"Library artifact {artifact:D4}",
                    Snippet = "A bounded synthetic Library source."
                });
            }
            main.DataStore.Data.Chats.Add(new Chat
            {
                Title = $"Library source chat {chatIndex}",
                UpdatedAt = now,
                Messages = [new ChatMessage { Role = "assistant", Timestamp = now, Sources = sources }]
            });
        }
        main.DataStore.Data.Chats[0].Messages.Add(new ChatMessage
        {
            Role = "user",
            Timestamp = now,
            Attachments = Enumerable.Range(0, 7)
                .Select(index => Path.Combine(Path.GetTempPath(), "lumi-library-missing-fixture", $"image-{index}.png"))
                .ToList()
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference[] Released, Array Buffer, ColumnDefinition Column, LibraryItemViewModel Selected, Vector Offset)
        VisitAndLeavePopulatedLibrary(MainWindow window, MainViewModel main)
    {
        main.SelectedNavIndex = MainViewModel.LibraryNavIndex;
        Pump(window);
        var page = Page(window, "PageLibraryHost");
        var list = page.FindControl<ListBox>("LibraryList")!;
        Assert.True(list.IsEffectivelyVisible);
        Assert.Equal(6278, list.Items.Count);
        Assert.InRange(list.GetVisualDescendants().OfType<ListBoxItem>().Count(), 1, 200);
        var search = page.FindControl<TextBox>("LibrarySearchBox")!;
        var header = search.GetVisualAncestors().OfType<Grid>().First();
        var column = header.ColumnDefinitions[0];
        Assert.Equal(420, column.MaxWidth);
        // Keep the real scratch buffer alive and seed the retained definition explicitly; the weak
        // pool's lifetime and the slots a particular layout happens to fill are not a contract.
        var buffer = Assert.IsAssignableFrom<Array>(typeof(Grid)
            .GetProperty("TempDefinitions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(header));
        buffer.SetValue(column, buffer.Length / 2);

        search.Text = "Library artifact";
        main.LibraryVM.Kinds.Single(option => option.Id == nameof(LibraryArtifactKind.Link)).SelectCommand.Execute(null);
        page.FindControl<ComboBox>("LibrarySortBox")!.SelectedIndex = 1;
        var selected = main.LibraryVM.Items[8];
        list.SelectedItem = selected;
        Pump(window);
        Assert.Equal(6271, list.Items.Count);
        Assert.Equal(2, main.LibraryVM.ActiveFilters.Count);
        Assert.Same(selected, main.LibraryVM.SelectedItem);
        Assert.True(page.FindControl<ScrollViewer>("LibraryDetailScroll")!.IsEffectivelyVisible);
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        scroll.Offset = new Vector(0, 400);
        Pump(window);
        var offset = scroll.Offset;
        Assert.True(offset.Y > 100);
        var released = LeavePage(window, main, "PageLibraryHost");
        Assert.Null(Host(window, "PageLibraryHost").Content);
        return (released, buffer, column, selected, offset);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AssertPopulatedLibraryState(MainWindow window, MainViewModel main, LibraryItemViewModel selected, Vector offset)
    {
        var page = Page(window, "PageLibraryHost");
        Assert.Same(main.LibraryVM, page.DataContext);
        var list = page.FindControl<ListBox>("LibraryList")!;
        Assert.Equal(6271, list.Items.Count);
        Assert.Same(selected, list.SelectedItem);
        Assert.Equal("Library artifact", page.FindControl<TextBox>("LibrarySearchBox")!.Text);
        Assert.Equal(1, page.FindControl<ComboBox>("LibrarySortBox")!.SelectedIndex);
        Assert.True(page.FindControl<ScrollViewer>("LibraryDetailScroll")!.IsEffectivelyVisible);
        Assert.Equal(2, main.LibraryVM.ActiveFilters.Count);
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        Assert.InRange(scroll.Offset.Y, offset.Y - 1, offset.Y + 1);
        Assert.InRange(list.GetVisualDescendants().OfType<ListBoxItem>().Count(), 1, 200);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object? PageModel(MainWindow window, string hostName) => Page(window, hostName).DataContext;

    private static void SelectDetail(MainViewModel main, int index)
    {
        switch (index)
        {
            case 1: main.JobsVM.SelectedJob = main.JobsVM.Jobs[0]; break;
            case 2: main.ProjectsVM.SelectedProject = main.ProjectsVM.Projects[0]; break;
            case 3: main.SkillsVM.SelectedSkill = main.SkillsVM.Skills[0]; break;
            case 4: main.AgentsVM.SelectedAgent = main.AgentsVM.Agents[0]; break;
            case 5: main.MemoriesVM.SelectedMemory = main.MemoriesVM.Memories[0]; break;
            case 6: main.McpServersVM.SelectedServer = main.McpServersVM.Servers[0]; break;
        }
    }

    private static object? SelectedItem(MainViewModel main, int index) => index switch
    {
        1 => main.JobsVM.SelectedJob,
        2 => main.ProjectsVM.SelectedProject, 3 => main.SkillsVM.SelectedSkill,
        4 => main.AgentsVM.SelectedAgent, 5 => main.MemoriesVM.SelectedMemory,
        6 => main.McpServersVM.SelectedServer, _ => null
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] LeavePage(MainWindow window, MainViewModel main, string hostName)
    {
        var page = Page(window, hostName);
        var child = page.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var references = child is null ? new[] { new WeakReference(page) } : [new WeakReference(page), new WeakReference(child)];
        main.SelectedNavIndex = 0;
        Pump(window);
        return references;
    }

    private static void Pump(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void PressSave(Control page) => page.RaiseEvent(new KeyEventArgs
    {
        RoutedEvent = InputElement.KeyDownEvent,
        Key = Key.S,
        KeyModifiers = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control
    });

    private static async Task CollectAsync()
    {
        for (var pass = 0; pass < 8; pass++)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(40);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
    }
}
