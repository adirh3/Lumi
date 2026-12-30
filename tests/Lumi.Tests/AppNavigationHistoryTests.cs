using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Capabilities;
using Lumi.Services.Discover;
using Lumi.ViewModels;
using Lumi.Views;
using Lumi.Views.Controls;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class AppNavigationHistoryTests
{
    [Fact]
    public Task BackAndForward_FollowEveryPlaceInTheNavigationBar() => Run(async (vm, _) =>
    {
        int[] pages = [0, MainViewModel.LibraryNavIndex, 1, 4, 7];
        foreach (var page in pages.Skip(1))
        {
            vm.SetNavCommand.Execute(page.ToString());
            await Settle();
        }

        foreach (var page in pages.Reverse().Skip(1))
        {
            Assert.True(await vm.TryNavigateHistoryAsync(-1));
            await Settle();
            Assert.Equal(page, vm.SelectedNavIndex);
        }
        Assert.False(await vm.TryNavigateHistoryAsync(-1));

        foreach (var page in pages.Skip(1))
        {
            Assert.True(await vm.TryNavigateHistoryAsync(1));
            await Settle();
            Assert.Equal(page, vm.SelectedNavIndex);
        }
        Assert.False(await vm.TryNavigateHistoryAsync(1));
    });

    [Fact]
    public Task SettingsAndMemories_RestoreSubpagesCategoriesAndDetails() => Run(async (vm, data) =>
    {
        vm.OpenSettingsCommand.Execute(null);
        await Settle();
        vm.SettingsVM.SelectedPageIndex = 3;
        await Settle();
        vm.SettingsVM.SelectedPageIndex = SettingsViewModel.MemoriesPageIndex;
        await Settle();
        vm.MemoriesVM.CategoryFilter = "Work";
        await Settle();
        vm.MemoriesVM.EditMemoryCommand.Execute(data.Memories[0]);
        await Settle();

        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(MainViewModel.MemoriesNavIndex, vm.SelectedNavIndex);
        Assert.False(vm.MemoriesVM.IsEditing);
        Assert.Equal("Work", vm.MemoriesVM.CategoryFilter);

        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Null(vm.MemoriesVM.CategoryFilter);

        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(7, vm.SelectedNavIndex);
        Assert.Equal(3, vm.SettingsVM.SelectedPageIndex);
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(0, vm.SettingsVM.SelectedPageIndex);

        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Equal(3, vm.SettingsVM.SelectedPageIndex);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Equal(MainViewModel.MemoriesNavIndex, vm.SelectedNavIndex);
        Assert.Equal(SettingsViewModel.MemoriesPageIndex, vm.SettingsVM.SelectedPageIndex);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Equal("Work", vm.MemoriesVM.CategoryFilter);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Same(data.Memories[0], vm.MemoriesVM.SelectedMemory);
        Assert.True(vm.MemoriesVM.IsEditing);
    });

    [Fact]
    public Task SettingsSearch_RestoresTheQueryWithoutAHistoryEntryForEveryKeystroke() => Run(async (vm, _) =>
    {
        vm.OpenSettingsCommand.Execute(null);
        await Settle();
        vm.SettingsVM.SelectedPageIndex = 3;
        await Settle();
        vm.SettingsVM.SearchQuery = "app";
        await Settle();
        vm.SettingsVM.SearchQuery = "appearance";
        await Settle();

        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(3, vm.SettingsVM.SelectedPageIndex);
        Assert.False(vm.SettingsVM.IsSearching);
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(0, vm.SettingsVM.SelectedPageIndex);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Equal("appearance", vm.SettingsVM.SearchQuery);

        vm.SettingsVM.SelectedPageIndex = SettingsViewModel.MemoriesPageIndex;
        await Settle();
        vm.SettingsVM.SearchQuery = "permissions";
        await Settle();
        Assert.Equal(7, vm.SelectedNavIndex);
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(MainViewModel.MemoriesNavIndex, vm.SelectedNavIndex);
        Assert.False(vm.SettingsVM.IsSearching);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Equal(7, vm.SelectedNavIndex);
        Assert.Equal("permissions", vm.SettingsVM.SearchQuery);
    });

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public Task ManagementPages_RestoreOverviewExistingItemsAndNewEditors(int page) => Run(async (vm, data) =>
    {
        vm.SelectedNavIndex = page;
        await Settle();
        switch (page)
        {
            case 2: vm.ProjectsVM.OpenById(data.Projects[0].Id); break;
            case 3: vm.SkillsVM.OpenById(data.Skills[0].Id); break;
            case 4: vm.AgentsVM.OpenById(data.Agents[0].Id); break;
            case 5: vm.MemoriesVM.EditMemoryCommand.Execute(data.Memories[0]); break;
            case 6: vm.McpServersVM.OpenById(data.McpServers[0].Id); break;
        }
        await Settle();
        var existing = CurrentEditor(vm, page);
        Assert.NotNull(existing.Id);
        Assert.True(existing.IsEditing);

        IRelayCommand create = page switch
        {
            2 => vm.ProjectsVM.NewProjectCommand,
            3 => vm.SkillsVM.NewSkillCommand,
            4 => vm.AgentsVM.NewAgentCommand,
            5 => vm.MemoriesVM.NewMemoryCommand,
            6 => vm.McpServersVM.NewServerCommand,
            _ => throw new ArgumentOutOfRangeException(nameof(page)),
        };
        create.Execute(null);
        await Settle();
        Assert.Equal((null, true), CurrentEditor(vm, page));

        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(existing, CurrentEditor(vm, page));
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal((null, false), CurrentEditor(vm, page));

        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Equal(existing, CurrentEditor(vm, page));
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Equal((null, true), CurrentEditor(vm, page));
    });

    [Fact]
    public Task CrossPageLinks_AreOneDestination_AndKeepTheUnchangedEditorDraft() => Run(async (vm, data) =>
    {
        vm.SelectedNavIndex = MainViewModel.MemoriesNavIndex;
        await Settle();
        var memory = data.Memories[0];
        memory.Scope = MemoryScopes.Project;
        memory.ProjectId = data.Projects[0].Id;
        vm.MemoriesVM.EditMemoryCommand.Execute(memory);
        await Settle();
        vm.MemoriesVM.EditContent = "An unsaved edit";

        vm.MemoriesVM.OpenProjectCommand.Execute(null);
        await Settle();
        Assert.Equal(2, vm.SelectedNavIndex);
        Assert.Same(data.Projects[0], vm.ProjectsVM.SelectedProject);

        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(MainViewModel.MemoriesNavIndex, vm.SelectedNavIndex);
        Assert.Same(memory, vm.MemoriesVM.SelectedMemory);
        Assert.Equal("An unsaved edit", vm.MemoriesVM.EditContent);
        Assert.True(vm.MemoriesVM.HasUnsavedChanges);

        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Equal(2, vm.SelectedNavIndex);
        Assert.Same(data.Projects[0], vm.ProjectsVM.SelectedProject);
    });

    [Fact]
    public Task ABriefOpensFromItsProject_AndBackStepsThroughIt() => Run(async (vm, data) =>
    {
        var project = data.Projects[0];
        data.Briefs.Add(new ContextBrief { ProjectId = project.Id, Content = "## Now\n- Shipping 1.0 next week (\"Release\", Oct 21)" });
        vm.SelectedNavIndex = 2;
        await Settle();
        vm.ProjectsVM.OpenById(project.Id);
        await Settle();
        Assert.True(vm.ProjectsVM.HasProjectBrief);

        vm.ProjectsVM.OpenBriefCommand.Execute(null);
        await Settle();
        Assert.Equal(MainViewModel.MemoriesNavIndex, vm.SelectedNavIndex);
        Assert.Equal(project.Id, vm.MemoriesVM.Briefs.SelectedBrief?.ProjectId);

        // Closing the brief is a step of its own, like closing a memory.
        vm.MemoriesVM.Briefs.CloseCommand.Execute(null);
        await Settle();
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(project.Id, vm.MemoriesVM.Briefs.SelectedBrief?.ProjectId);
        Assert.False(vm.MemoriesVM.IsEditing);
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(2, vm.SelectedNavIndex);
        Assert.Same(project, vm.ProjectsVM.SelectedProject);

        // A memory opened while a brief is open takes its place rather than showing beside it.
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.True(vm.MemoriesVM.Briefs.IsOpen);
        vm.MemoriesVM.EditMemoryCommand.Execute(data.Memories[0]);
        await Settle();
        Assert.False(vm.MemoriesVM.Briefs.IsOpen);
    });

    [Fact]
    public Task Back_SkipsABriefClearedSinceItWasOpen() => Run(async (vm, data) =>
    {
        var project = data.Projects[0];
        data.Briefs.Add(new ContextBrief { ProjectId = project.Id, Content = "## Now\n- Shipping 1.0 next week (\"Release\", Oct 21)" });
        vm.SelectedNavIndex = 2;
        await Settle();
        vm.ProjectsVM.OpenById(project.Id);
        await Settle();
        vm.ProjectsVM.OpenBriefCommand.Execute(null);
        await Settle();

        vm.MemoriesVM.Briefs.RequestClearCommand.Execute(null);
        vm.MemoriesVM.Briefs.ConfirmClearCommand.Execute(null);
        await Settle();
        Assert.False(vm.ProjectsVM.HasProjectBrief);

        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(2, vm.SelectedNavIndex);
        Assert.Same(project, vm.ProjectsVM.SelectedProject);
    });

    [Fact]
    public Task Discover_RestoresFiltersSourcesAndCardDetails() => Run(async (vm, _) =>
    {
        vm.SelectedNavIndex = MainViewModel.DiscoverNavIndex;
        await Settle();
        vm.DiscoverVM.ApplyPlugins(
            [new PluginListing("test-helper", "market", "A helper", "1.0", null, null, null, null, null, [], null)], []);
        vm.DiscoverVM.ShowAllCommand.Execute(null);
        var card = Assert.Single(vm.DiscoverVM.PluginPreview);

        vm.DiscoverVM.ShowPluginsCommand.Execute(null);
        await Settle();
        card.OpenCommand.Execute(null);
        await Settle();
        vm.DiscoverVM.ShowSourcesCommand.Execute(null);
        await Settle();

        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(DiscoverFilter.Plugins, vm.DiscoverVM.Filter);
        Assert.Same(card, vm.DiscoverVM.OpenCard);
        Assert.True(vm.DiscoverVM.IsViewingDetail);
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(DiscoverFilter.Plugins, vm.DiscoverVM.Filter);
        Assert.False(vm.DiscoverVM.IsViewingDetail);
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(DiscoverFilter.All, vm.DiscoverVM.Filter);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Same(card, vm.DiscoverVM.OpenCard);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Equal(DiscoverFilter.Sources, vm.DiscoverVM.Filter);
        Assert.False(vm.DiscoverVM.IsViewingDetail);

        vm.DiscoverVM.ShowPluginsCommand.Execute(null);
        await Settle();
        vm.DiscoverVM.SearchQuery = "test";
        await Settle();
        vm.DiscoverVM.SearchQuery = "test-helper";
        await Settle();
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(DiscoverFilter.Plugins, vm.DiscoverVM.Filter);
        Assert.Equal("", vm.DiscoverVM.SearchQuery);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Equal("test-helper", vm.DiscoverVM.SearchQuery);
    });

    [Fact]
    public Task Library_RestoresCollectionFiltersAndThePreview() => Run(async (vm, data) =>
    {
        // Library search includes the full path, so keep the host's temp directory name out of the fixture.
        var attachmentRoot = Path.GetPathRoot(Path.GetTempPath())!;
        data.Chats[0].Messages[0].Attachments =
            [Path.Combine(attachmentRoot, "navigation-photo.png"), Path.Combine(attachmentRoot, "navigation-report.pdf")];
        await vm.LibraryVM.EnsureLoadedAsync();
        vm.SelectedNavIndex = MainViewModel.LibraryNavIndex;
        await Settle();
        vm.LibraryVM.Kinds.Single(option => option.Id == nameof(LibraryArtifactKind.Image)).SelectCommand.Execute(null);
        await Settle();
        var item = Assert.Single(vm.LibraryVM.Items);
        item.SelectCommand.Execute(null);
        await Settle();

        vm.LibraryVM.SearchQuery = "repor";
        await Settle();
        vm.LibraryVM.SearchQuery = "report";
        await Settle();
        Assert.Empty(vm.LibraryVM.Items);
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Same(item, vm.LibraryVM.SelectedItem);
        Assert.Equal("", vm.LibraryVM.SearchQuery);
        Assert.Single(vm.LibraryVM.Items);

        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Null(vm.LibraryVM.SelectedItem);
        Assert.True(vm.LibraryVM.HasActiveFilters);
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.False(vm.LibraryVM.HasActiveFilters);
        Assert.Equal(2, vm.LibraryVM.Items.Count);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Same(item, vm.LibraryVM.SelectedItem);
        Assert.True(item.IsSelected);
        Assert.Single(vm.LibraryVM.Items);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Equal("report", vm.LibraryVM.SearchQuery);
        Assert.Null(vm.LibraryVM.SelectedItem);
        Assert.Empty(vm.LibraryVM.Items);
    });

    [Fact]
    public Task ReturningToAnUnchangedLibrary_DoesNotRebuildItsRows() => Run(async (vm, data) =>
    {
        data.Chats[0].Messages[0].Attachments = [Path.Combine(Path.GetTempPath(), "navigation-photo.png")];
        await vm.LibraryVM.EnsureLoadedAsync();
        vm.SelectedNavIndex = MainViewModel.LibraryNavIndex;
        await Settle();
        var item = Assert.Single(vm.LibraryVM.Items);
        item.SelectCommand.Execute(null);
        await Settle();
        vm.OpenSettingsCommand.Execute(null);
        await Settle();

        var resets = 0;
        vm.LibraryVM.Items.CollectionChanged += (_, _) => resets++;
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        await Settle();
        Assert.Equal(0, resets);
        Assert.Same(item, vm.LibraryVM.SelectedItem);
    });

    [Fact]
    public Task Jobs_RestoreTheOverviewTheSelectedJobAndNewEditor() => Run(async (vm, data) =>
    {
        vm.SelectedNavIndex = 1;
        await Settle();
        Assert.Null(vm.JobsVM.SelectedJob);
        Assert.True(vm.JobsVM.ShowOverview);
        vm.JobsVM.SelectedJob = data.BackgroundJobs[0];
        await Settle();
        vm.JobsVM.SelectedJob = data.BackgroundJobs[1];
        await Settle();
        vm.JobsVM.NewJobCommand.Execute(null);
        await Settle();

        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Same(data.BackgroundJobs[1], vm.JobsVM.SelectedJob);
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Same(data.BackgroundJobs[0], vm.JobsVM.SelectedJob);
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Null(vm.JobsVM.SelectedJob);
        Assert.True(vm.JobsVM.ShowOverview);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Same(data.BackgroundJobs[0], vm.JobsVM.SelectedJob);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Null(vm.JobsVM.SelectedJob);
        Assert.True(vm.JobsVM.IsEditing);
    });

    [Fact]
    public Task Jobs_GoingBackFromANewJob_LeavesNothingOfItBehind() => Run(async (vm, data) =>
    {
        vm.SelectedNavIndex = 1;
        await Settle();
        vm.JobsVM.NewJobCommand.Execute(null);
        await Settle();
        vm.JobsVM.SaveJobCommand.Execute(null);
        Assert.True(vm.JobsVM.HasValidationMessage);

        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.True(vm.JobsVM.ShowOverview);
        Assert.False(vm.JobsVM.HasValidationMessage);

        // A job named afterwards, by a wake or a detached chat window, still opens.
        vm.ShowAutomations(data.BackgroundJobs[1].Id);
        Assert.Same(data.BackgroundJobs[1], vm.JobsVM.SelectedJob);
        Assert.True(vm.JobsVM.IsEditing);
    });

    [Fact]
    public Task ChatHistory_StillRestoresChatsAndProjectFilters() => Run(async (vm, data) =>
    {
        Assert.True(await vm.OpenChatByIdAsync(data.Chats[0].Id));
        await Settle();
        vm.SelectedProjectFilter = data.Projects[0].Id;
        await Settle();
        Assert.True(await vm.OpenChatByIdAsync(data.Chats[1].Id));
        await Settle();
        vm.OpenSettingsCommand.Execute(null);
        await Settle();

        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(0, vm.SelectedNavIndex);
        Assert.Equal(data.Chats[1].Id, vm.ActiveChatId);
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(data.Chats[0].Id, vm.ActiveChatId);
        Assert.Null(vm.SelectedProjectFilter);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Equal(data.Chats[1].Id, vm.ActiveChatId);
        Assert.Equal(data.Projects[0].Id, vm.SelectedProjectFilter);
    });

    [Fact]
    public Task ChatLink_KeepsAllProjectsAndTargetsTheLinkedMessage() => Run(async (vm, data) =>
    {
        var source = data.Chats[0];
        var target = data.Chats[1];
        var message = Assert.Single(target.Messages);
        Assert.True(await vm.OpenChatByIdAsync(source.Id));

        Assert.True(await vm.OpenChatLinkAsync(target.Id, message.Id));

        Assert.Equal(target.Id, vm.ActiveChatId);
        Assert.Equal(message.Id, vm.ChatVM.TakePendingMessageJump());
        Assert.Null(vm.SelectedProjectFilter);
        Assert.Contains(source, vm.ChatGroups.SelectMany(group => group.Chats));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LaunchpadStarter_ChangesTheDraftWithoutNarrowingAllProjects(bool startFiltered) => Run(async (vm, data) =>
    {
        var original = new Project { Name = "Another project" };
        data.Projects.Add(original);
        if (startFiltered)
            vm.SelectProjectFilterCommand.Execute(original);

        var target = data.Projects[0];
        var setup = new LaunchpadSetupSpec(target.Id, null, false, null, null);
        await vm.ChatVM.ToggleLaunchpadSetupAsync(setup, isActive: false);

        Assert.Equal(target.Id, vm.ChatVM.GetLaunchpadDraftSetup()?.ProjectId);
        Assert.Equal(startFiltered ? target.Id : null, vm.SelectedProjectFilter);

        await vm.ChatVM.ToggleLaunchpadSetupAsync(setup, isActive: true);

        Assert.Equal(startFiltered ? original.Id : null, vm.ChatVM.GetLaunchpadDraftSetup()?.ProjectId);
        Assert.Equal(startFiltered ? original.Id : null, vm.SelectedProjectFilter);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NewChatDraft_KeepsPromptAndComposerProjectWhenReturningFromAnExistingChat(bool returnWithBack) => Run(async (vm, data) =>
    {
        const string prompt = "Draft a reply.\nKeep it short. ";
        var project = data.Projects[0];
        vm.ChatVM.PromptText = prompt;
        vm.ChatVM.SelectedProjectName = project.Name;
        Assert.Null(vm.SelectedProjectFilter);
        var existingChat = data.Chats[0];

        Assert.True(await vm.OpenChatByIdAsync(existingChat.Id));
        Assert.True(string.IsNullOrEmpty(vm.ChatVM.PromptText));
        vm.ChatVM.PromptText = "Draft for the existing chat";
        await Settle();

        if (returnWithBack)
            Assert.True(await vm.TryNavigateHistoryAsync(-1));
        else
            vm.NewChatCommand.Execute(null);

        Assert.Null(vm.ChatVM.CurrentChat);
        Assert.Equal(prompt, vm.ChatVM.PromptText);
        Assert.Equal(project.Name, vm.ChatVM.SelectedProjectName);
        Assert.Null(vm.SelectedProjectFilter);

        vm.ChatVM.PromptText = "";
        vm.ChatVM.RemoveProjectCommand.Execute(null);
        Assert.True(await vm.OpenChatByIdAsync(existingChat.Id));
        Assert.Equal("Draft for the existing chat", vm.ChatVM.PromptText);
        vm.NewChatCommand.Execute(null);
        Assert.True(string.IsNullOrEmpty(vm.ChatVM.PromptText));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DeletedComposerProject_ClearsTheNewChatDraftWithoutLosingItsPrompt(bool parkDraft) => Run(async (vm, data) =>
    {
        var project = data.Projects[0];
        vm.ChatVM.PromptText = "Unsent prompt";
        vm.ChatVM.SelectedProjectName = project.Name;
        vm.ChatVM.IsWorktreeMode = true;
        if (parkDraft)
            Assert.True(await vm.OpenChatByIdAsync(data.Chats[0].Id));

        vm.ProjectsVM.DeleteProjectCommand.Execute(project);

        if (parkDraft)
            vm.NewChatCommand.Execute(null);
        Assert.Null(vm.SelectedProjectFilter);
        Assert.Null(vm.ChatVM.SelectedProjectName);
        Assert.False(vm.ChatVM.IsWorktreeMode);
        Assert.Equal("Unsent prompt", vm.ChatVM.PromptText);
    });

    [Fact]
    public Task NewChat_LeavesAnEmptyIntegrationSessionEvenWithoutAParkedDraft() => Run(async (vm, data) =>
    {
        var session = new Chat { LocalApiKeyId = Guid.NewGuid(), Title = "Editor session" };
        data.Chats.Add(session);
        Assert.True(await vm.OpenChatByIdAsync(session.Id));
        Assert.Same(session, vm.ChatVM.CurrentChat);

        vm.NewChatCommand.Execute(null);

        Assert.Null(vm.ChatVM.CurrentChat);
        Assert.Null(vm.ActiveChatId);
        Assert.Contains(session, data.Chats);
    });

    [Fact]
    public Task NewChatStrategy_IsRestoredEvenWithoutDraftText() => Run(async (vm, data) =>
    {
        var emptyChat = new Chat { Title = "Empty chat" };
        data.Chats.Add(emptyChat);
        vm.ChatVM.ToggleComposerRunOptionCommand.Execute(nameof(ChatRunOptions.Parallel));
        var draft = vm.ChatVM;

        // Clicking New Chat while already on New Chat keeps the draft's Strategy chip.
        vm.NewChatCommand.Execute(null);
        Assert.Null(vm.ChatVM.CurrentChat);
        Assert.Same(draft, vm.ChatVM);
        Assert.Equal(ChatRunOptions.Parallel, vm.ChatVM.DraftRunOptions);

        Assert.True(await vm.OpenChatByIdAsync(emptyChat.Id));
        Assert.Equal(ChatRunOptions.None, vm.ChatVM.DraftRunOptions);
        vm.ChatVM.ToggleComposerRunOptionCommand.Execute(nameof(ChatRunOptions.Autopilot));
        Assert.Equal(ChatRunOptions.Autopilot, emptyChat.DraftRunOptions);

        vm.NewChatCommand.Execute(null);
        Assert.Null(vm.ChatVM.CurrentChat);
        Assert.NotSame(draft, vm.ChatVM);
        Assert.Equal(ChatRunOptions.Parallel, vm.ChatVM.DraftRunOptions);

        Assert.True(await vm.OpenChatByIdAsync(emptyChat.Id));
        Assert.Equal(ChatRunOptions.Autopilot, vm.ChatVM.DraftRunOptions);
    });

    [Fact]
    public Task NewChatPrompt_IsRestoredEvenWhenTheOpenChatHasNoMessages() => Run(async (vm, data) =>
    {
        var emptyChat = new Chat { Title = "Empty fork" };
        data.Chats.Add(emptyChat);
        vm.ChatVM.PromptText = "Unsent prompt";

        Assert.True(await vm.OpenChatByIdAsync(emptyChat.Id));
        vm.NewChatCommand.Execute(null);

        Assert.Null(vm.ChatVM.CurrentChat);
        Assert.Equal("Unsent prompt", vm.ChatVM.PromptText);
    });

    [Fact]
    public Task Shelf_RestoresTheNewChatWithItsComposerProjectAndPendingItems() => Run(async (vm, data) =>
    {
        var work = data.Projects[0];
        var personal = new Project { Name = "Personal" };
        data.Projects.Add(personal);
        vm.RefreshProjects();
        Assert.True(await vm.OpenChatByIdAsync(data.Chats[1].Id));
        vm.SwitchShelfProject(work);
        await Settle();
        vm.SwitchShelfProject(null);
        await Settle();

        vm.NewChatCommand.Execute(null);
        vm.ChatVM.SelectedProjectName = personal.Name;
        vm.ChatVM.PromptText = "Compare these";
        var file = Path.Combine(Path.GetTempPath(), "notes.txt");
        vm.ChatVM.AddAttachment(file);
        var link = new StrataComposerChip("First", Value: data.Chats[0].Id.ToString());
        vm.ChatVM.ReferencedChatChips.Add(link);
        await Settle();

        vm.SwitchShelfProject(work);
        await Settle();
        Assert.Same(data.Chats[1], vm.ChatVM.CurrentChat);
        Assert.Empty(vm.ChatVM.PendingAttachments);
        Assert.Empty(vm.ChatVM.ReferencedChatChips);
        vm.SwitchShelfProject(null);
        await Settle();
        Assert.Null(vm.ChatVM.CurrentChat);
        Assert.Null(vm.SelectedProjectFilter);
        Assert.Equal("Compare these", vm.ChatVM.PromptText);
        Assert.Equal(personal.Id, vm.ChatVM.GetCurrentProject()?.Id);
        Assert.Equal(file, Assert.Single(vm.ChatVM.PendingAttachments));
        Assert.Equal(file, Assert.Single(vm.ChatVM.PendingAttachmentItems).FilePath);
        Assert.Equal(link.Value, Assert.IsType<StrataComposerChip>(Assert.Single(vm.ChatVM.ReferencedChatChips)).Value);

        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Same(data.Chats[1], vm.ChatVM.CurrentChat);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.Equal(personal.Id, vm.ChatVM.GetCurrentProject()?.Id);
        Assert.Equal(file, Assert.Single(vm.ChatVM.PendingAttachments));
    });

    [Fact]
    public Task Shelf_FilterOnlySwitchLeavesTheOpenChatUnreadAndRecordsHistory() => Run(async (vm, data) =>
    {
        var chat = data.Chats[1];
        Assert.True(await vm.OpenChatByIdAsync(chat.Id));
        await Settle();
        vm.SwitchShelfProject(data.Projects[0]);
        await Settle();
        vm.MarkChatUnreadCommand.Execute(chat);
        vm.SwitchShelfProject(null);
        await Settle();

        Assert.True(chat.HasUnreadMessages);
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(chat.ProjectId, vm.SelectedProjectFilter);
        Assert.Same(chat, vm.ChatVM.CurrentChat);
        Assert.True(chat.HasUnreadMessages);
    });

    [Fact]
    public Task Shelf_FilteringBeforeSwitchingProjectsPreservesTheChatAndLoadedPage() => Run(async (vm, data) =>
    {
        var original = data.Chats[0];
        original.UpdatedAt = DateTimeOffset.UnixEpoch;
        data.Chats.AddRange(Enumerable.Range(0, 50).Select(i => new Chat { Title = $"Chat {i}" }));
        vm.RefreshChatList();
        Assert.DoesNotContain(original, vm.ChatGroups.SelectMany(g => g.Chats));
        vm.LoadMoreChats();
        Assert.True(await vm.OpenChatByIdAsync(original.Id));

        vm.SetChatFilter(new(Status: ChatFilterStatus.Read));
        vm.SwitchShelfProject(data.Projects[0]);
        Assert.True(await vm.OpenChatByIdAsync(data.Chats[1].Id));
        vm.ClearChatFiltersCommand.Execute(null);
        vm.SwitchShelfProject(null);
        await Settle();

        Assert.Same(original, vm.ChatVM.CurrentChat);
        Assert.Contains(original, vm.ChatGroups.SelectMany(g => g.Chats));
    });

    [Fact]
    public Task Shelf_MovingTheOpenChatIntoTheSelectedProjectShowsItImmediately() => Run(async (vm, data) =>
    {
        var chat = data.Chats[0];
        var project = data.Projects[0];
        Assert.True(await vm.OpenChatByIdAsync(chat.Id));
        vm.SetChatFilter(new(Status: ChatFilterStatus.Read));
        vm.SwitchShelfProject(project);
        Assert.Same(chat, vm.ChatVM.CurrentChat);
        Assert.DoesNotContain(chat, vm.ChatGroups.SelectMany(g => g.Chats));

        vm.ChatVM.SelectedProjectName = project.Name;
        await Settle();
        Assert.Equal(project.Id, chat.ProjectId);
        Assert.Contains(chat, vm.ChatGroups.SelectMany(g => g.Chats));
    });

    [Fact]
    public Task Shelf_OpeningAnUnreadChatKeepsItsPlaceOnTheGroupedPage() => Run(async (vm, data) =>
    {
        var reply = data.Chats[1];
        reply.HasUnreadMessages = true;
        data.Chats.AddRange(Enumerable.Range(1, 50).Select(i => new Chat
        {
            HasUnreadMessages = true, UpdatedAt = reply.UpdatedAt.AddMinutes(-i)
        }));
        vm.RefreshChatList();
        vm.ChatListGroupByStatus = true;
        vm.SetChatFilter(new(Status: ChatFilterStatus.Unread));
        Assert.True(vm.HasMoreChats);
        Assert.Same(reply, Assert.Single(vm.ChatGroups).Chats[0]);

        Assert.True(await vm.OpenChatByIdAsync(reply.Id));
        await Settle();
        Assert.False(reply.HasUnreadMessages);
        Assert.Same(reply, Assert.Single(vm.ChatGroups).Chats[0]);
        Assert.Equal(50, vm.GetChatFilterCounts().Statuses[ChatFilterStatus.Unread]);
    });

    [Fact]
    public Task Shelf_BackRestoresFiltersAfterTheInboxRevealsTheCurrentChat() => Run(async (vm, data) =>
    {
        var chat = data.Chats[0];
        Assert.True(await vm.OpenChatByIdAsync(chat.Id));
        await Settle();
        vm.MarkChatUnreadCommand.Execute(chat);
        vm.SetChatFilter(new(Status: ChatFilterStatus.Working));
        await Settle();

        await vm.OpenUnreadChatCommand.ExecuteAsync(Assert.Single(vm.UnreadChats));
        Assert.False(vm.HasChatFilters);
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(ChatFilterStatus.Working, vm.ChatFilter.Status);
        Assert.Same(chat, vm.ChatVM.CurrentChat);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.False(vm.HasChatFilters);
    });

    [Fact]
    public Task Shelf_UnreadResultStaysUntilLeaving_AndBackRestoresTheFilter() => Run(async (vm, data) =>
    {
        var reply = data.Chats[1];
        reply.HasUnreadMessages = true;
        vm.SetChatFilter(new(Status: ChatFilterStatus.Unread));
        await Settle();
        Assert.True(await vm.OpenChatByIdAsync(reply.Id));
        await Settle();
        Assert.False(reply.HasUnreadMessages);
        Assert.Same(reply, Assert.Single(vm.ChatGroups.SelectMany(g => g.Chats)));
        Assert.False(vm.GetChatFilterCounts().Statuses.ContainsKey(ChatFilterStatus.Unread));

        Assert.True(await vm.RevealChatAsync(data.Chats[0]));
        await Settle();
        Assert.False(vm.HasChatFilters);
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(reply.Id, vm.ActiveChatId);
        Assert.Equal(ChatFilterStatus.Unread, vm.ChatFilter.Status);
        Assert.True(vm.ShowChatFilterEmpty);
        Assert.True(await vm.TryNavigateHistoryAsync(1));
        Assert.False(vm.HasChatFilters);
        Assert.Equal(data.Chats[0].Id, vm.ActiveChatId);
    });

    [Fact]
    public Task Shelf_AnEmptyDraftDoesNotDisplaceTheProjectsMostRecentChat() => Run(async (vm, data) =>
    {
        var project = data.Projects[0];
        vm.SwitchShelfProject(project);
        Assert.Null(vm.ChatVM.CurrentChat);
        vm.SwitchShelfProject(null);
        Assert.True(await vm.OpenChatByIdAsync(data.Chats[0].Id));

        vm.SwitchShelfProject(project);
        await Settle();
        Assert.Same(data.Chats[1], vm.ChatVM.CurrentChat);
    });

    [Fact]
    public Task Shelf_FilterOnlyHistoryPreservesTheDraft() => Run(async (vm, data) =>
    {
        vm.ChatVM.PromptText = "Not sent";
        vm.SwitchShelfProject(data.Projects[0]);
        await Settle();
        vm.SwitchShelfProject(null);
        await Settle();
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(data.Projects[0].Id, vm.SelectedProjectFilter);
        Assert.Equal("Not sent", vm.ChatVM.PromptText);
    });

    [Fact]
    public Task ProjectFilter_IsRememberedWhenTheSelectedChatDoesNotChange() => Run(async (vm, data) =>
    {
        Assert.True(await vm.OpenChatByIdAsync(data.Chats[1].Id));
        await Settle();
        vm.SelectedProjectFilter = data.Projects[0].Id;
        await Settle();
        Assert.Equal(data.Chats[1].Id, vm.ActiveChatId);

        vm.OpenSettingsCommand.Execute(null);
        await Settle();
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(data.Projects[0].Id, vm.SelectedProjectFilter);
        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(data.Chats[1].Id, vm.ActiveChatId);
        Assert.Null(vm.SelectedProjectFilter);
    });

    [Fact]
    public Task DeletedItems_AreSkipped_AndANewDestinationClearsForwardHistory() => Run(async (vm, data) =>
    {
        vm.SelectedNavIndex = MainViewModel.MemoriesNavIndex;
        await Settle();
        vm.MemoriesVM.EditMemoryCommand.Execute(data.Memories[0]);
        await Settle();
        vm.SettingsVM.SelectedPageIndex = 0;
        await Settle();
        data.Memories.RemoveAt(0);

        Assert.True(await vm.TryNavigateHistoryAsync(-1));
        Assert.Equal(MainViewModel.MemoriesNavIndex, vm.SelectedNavIndex);
        Assert.False(vm.MemoriesVM.IsEditing);
        vm.SelectedNavIndex = 2;
        await Settle();
        Assert.False(await vm.TryNavigateHistoryAsync(1));
    });

    [Fact]
    public Task MouseButtonsAndHistoryKeys_WorkOutsideChat_WithoutClickingThePage() => Run(async (vm, _) =>
    {
        // Debug builds float the agent map over the top right, where it would take these presses instead
        // of the page and the search palette, so Debug would test something other than Release.
        vm.IsAgentDebugMapDismissed = true;
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 860 };
        window.Show();
        try
        {
            vm.OpenSettingsCommand.Execute(null);
            await Settle();
            vm.SettingsVM.SelectedPageIndex = 3;
            await Settle();
            var point = new Point(1000, 120);
            window.MouseDown(point, MouseButton.XButton1);
            window.MouseUp(point, MouseButton.XButton1);
            await Settle();
            Assert.Equal(7, vm.SelectedNavIndex);
            Assert.Equal(0, vm.SettingsVM.SelectedPageIndex);

            window.MouseDown(point, MouseButton.XButton2);
            window.MouseUp(point, MouseButton.XButton2);
            await Settle();
            Assert.Equal(3, vm.SettingsVM.SelectedPageIndex);

            var back = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.BrowserBack };
            window.RaiseEvent(back);
            await Settle();
            Assert.True(back.Handled);
            Assert.Equal(0, vm.SettingsVM.SelectedPageIndex);

            var forward = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Right,
                KeyModifiers = KeyModifiers.Alt,
            };
            window.RaiseEvent(forward);
            await Settle();
            Assert.True(forward.Handled);
            Assert.Equal(3, vm.SettingsVM.SelectedPageIndex);

            vm.SearchOverlayVM.Open();
            foreach (var button in new[] { MouseButton.XButton1, MouseButton.XButton2 })
            {
                window.MouseDown(point, button);
                window.MouseUp(point, button);
                await Settle();
                Assert.True(vm.SearchOverlayVM.IsOpen);
                Assert.Equal(3, vm.SettingsVM.SelectedPageIndex);
            }

            // The same spot is outside the palette, where a click still closes it.
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await Settle();
            Assert.False(vm.SearchOverlayVM.IsOpen);
            Assert.Equal(3, vm.SettingsVM.SelectedPageIndex);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task StartupComposerFocus_DoesNotStealFocusFromTheSidebar() => Run(async (vm, _) =>
    {
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 860 };
        window.Show();
        try
        {
            var newChat = Assert.IsType<Button>(window.FindControl<Button>("SidebarNewChatButton"));
            await Dispatcher.UIThread.InvokeAsync(
                () => Assert.True(newChat.Focus(NavigationMethod.Tab)), DispatcherPriority.Loaded);

            // Let the window's delayed startup focus run after focus has moved to the sidebar.
            await Task.Delay(500);
            await Settle();
            Assert.Same(newChat, window.FocusManager?.GetFocusedElement());
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task KeyboardChatNavigation_BrowsesAcrossGroupsBeforeOpeningAChat() => Run(async (vm, data) =>
    {
        var first = data.Chats[0];
        var second = data.Chats[1];
        first.UpdatedAt = DateTimeOffset.Now;
        second.UpdatedAt = first.UpdatedAt.AddDays(-1);
        second.HasUnreadMessages = true;
        vm.RefreshChatList();

        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 860 };
        window.Show();
        try
        {
            Assert.True(await vm.OpenChatByIdAsync(first.Id));
            await Settle();
            Assert.Equal("PART_Input", Assert.IsType<TextBox>(window.FocusManager?.GetFocusedElement()).Name);

            async Task Press(Key key, RawInputModifiers modifiers = RawInputModifiers.None)
            {
                window.KeyPress(key, modifiers, PhysicalKey.None, null);
                await Settle();
            }

            await Press(Key.F6);
            Assert.Same(first, Assert.IsType<ListBoxItem>(window.FocusManager?.GetFocusedElement()).DataContext);
            await Press(Key.Down);
            var highlighted = Assert.IsType<ListBoxItem>(window.FocusManager?.GetFocusedElement());
            Assert.Same(second, highlighted.DataContext);
            Assert.False(highlighted.IsSelected);
            Assert.Equal(first.Id, vm.ActiveChatId);
            Assert.True(second.HasUnreadMessages);

            await Press(Key.Home);
            Assert.Same(first, Assert.IsType<ListBoxItem>(window.FocusManager?.GetFocusedElement()).DataContext);
            await Press(Key.End);
            Assert.Same(highlighted, window.FocusManager?.GetFocusedElement());

            vm.ChatTagsVM.OpenManagerCommand.Execute(null);
            await Settle();
            Assert.Same(highlighted, window.FocusManager?.GetFocusedElement());
            await Press(Key.Up);
            Assert.Same(highlighted, window.FocusManager?.GetFocusedElement());
            await Press(Key.Enter);
            Assert.False(vm.ChatVM.IsLoadingChat);
            Assert.Equal(first.Id, vm.ActiveChatId);
            Assert.True(second.HasUnreadMessages);
            vm.ChatTagsVM.CloseManagerCommand.Execute(null);

            await Press(Key.Enter);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (vm.ActiveChatId != second.Id || window.FocusManager?.GetFocusedElement() is not TextBox)
                await Task.Delay(10, timeout.Token);
            Assert.False(second.HasUnreadMessages);

            await Press(Key.F6, RawInputModifiers.Shift);
            Assert.Equal("PART_TranscriptScroll", Assert.IsType<ScrollViewer>(window.FocusManager?.GetFocusedElement()).Name);
            await Press(Key.F6, RawInputModifiers.Shift);
            Assert.Same(second, Assert.IsType<ListBoxItem>(window.FocusManager?.GetFocusedElement()).DataContext);
            await Press(Key.F6);
            Assert.Equal("PART_TranscriptScroll", Assert.IsType<ScrollViewer>(window.FocusManager?.GetFocusedElement()).Name);
            await Press(Key.F6);
            Assert.Equal("PART_Input", Assert.IsType<TextBox>(window.FocusManager?.GetFocusedElement()).Name);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task UnreadInboxShortcut_RevealsTheSidebarAndFocusesTheInbox() => Run(async (vm, data) =>
    {
        data.Chats[1].HasUnreadMessages = true;
        vm.RefreshUnreadState();
        vm.IsSidebarCollapsed = true;
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 860 };
        window.Show();
        try
        {
            await Settle();
            var command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            window.KeyPress(Key.I, command | RawInputModifiers.Shift, PhysicalKey.None, null);
            await Settle();
            Assert.False(vm.IsSidebarCollapsed);
            Assert.True(vm.IsUnreadPanelOpen);
            var inbox = window.FindControl<Button>("UnreadInboxToggle");
            Assert.Same(inbox, window.FocusManager?.GetFocusedElement());

            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.None, null);
            await Settle();
            Assert.IsType<UnreadChatEntry>(Assert.IsType<Button>(window.FocusManager?.GetFocusedElement()).CommandParameter);

            window.KeyPress(Key.Tab, RawInputModifiers.Shift, PhysicalKey.None, null);
            await Settle();
            Assert.Same(inbox, window.FocusManager?.GetFocusedElement());
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.None, null);
            await Settle();
            Assert.Same(window.FindControl<InboxPanel>("UnreadPanel")!.FindControl<Button>("MarkAllReadButton"), window.FocusManager?.GetFocusedElement());

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
            await Settle();
            Assert.False(vm.IsUnreadPanelOpen);
            Assert.Same(inbox, window.FocusManager?.GetFocusedElement());
            Assert.True(data.Chats[1].HasUnreadMessages);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void ExternalDetails_ReopenByStableKeyAfterTheCatalogChanges()
    {
        var external = new ExternalCapabilitiesViewModel(CapabilityKind.Agent);
        var descriptor = new CapabilityDescriptor
        {
            Kind = CapabilityKind.Agent,
            Name = "reporter",
            Origin = CapabilityOrigin.Personal,
            Content = "Report findings.",
        };
        external.Update(new CapabilitySnapshot(CapabilityQuery.Empty, [descriptor], isComplete: true));
        external.Open(Assert.Single(Assert.Single(external.Groups).Items));
        var key = Assert.IsType<string>(external.NavigationItemKey);
        external.Close();
        external.Update(new CapabilitySnapshot(CapabilityQuery.Empty, [descriptor with { Description = "Updated" }], isComplete: true));

        Assert.True(external.ContainsNavigationItem(key));
        external.OpenNavigationItem(key);
        Assert.Equal("Updated", external.OpenItem?.Description);

        external.Update(new CapabilitySnapshot(CapabilityQuery.Empty, [], isComplete: true));
        Assert.False(external.ContainsNavigationItem(key));
    }

    private static (Guid? Id, bool IsEditing) CurrentEditor(MainViewModel vm, int page) => page switch
    {
        2 => (vm.ProjectsVM.SelectedProject?.Id, vm.ProjectsVM.IsEditing),
        3 => (vm.SkillsVM.SelectedSkill?.Id, vm.SkillsVM.IsEditing),
        4 => (vm.AgentsVM.SelectedAgent?.Id, vm.AgentsVM.IsEditing),
        5 => (vm.MemoriesVM.SelectedMemory?.Id, vm.MemoriesVM.IsEditing),
        6 => (vm.McpServersVM.SelectedServer?.Id, vm.McpServersVM.IsEditing),
        _ => throw new ArgumentOutOfRangeException(nameof(page)),
    };

    private static async Task Settle()
        => await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);

    private static async Task Run(Func<MainViewModel, AppData, Task> test)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    IsOnboarded = true, AutoSaveChats = false, EnableMemoryAutoSave = false, McpRegistryUrls = [],
                },
                Projects = [new Project { Name = "Project" }],
                Skills = [new Skill { Name = "Skill", Content = "Help." }],
                Agents = [new LumiAgent { Name = "Agent" }],
                Memories = [new Memory { Key = "Memory", Category = "Work" }],
                McpServers = [new McpServer { Name = "Connector", Command = "test" }],
                BackgroundJobs = [new BackgroundJob { Name = "First", IsEnabled = false }, new BackgroundJob { Name = "Second", IsEnabled = false }],
                Chats =
                [
                    new Chat { Title = "First", Messages = [new ChatMessage { Role = "user", Content = "First" }] },
                    new Chat { Title = "Second", Messages = [new ChatMessage { Role = "user", Content = "Second" }] },
                ],
            };
            data.Chats[1].ProjectId = data.Projects[0].Id;
            var skillsDirectory = Path.Combine(Path.GetTempPath(), $"lumi-navigation-{Guid.NewGuid():N}");
            using var vm = new MainViewModel(new DataStore(data, skillsDirectory), TestCopilot.Shared,
                new UpdateService(), startBackgroundJobs: false, initializeCopilotOnStartup: false);
            try
            {
                await test(vm, data);
            }
            finally
            {
                vm.Dispose();
                if (Directory.Exists(skillsDirectory))
                    Directory.Delete(skillsDirectory, recursive: true);
            }
        }, CancellationToken.None);
    }
}
