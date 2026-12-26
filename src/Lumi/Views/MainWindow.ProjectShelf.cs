using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Lumi.ViewModels;
using Lumi.Views.Controls;
using StrataTheme.Controls;

namespace Lumi.Views;

// What this computer's chats are narrowed to: the heading over them says it, and the card it opens changes it. While a
// press slides over the card, the list shows what each choice would leave in it.
public partial class MainWindow : IChatFilter
{
    private readonly Dictionary<Guid, double> _projectListOffsets = [];
    private IReadOnlyList<ProjectShelfEntry> _shelfProjects = [];
    private ChatFilterCounts? _shelfCounts;
    private Action? _shelfChoicesChanged;
    private Action? _shelfCountsChanged;
    private bool _summaryRefreshQueued;

    private void InitializeProjectShelf()
    {
        ProjectSwitcherRoot = this.GetControl<Panel>(nameof(ProjectSwitcherRoot));
        ProjectSwitchSlot = this.GetControl<Panel>(nameof(ProjectSwitchSlot));
        ProjectSwitchButton = this.GetControl<Button>(nameof(ProjectSwitchButton));
        ProjectSwitchTitleText = this.GetControl<TextBlock>(nameof(ProjectSwitchTitleText));
        ProjectSwitchChevron = this.GetControl<StrataLineIcon>(nameof(ProjectSwitchChevron));
        ChatFilterMore = this.GetControl<TextBlock>(nameof(ChatFilterMore));
        ClearProjectFilterButton = this.GetControl<Button>(nameof(ClearProjectFilterButton));
        ProjectSwitchRevealHost = this.GetControl<ChatFilterShelf>(nameof(ProjectSwitchRevealHost));
        ProjectChatPreview = this.GetControl<ItemsControl>(nameof(ProjectChatPreview));
        ProjectPreviewEmpty = this.GetControl<TextBlock>(nameof(ProjectPreviewEmpty));

        var shelf = ProjectSwitchRevealHost;
        shelf.Filter = this;
        shelf.OpenWith(ProjectSwitchButton, around: ProjectSwitcherRoot);
        shelf.Opening += () =>
        {
            DismissChatHoverPreview();
            CloseUnreadPanel();
            PositionSidebarCard(shelf, ProjectSwitchButton, ChatFilterShelf.WidestShelf);
        };
        shelf.OpenChanged += () =>
        {
            ProjectSwitcherRoot.Classes.Set("open", shelf.IsOpen);
            KeepClearOfNativePage(shelf, shelf.IsOpen);
        };
        shelf.Previewing += PreviewShelfChoice;
        _sidebarBorder!.SizeChanged += (_, e) =>
        {
            ProjectSwitcherRoot.Classes.Set("narrow", e.NewSize.Width < 270);
            SetProjectSwitcherOpen(false);
        };
        ProjectSwitchSlot.SizeChanged += (_, _) =>
        {
            if (DataContext is MainViewModel { HasChatFilters: true } vm)
                UpdateProjectSwitcherSummary(vm);
        };
    }

    private void SetProjectSwitcherOpen(bool open) => ProjectSwitchRevealHost.SetOpen(open);
    private void UpdateProjectSwitcherSummary(MainViewModel vm)
    {
        var project = vm.Projects.FirstOrDefault(p => p.Id == vm.SelectedProjectFilter);
        var tags = vm.FilterTags;
        var status = vm.ChatFilter.Status;
        var parts = new List<string>(tags.Count + 2);
        if (project is not null)
            parts.Add(project.Name);
        foreach (var tag in tags)
            parts.Add(tag.Name);
        if (status is { } state)
            parts.Add(ChatListFilter.Label(state));
        var scoped = parts.Count > 0;
        ProjectSwitcherRoot.Classes.Set("scoped", scoped);
        var summary = scoped ? string.Join(" · ", parts) : Loc.ProjectSwitcher_AllChats;
        var compact = parts.Count > 1 && !FitsSwitcher(summary);
        ProjectSwitchTitleText.Text = compact ? parts[0] : summary;
        ChatFilterMore.IsVisible = compact;
        ChatFilterMore.Text = compact ? $"+{parts.Count - 1}" : "";
        AutomationProperties.SetName(ProjectSwitchButton, summary);
        var hint = Loc.Get("ProjectSwitcher_SlideHint");
        ToolTip.SetTip(ProjectSwitchButton, scoped ? $"{summary}\n{hint}" : hint);
        var clear = vm.HasChatFilters ? Loc.Get("Library_ClearFilters") : Loc.ProjectSwitcher_AllChats;
        ToolTip.SetTip(ClearProjectFilterButton, clear);
        AutomationProperties.SetName(ClearProjectFilterButton, clear);
        ClearProjectFilterButton.IsVisible = scoped;
    }

