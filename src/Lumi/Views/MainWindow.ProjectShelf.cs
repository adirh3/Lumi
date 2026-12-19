using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.Models;
using Lumi.ViewModels;
using Lumi.Views.Management;
using StrataTheme.Animation;

namespace Lumi.Views;

public partial class MainWindow
{
    private const int VisibleShelfRows = 4;
    private const double ShelfPillHeight = 40;
    private const double ShelfGap = 8;
    private readonly Dictionary<Guid, double> _projectListOffsets = [];
    private IReadOnlyList<ProjectShelfEntry> _shelfProjects = [];
    private IReadOnlyList<ProjectShelfEntry> _shelfMatches = [];
    private int _shelfColumns;
    private int _shelfCursor = -1;
    private IPointer? _shelfPointer;
    private Point _shelfPress;
    private bool _sliding;
    private Guid? _previewProject;
    private bool _shelfRefreshQueued;

    private void InitializeProjectShelf()
    {
        ProjectSwitcherRoot = this.GetControl<Panel>(nameof(ProjectSwitcherRoot));
        ProjectSwitchButton = this.GetControl<Button>(nameof(ProjectSwitchButton));
        ProjectSwitchTitleText = this.GetControl<TextBlock>(nameof(ProjectSwitchTitleText));
        ProjectSwitchAllIcon = this.GetControl<PathIcon>(nameof(ProjectSwitchAllIcon));
        ProjectSwitchFolder = this.GetControl<PathIcon>(nameof(ProjectSwitchFolder));
        ClearProjectFilterButton = this.GetControl<Button>(nameof(ClearProjectFilterButton));
        ProjectSwitchRevealHost = this.GetControl<Border>(nameof(ProjectSwitchRevealHost));
        ProjectFilterSearchBox = this.GetControl<TextBox>(nameof(ProjectFilterSearchBox));
        ProjectShelfScroller = this.GetControl<ScrollViewer>(nameof(ProjectShelfScroller));
        ProjectFilterResults = this.GetControl<ItemsControl>(nameof(ProjectFilterResults));
        ProjectSwitchMetaText = this.GetControl<TextBlock>(nameof(ProjectSwitchMetaText));
        ProjectFilterEmpty = this.GetControl<TextBlock>(nameof(ProjectFilterEmpty));
        ProjectChatPreview = this.GetControl<ItemsControl>(nameof(ProjectChatPreview));
        ProjectPreviewEmpty = this.GetControl<TextBlock>(nameof(ProjectPreviewEmpty));
        SidebarNewChatLabel = this.GetControl<TextBlock>(nameof(SidebarNewChatLabel));

        ProjectShelfScroller.MaxHeight = VisibleShelfRows * (ShelfPillHeight + ShelfGap);
        ProjectFilterResults.ItemTemplate = new FuncDataTemplate<ProjectShelfEntry[]>((entries, _) =>
        {
            var row = new UniformGrid
            {
                Columns = _shelfColumns, Rows = 1, ColumnSpacing = ShelfGap, Height = ShelfPillHeight,
                Margin = new Thickness(0, 0, 0, ShelfGap)
            };
            if (entries is not null && DataContext is MainViewModel vm)
                foreach (var entry in entries)
                    row.Children.Add(ProjectPill(vm, entry));
            return row;
        });
        ProjectSwitchButton.Click += (_, _) => SetProjectSwitcherOpen(!_isProjectSwitcherOpen);
        ProjectSwitchButton.AddHandler(PointerPressedEvent, OnShelfPressed, RoutingStrategies.Tunnel);
        ProjectSwitchButton.AddHandler(PointerMovedEvent, OnShelfMoved, RoutingStrategies.Tunnel);
        ProjectSwitchButton.AddHandler(PointerReleasedEvent, OnShelfReleased, RoutingStrategies.Tunnel);
        ProjectSwitchButton.PointerCaptureLost += (_, e) =>
        {
            if (ReferenceEquals(e.Pointer, _shelfPointer))
                SetProjectSwitcherOpen(false);
        };
        // TextChanged is posted. A fast Enter must choose from the text already in the box.
        ProjectFilterSearchBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && _isProjectSwitcherOpen && _shelfPointer is null)
                FilterShelf();
        };
        ProjectFilterSearchBox.AddHandler(KeyDownEvent, OnProjectFilterSearchKeyDown, RoutingStrategies.Tunnel);
        AddHandler(GotFocusEvent, (_, e) =>
        {
            if (_isProjectSwitcherOpen && _shelfPointer is null && !IsWithinProjectSwitcher(e.Source))
                SetProjectSwitcherOpen(false);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        _sidebarBorder!.SizeChanged += (_, e) =>
        {
            SidebarNewChatLabel.IsVisible = e.NewSize.Width >= 350;
            ProjectSwitcherRoot.Classes.Set("narrow", e.NewSize.Width < 270);
            SetProjectSwitcherOpen(false);
        };
    }

    private void UpdateProjectSwitcherSummary(MainViewModel vm)
    {
        var project = vm.Projects.FirstOrDefault(p => p.Id == vm.SelectedProjectFilter);
        ProjectSwitchTitleText.Text = project?.Name ?? Loc.ProjectSwitcher_AllChats;
        AutomationProperties.SetName(ProjectSwitchButton, ProjectSwitchTitleText.Text);
        ProjectSwitcherRoot.Classes.Set("scoped", project is not null);
        var hint = Loc.Get("ProjectSwitcher_SlideHint");
        ToolTip.SetTip(ProjectSwitchButton, project is null ? hint : $"{project.Name}\n{hint}");
        ProjectSwitchAllIcon.IsVisible = project is null;
        ClearProjectFilterButton.IsVisible = ProjectSwitchFolder.IsVisible = project is not null;
        if (project is not null)
            ProjectSwitchFolder.Foreground = new SolidColorBrush(LaunchpadProjectBadge.HueFor(project.Id));
    }

    private void SetProjectSwitcherOpen(bool open)
    {
        if (_isProjectSwitcherOpen == open || (open && DataContext is not MainViewModel))
            return;
        _isProjectSwitcherOpen = open;
        ProjectSwitcherRoot.Classes.Set("open", open);
        if (!open)
        {
            ReleaseShelfPointer();
            PreviewShelfProject(null);
            ProjectSwitchRevealHost.LayoutUpdated -= OnShelfLayoutUpdated;
            _chatWorkspace!.IsPageContentVisible = true;
            ProjectSwitchRevealHost.IsVisible = false;
            SlideFadeEntrance.StopComposited(ProjectSwitchRevealHost);
            ProjectFilterSearchBox.Text = "";
            ProjectFilterResults.ItemsSource = null;
            _shelfProjects = _shelfMatches = [];
            return;
        }

        DismissChatHoverPreview();
        if (DataContext is not MainViewModel vm)
            return;
        if (_isUnreadPanelOpen)
            vm.CloseUnreadPanelCommand.Execute(null);
        PositionShelf();
        RefreshProjectSwitcher(vm);
        ProjectSwitchRevealHost.LayoutUpdated += OnShelfLayoutUpdated;
        ProjectSwitchRevealHost.IsVisible = true;
        if (vm.SettingsVM.ShowAnimations)
        {
            // Like the model picker, open in place from the edge nearest the trigger.
            SlideFadeEntrance.PlayComposited(ProjectSwitchRevealHost, offsetY: 0,
                duration: TimeSpan.FromMilliseconds(180), fromScale: 0.96, scaleOrigin: new Point(0, 0));
        }
        if (_shelfPointer is null)
            FocusShelfSearch();
    }

    // Native pages draw over Avalonia. Only make them yield where the shelf actually overlaps.
    private void OnShelfLayoutUpdated(object? sender, EventArgs e)
    {
        if (_chatWorkspace is { } workspace)
            workspace.IsPageContentVisible = !workspace.NativePageOverlaps(ProjectSwitchRevealHost);
    }

    private void FocusShelfSearch() => Dispatcher.UIThread.Post(() =>
    {
        if (_isProjectSwitcherOpen && _shelfPointer is null)
            ProjectFilterSearchBox.Focus();
    }, DispatcherPriority.Input);

    private void PositionShelf()
    {
        var width = _mainPanel!.Bounds.Width;
        var sidebar = _sidebarBorder!.Bounds.Width;
        var beside = width - sidebar >= 280;
        var shelfWidth = Math.Min(516, width - (beside ? sidebar + 26 : 24));
        ProjectSwitchRevealHost.Width = Math.Max(0, shelfWidth);
        ProjectSwitchRevealHost.Margin = new Thickness(beside ? sidebar + 11 : 12,
            BaseTitleBarHeight + (beside ? 2 : 40), 0, 0);
        _shelfColumns = shelfWidth >= 460 ? 3 : 2;
    }

    private void RefreshProjectSwitcher(MainViewModel vm)
    {
        UpdateProjectSwitcherSummary(vm);
        if (!_isProjectSwitcherOpen || _sliding)
            return;
        _shelfProjects = vm.GetProjectShelf(_shelfColumns * VisibleShelfRows);
        ProjectSwitchMetaText.Text = ManagementText.Count(vm.Projects.Count,
            Loc.ProjectSwitcher_CountOne, Loc.ProjectSwitcher_CountMany);
        ProjectSwitchMetaText.IsVisible = vm.Projects.Count > 0 && ProjectSwitchRevealHost.Width >= 380;
        FilterShelf(preservePosition: ProjectFilterResults.ItemsSource is not null);
    }

    private void QueueProjectSwitcherRefresh(MainViewModel vm)
    {
        if (_shelfRefreshQueued)
            return;
        _shelfRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _shelfRefreshQueued = false;
            if (ReferenceEquals(DataContext, vm))
                RefreshProjectSwitcher(vm);
        }, DispatcherPriority.Loaded);
    }

    private void FilterShelf(bool preservePosition = false)
    {
        var selected = preservePosition ? _shelfMatches.ElementAtOrDefault(_shelfCursor)?.Project.Id : null;
        var offset = preservePosition ? ProjectShelfScroller.Offset : default;
        _shelfMatches = MainViewModel.SearchProjectShelf(_shelfProjects, ProjectFilterSearchBox.Text);
        _shelfCursor = selected is null ? -1 : Enumerable.Range(0, _shelfMatches.Count)
            .FirstOrDefault(i => _shelfMatches[i].Project.Id == selected, -1);
        // Virtualize whole rows. Searching and the scrollbar cover every project, but even a
        // large catalog builds only the capsules in the viewport.
        ProjectFilterResults.ItemsSource = _shelfMatches.Chunk(_shelfColumns).ToArray();
        ProjectShelfScroller.Offset = offset;
        ProjectFilterEmpty.IsVisible = _shelfMatches.Count == 0;
        ProjectFilterEmpty.Text = _shelfProjects.Count == 0 ? Loc.ProjectSwitcher_NoProjects : Loc.ProjectSwitcher_NoMatches;
    }

    private Button ProjectPill(MainViewModel vm, ProjectShelfEntry entry)
    {
        var project = entry.Project;
        var selected = project.Id == vm.SelectedProjectFilter;
        var folder = new PathIcon
        {
            Data = GetIconGeometry("Icon.Folder"), Width = 13, Height = 13,
            Foreground = new SolidColorBrush(LaunchpadProjectBadge.HueFor(project.Id)),
            Margin = new Thickness(0, 0, 8, 0)
        };
        var indicator = new TextBlock
        {
            Classes = { "shelf-unread" }, Tag = entry, FontSize = 11, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
        };
        var edge = new Panel { Width = 22, Height = 20, Children = { indicator } };
        var label = new TextBlock
        {
            Text = project.Name, FontSize = 12.5, FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2
        };
        DockPanel.SetDock(edge, Dock.Right);
        var button = new Button
        {
            Classes = { "project-switcher-row" }, Tag = entry,
            Content = new DockPanel { Children = { folder, edge, label } }
        };
        button.Classes.Set("selected", selected);
        button.Classes.Set("hot", _shelfCursor >= 0 && _shelfMatches[_shelfCursor] == entry);
        AutomationProperties.SetName(button, project.Name);
        var edit = new Button
        {
            Name = selected ? "ProjectEditButton" : null, Classes = { "subtle", "project-switcher-row-edit" },
            Content = new PathIcon { Data = GetIconGeometry("Icon.Gear"), Width = 12, Height = 12 }
        };
        AutomationProperties.SetName(edit, Loc.ProjectSwitcher_EditTooltip);
        edit.Click += (_, e) =>
        {
            e.Handled = true;
            SetProjectSwitcherOpen(false);
            vm.EditProjectCommand.Execute(project);
        };
        edge.Children.Add(edit);
        button.Click += (_, _) => SelectShelfProject(project);
        UpdateShelfIndicator(vm, button, indicator, entry);
        return button;
    }

    private void RefreshProjectIndicators(MainViewModel vm)
    {
        foreach (var indicator in ProjectFilterResults.GetVisualDescendants().OfType<TextBlock>())
            if (indicator.Tag is ProjectShelfEntry entry && indicator.FindAncestorOfType<Button>() is { } button)
                UpdateShelfIndicator(vm, button, indicator, entry);
    }

    private static void UpdateShelfIndicator(MainViewModel vm, Button button, TextBlock indicator, ProjectShelfEntry entry)
    {
        var project = entry.Project;
        var unread = vm.GetProjectUnreadCount(project.Id);
        indicator.Text = unread switch
        {
            > 99 => "99+",
            > 0 => unread.ToString(Loc.Culture),
            _ => project.IsRunning ? "●" : ""
        };
        var count = entry.ChatCount switch
        {
            0 => Loc.ProjectSwitcher_NoChats,
            1 => string.Format(Loc.Culture, Loc.Project_ChatCount, entry.ChatCount),
            _ => string.Format(Loc.Culture, Loc.Project_ChatCounts, entry.ChatCount)
        };
        AutomationProperties.SetHelpText(button, unread > 0
            ? $"{count} · {string.Format(Loc.Culture, Loc.Unread_ProjectTooltip, unread)}" : count);
    }

    private void OnProjectFilterSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || _shelfMatches.Count == 0)
            return;

        if (e.Key == Key.Enter)
        {
            SelectShelfProject(_shelfMatches[Math.Max(0, _shelfCursor)].Project);
            e.Handled = true;
            return;
        }

        // While editing the query, Left/Right belong to the caret. Up/Down must still
        // reach every match, including the other projects on the same row.
        var editing = !string.IsNullOrEmpty(ProjectFilterSearchBox.Text);
        var horizontal = ProjectFilterSearchBox.FlowDirection == FlowDirection.RightToLeft ? -1 : 1;
        var delta = e.Key switch
        {
            Key.Down => editing ? 1 : _shelfColumns,
            Key.Up => editing ? -1 : -_shelfColumns,
            Key.Right when !editing => horizontal,
            Key.Left when !editing => -horizontal,
            _ => 0
        };
        if (delta == 0)
            return;
        _shelfCursor = _shelfCursor < 0 ? 0 : Math.Clamp(_shelfCursor + delta, 0, _shelfMatches.Count - 1);
        ProjectFilterResults.ScrollIntoView(_shelfCursor / _shelfColumns);
        HighlightShelfItem(_shelfMatches[_shelfCursor]);
        e.Handled = true;
    }

    private void HighlightShelfItem(ProjectShelfEntry? entry)
    {
        foreach (var button in ProjectFilterResults.GetVisualDescendants().OfType<Button>())
            if (button.Tag is ProjectShelfEntry item)
                button.Classes.Set("hot", ReferenceEquals(item, entry));
    }

    private bool IsWithinProjectSwitcher(object? source) => source is Visual visual
        && (IsVisualOrDescendantOf(visual, ProjectSwitcherRoot) || IsVisualOrDescendantOf(visual, ProjectSwitchRevealHost));

    private void OnProjectSwitcherActionClick(object? sender, RoutedEventArgs e) => SetProjectSwitcherOpen(false);

    private void OnClearProjectFilter(object? sender, RoutedEventArgs e) => SelectShelfProject(null);

    private void SelectShelfProject(Project? project)
    {
        SetProjectSwitcherOpen(false);
        DismissChatHoverPreview();
        if (DataContext is not MainViewModel vm || vm.SelectedProjectFilter == project?.Id ||
            (project is not null && !vm.Projects.Contains(project)))
            return;

        ArmProjectChatListReveal();
        vm.SwitchShelfProject(project);
        Dispatcher.UIThread.Post(() =>
        {
            if (vm.SelectedProjectFilter == project?.Id)
                _chatListScroller!.Offset = new Vector(0, _projectListOffsets.GetValueOrDefault(project?.Id ?? Guid.Empty));
        }, DispatcherPriority.Loaded);
    }

    private void OnShelfPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_shelfPointer is not null || !IsLeftPointerPress(e.GetCurrentPoint(ProjectSwitchButton).Properties))
            return;
        e.Handled = true;
        if (_isProjectSwitcherOpen)
        {
            SetProjectSwitcherOpen(false);
            return;
        }
        _shelfPointer = e.Pointer;
        _shelfPress = e.GetPosition(ProjectSwitchButton);
        e.Pointer.Capture(ProjectSwitchButton);
        SetProjectSwitcherOpen(true);
    }

    private void OnShelfMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _shelfPointer)
            return;
        if (!_sliding)
        {
            var delta = e.GetPosition(ProjectSwitchButton) - _shelfPress;
            if (delta.X * delta.X + delta.Y * delta.Y < 36)
                return;
            _sliding = true;
        }
        var entry = ShelfItemAt(e);
        if (entry is null && IsOverShelfScroller(e))
            return;
        if (entry?.Project.Id == _previewProject)
            return;
        if (_previewProject is null)
            SlideFadeEntrance.StopComposited(ProjectSwitchRevealHost);
        HighlightShelfItem(entry);
        PreviewShelfProject(entry?.Project.Id);
    }

    private bool IsOverShelfScroller(PointerEventArgs e) =>
        new Rect(ProjectShelfScroller.Bounds.Size).Contains(e.GetPosition(ProjectShelfScroller));

    private ProjectShelfEntry? ShelfItemAt(PointerEventArgs e)
    {
        if (!IsOverShelfScroller(e))
            return null;

        // The trigger has pointer capture. Resolve the actual visible pill under the pointer,
        // not a cell behind the fixed header or footer after a scroll.
        var hit = ProjectShelfScroller.InputHitTest(e.GetPosition(ProjectShelfScroller)) as Visual;
        return hit?.GetSelfAndVisualAncestors().OfType<Button>()
            .Select(b => b.Tag).OfType<ProjectShelfEntry>().FirstOrDefault();
    }

    private void OnShelfReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _shelfPointer)
            return;
        e.Handled = true;
        var entry = ShelfItemAt(e);
        var moved = _sliding;
        ReleaseShelfPointer();
        if (entry is not null)
            SelectShelfProject(entry.Project);
        else if (moved)
            SetProjectSwitcherOpen(false);
        else
            FocusShelfSearch();
    }

    private void ReleaseShelfPointer()
    {
        var pointer = _shelfPointer;
        _shelfPointer = null;
        _sliding = false;
        if (pointer?.Captured == ProjectSwitchButton)
            pointer.Capture(null);
    }

    private void PreviewShelfProject(Guid? projectId)
    {
        if (_previewProject == projectId || DataContext is not MainViewModel vm)
            return;
        _previewProject = projectId;
        var rows = projectId is { } id
            ? vm.PreviewProjectChats(id, (int)Math.Ceiling(_chatListScroller!.Bounds.Height / 28) + 1)
            : null;
        _chatListScroller!.Opacity = rows is null ? 1 : 0;
        ProjectChatPreview.ItemsSource = rows;
        ProjectChatPreview.IsVisible = rows is { Count: > 0 };
        ProjectPreviewEmpty.IsVisible = rows is { Count: 0 };
    }
}