    private bool FitsSwitcher(string text)
    {
        var title = ProjectSwitchTitleText;
        using var layout = new TextLayout(text, new Typeface(title.FontFamily, title.FontStyle, title.FontWeight), title.FontSize, null);
        // The chevron, its gap, the button padding and the separate clear action stay visible.
        var padding = ProjectSwitchButton.Padding;
        var chrome = ProjectSwitchChevron.Width + ProjectSwitchChevron.Margin.Left
            + padding.Left + padding.Right + ClearProjectFilterButton.Width;
        return layout.Width + chrome <= ProjectSwitchSlot.Bounds.Width;
    }

    private void QueueProjectSwitcherRefresh(MainViewModel vm)
    {
        _shelfChoicesChanged?.Invoke();
        if (_summaryRefreshQueued)
            return;
        _summaryRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _summaryRefreshQueued = false;
            if (ReferenceEquals(DataContext, vm))
                UpdateProjectSwitcherSummary(vm);
        }, DispatcherPriority.Loaded);
    }

    private void OnShelfCountsChanged()
    {
        _shelfCounts = null;
        _shelfCountsChanged?.Invoke();
    }

    private void OnClearProjectFilter(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel { HasChatFilters: true } vm)
        {
            SetProjectSwitcherOpen(false);
            vm.ClearChatFiltersCommand.Execute(null);
        }
        else
            SelectShelfProject(null);
    }

    // ── The card's choices ──────────────────────────────────────────────────

    event Action? IChatFilter.ChoicesChanged
    {
        add => _shelfChoicesChanged += value;
        remove => _shelfChoicesChanged -= value;
    }

    event Action? IChatFilter.CountsChanged
    {
        add => _shelfCountsChanged += value;
        remove => _shelfCountsChanged -= value;
    }

    bool IChatFilter.HasTags => DataContext is MainViewModel { ChatTagsVM.HasTags: true };
    bool IChatFilter.HasChatFilters => DataContext is MainViewModel { HasChatFilters: true };
    bool IChatFilter.HasChatScope => DataContext is MainViewModel vm && (vm.HasChatFilters || vm.SelectedProjectFilter is not null);

    bool IChatFilter.ChatListGroupByStatus
    {
        get => DataContext is MainViewModel { ChatListGroupByStatus: true };
        set
        {
            if (DataContext is MainViewModel vm)
                vm.ChatListGroupByStatus = value;
        }
    }

    void IChatFilter.LoadProjects(int visible)
    {
        _shelfProjects = (DataContext as MainViewModel)?.GetProjectShelf(visible) ?? [];
        _shelfCounts = null;
    }

    IReadOnlyList<ChatFilterOption> IChatFilter.FindProjects(string? text) =>
        [.. MainViewModel.SearchProjectShelf(_shelfProjects, text)
            .Select(entry => new ChatFilterOption(ChatFilterKind.Project, entry.Project.Id, entry.Project.Name))];

    IReadOnlyList<ChatFilterOption> IChatFilter.FindTags(string? text) =>
        [.. ((DataContext as MainViewModel)?.SearchShelfTags(text) ?? [])
            .Select(tag => new ChatFilterOption(ChatFilterKind.Tag, tag.Id, tag.Name, tag.Color))];

    bool IChatFilter.IsChosen(ChatFilterOption option) => DataContext is MainViewModel vm && option.Kind switch
    {
        ChatFilterKind.Project => vm.SelectedProjectFilter == option.Id,
        ChatFilterKind.Tag => vm.ChatFilter.IncludesTag(option.Id),
        var state => vm.ChatFilter.Status == StatusOf(state)
    };

    ChatFilterCount? IChatFilter.CountOf(ChatFilterOption option)
    {
        if (DataContext is not MainViewModel vm)
            return null;
        var counts = _shelfCounts ??= vm.GetChatFilterCounts();
        return option.Kind switch
        {
            ChatFilterKind.Project => new(counts.Projects.GetValueOrDefault(option.Id),
                _shelfProjects.FirstOrDefault(entry => entry.Project.Id == option.Id)?.ChatCount ?? 0,
                ProjectOf(vm, option) is { IsRunning: true }),
            ChatFilterKind.Tag => new(counts.Tags.GetValueOrDefault(option.Id)),
            var state => new(counts.Statuses.GetValueOrDefault(StatusOf(state)))
        };
    }

    void IChatFilter.Choose(ChatFilterOption option)
    {
        if (DataContext is not MainViewModel vm)
            return;
        if (option.Kind != ChatFilterKind.Project)
            vm.SetChatFilter(Narrowed(vm, option));
        else if (vm.SelectedProjectFilter == option.Id)
            SelectShelfProject(null);
        else if (ProjectOf(vm, option) is { } project)
            SelectShelfProject(project);
    }

    void IChatFilter.ClearAll()
    {
        SelectShelfProject(null);
        (DataContext as MainViewModel)?.ClearChatFiltersCommand.Execute(null);
    }

    bool IChatFilter.CanManage => true;
    void IChatFilter.AddProject() => (DataContext as MainViewModel)?.NewProjectFromSwitcherCommand.Execute(null);
    void IChatFilter.ManageProjects() => (DataContext as MainViewModel)?.ManageProjectsCommand.Execute(null);
    void IChatFilter.ManageTags() => (DataContext as MainViewModel)?.ChatTagsVM.OpenManagerCommand.Execute(null);

    void IChatFilter.EditProject(Guid id)
    {
        if (DataContext is MainViewModel vm && vm.Projects.FirstOrDefault(project => project.Id == id) is { } project)
            vm.EditProjectCommand.Execute(project);
    }

    private static Project? ProjectOf(MainViewModel vm, ChatFilterOption option) =>
        vm.Projects.FirstOrDefault(project => project.Id == option.Id);

    // The states have the same names, in the same order.
    private static ChatFilterStatus StatusOf(ChatFilterKind state) => (ChatFilterStatus)state;

    /// <summary>The list's filter with a tag or state chosen, or taken back.</summary>
    private static ChatListFilter Narrowed(MainViewModel vm, ChatFilterOption option) => option.Kind switch
    {
        ChatFilterKind.Project => vm.ChatFilter,
        ChatFilterKind.Tag => vm.ChatTagsVM.Tags.FirstOrDefault(tag => tag.Id == option.Id) is { } tag
            ? vm.ChatFilter.Toggle(tag) : vm.ChatFilter,
        var state => vm.ChatFilter.Toggle(StatusOf(state))
    };

    private void SelectShelfProject(Project? project)
    {
        SetProjectSwitcherOpen(false);
        DismissChatHoverPreview();
        if (DataContext is not MainViewModel vm || vm.SelectedProjectFilter == project?.Id)
            return;

        _chatList.ArmReveal();
        vm.SwitchShelfProject(project);
        RestoreShelfOffset(vm);
    }
    private void RestoreShelfOffset(MainViewModel vm)
    {
        var projectId = vm.SelectedProjectFilter;
        var filter = vm.ChatFilter;
        Dispatcher.UIThread.Post(() =>
        {
            if (vm.SelectedProjectFilter == projectId && vm.ChatFilter == filter)
                _chatListScroller!.Offset = filter == default
                    ? new Vector(0, _projectListOffsets.GetValueOrDefault(projectId ?? Guid.Empty)) : default;
        }, DispatcherPriority.Loaded);
    }

    private void PreviewShelfChoice(ChatFilterOption? option)
    {
        if (DataContext is not MainViewModel vm)
            return;
        var projectId = option is not { Kind: ChatFilterKind.Project } ? vm.SelectedProjectFilter
            : option.Id == vm.SelectedProjectFilter ? null : option.Id;
        var filter = option is null ? default : Narrowed(vm, option);
        var rows = option is null ? null : vm.PreviewProjectChats(projectId, filter,
            (int)Math.Ceiling(_chatListScroller!.Bounds.Height / 28) + 1);
        _chatListScroller!.Opacity = rows is null ? 1 : 0;
        ProjectChatPreview.ItemsSource = rows;
        ProjectChatPreview.IsVisible = rows is { Count: > 0 };
        ProjectPreviewEmpty.Text = filter == default ? Loc.ProjectSwitcher_NoChats : Loc.Get("ChatFilter_Empty");
        ProjectPreviewEmpty.IsVisible = rows is { Count: 0 };
    }
}
