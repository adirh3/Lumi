using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Converters;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.ViewModels;
using Lumi.Views.Management;
using StrataTheme.Animation;
using StrataTheme.Controls;

namespace Lumi.Views;

public partial class MainWindow
{
    private const int VisibleShelfRows = 4;
    private const double ShelfPillHeight = 40;
    private const double ShelfGap = 8;
    private readonly Dictionary<Guid, double> _projectListOffsets = [];
    private IReadOnlyList<ProjectShelfEntry> _shelfProjects = [];
    private IReadOnlyList<ProjectShelfEntry> _shelfMatches = [];
    private IReadOnlyList<ChatTag> _tagMatches = [];
    private int _shelfColumns;
    private int _shelfCursor = -1;
    private IPointer? _shelfPointer;
    private Point _shelfPress;
    private bool _sliding;
    private object? _previewChoice;
    private bool _shelfRefreshQueued;
    private bool _shelfCountsQueued;
    private ChatFilterCounts _shelfCounts = new();

    private void InitializeProjectShelf()
    {
        ProjectSwitcherRoot = this.GetControl<Panel>(nameof(ProjectSwitcherRoot));
        ProjectSwitchSlot = this.GetControl<Panel>(nameof(ProjectSwitchSlot));
        ProjectSwitchButton = this.GetControl<Button>(nameof(ProjectSwitchButton));
        ProjectSwitchTitleText = this.GetControl<TextBlock>(nameof(ProjectSwitchTitleText));
        ProjectSwitchAllIcon = this.GetControl<PathIcon>(nameof(ProjectSwitchAllIcon));
        ProjectSwitchFolder = this.GetControl<PathIcon>(nameof(ProjectSwitchFolder));
        ChatFilterGlyph = this.GetControl<StrataLineIcon>(nameof(ChatFilterGlyph));
        ChatFilterMore = this.GetControl<TextBlock>(nameof(ChatFilterMore));
        ClearProjectFilterButton = this.GetControl<Button>(nameof(ClearProjectFilterButton));
        ProjectSwitchRevealHost = this.GetControl<Border>(nameof(ProjectSwitchRevealHost));
        ProjectFilterSearchBox = this.GetControl<TextBox>(nameof(ProjectFilterSearchBox));
        ShelfClearAllButton = this.GetControl<Button>(nameof(ShelfClearAllButton));
        ShelfProjectsHeading = this.GetControl<Grid>(nameof(ShelfProjectsHeading));
        ShelfFiltersScroller = this.GetControl<ScrollViewer>(nameof(ShelfFiltersScroller));
        ShelfTagsSection = this.GetControl<StackPanel>(nameof(ShelfTagsSection));
        ShelfTagScroller = this.GetControl<ScrollViewer>(nameof(ShelfTagScroller));
        ShelfTagFilters = this.GetControl<WrapPanel>(nameof(ShelfTagFilters));
        ShelfStatusFilters = this.GetControl<UniformGrid>(nameof(ShelfStatusFilters));
        ProjectSwitcherNewButton = this.GetControl<Button>(nameof(ProjectSwitcherNewButton));
        ProjectShelfScroller = this.GetControl<ScrollViewer>(nameof(ProjectShelfScroller));
        ProjectFilterResults = this.GetControl<ItemsControl>(nameof(ProjectFilterResults));
        ProjectSwitchMetaText = this.GetControl<TextBlock>(nameof(ProjectSwitchMetaText));
        ProjectFilterEmpty = this.GetControl<TextBlock>(nameof(ProjectFilterEmpty));
        ProjectChatPreview = this.GetControl<ItemsControl>(nameof(ProjectChatPreview));
        ProjectPreviewEmpty = this.GetControl<TextBlock>(nameof(ProjectPreviewEmpty));
        SidebarNewChatLabel = this.GetControl<TextBlock>(nameof(SidebarNewChatLabel));

        foreach (var status in Enum.GetValues<ChatFilterStatus>())
            ShelfStatusFilters.Children.Add(FilterPill(status, ChatListFilter.Label(status)));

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
        ProjectSwitchSlot.SizeChanged += (_, _) =>
        {
            if (DataContext is MainViewModel { HasChatFilters: true } vm)
                UpdateProjectSwitcherSummary(vm);
        };
    }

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
        var summary = scoped ? string.Join(" · ", parts) : Loc.ProjectSwitcher_AllChats;
        var compact = parts.Count > 1 && !FitsSwitcher(summary);
        ProjectSwitchTitleText.Text = compact ? parts[0] : summary;
        ChatFilterMore.IsVisible = compact;
        ChatFilterMore.Text = compact ? $"+{parts.Count - 1}" : "";
        AutomationProperties.SetName(ProjectSwitchButton, summary);
        ProjectSwitcherRoot.Classes.Set("scoped", scoped);
        var hint = Loc.Get("ProjectSwitcher_SlideHint");
        ToolTip.SetTip(ProjectSwitchButton, scoped ? $"{summary}\n{hint}" : hint);
        var clear = vm.HasChatFilters ? Loc.Get("Library_ClearFilters") : Loc.ProjectSwitcher_AllChats;
        ToolTip.SetTip(ClearProjectFilterButton, clear);
        AutomationProperties.SetName(ClearProjectFilterButton, clear);
        ProjectSwitchAllIcon.IsVisible = !scoped;
        ClearProjectFilterButton.IsVisible = ShelfClearAllButton.IsVisible = scoped;
        ProjectSwitchFolder.IsVisible = project is not null;
        ChatFilterGlyph.IsVisible = project is null && scoped;
        if (project is not null)
            ProjectSwitchFolder.Foreground = new SolidColorBrush(LaunchpadProjectBadge.HueFor(project.Id));
        else if (tags.Count > 0)
            SetFilterGlyph(ChatFilterGlyph, tags[0]);
        else if (status.HasValue)
            SetFilterGlyph(ChatFilterGlyph, status.Value);
    }

    private bool FitsSwitcher(string text)
    {
        var title = ProjectSwitchTitleText;
        using var layout = new TextLayout(text, new Typeface(title.FontFamily, title.FontStyle, title.FontWeight), title.FontSize, null);
        // The inset clear button and padding occupy 44 DIP; narrow headers omit the leading icon.
        var chrome = ProjectSwitcherRoot.Classes.Contains("narrow") ? 44 : 65;
        return layout.Width + chrome <= ProjectSwitchSlot.Bounds.Width;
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
            PreviewShelfChoice(null);
            ProjectSwitchRevealHost.LayoutUpdated -= OnShelfLayoutUpdated;
            _chatWorkspace!.IsPageContentVisible = true;
            ProjectSwitchRevealHost.IsVisible = false;
            SlideFadeEntrance.StopComposited(ProjectSwitchRevealHost);
            ProjectFilterSearchBox.Text = "";
            ProjectFilterResults.ItemsSource = null;
            _shelfProjects = _shelfMatches = [];
            ShelfTagFilters.Children.Clear();
            _tagMatches = [];
            _shelfCounts = new();
            _shelfCursor = -1;
            return;
        }

        DismissChatHoverPreview();
        if (DataContext is not MainViewModel vm)
            return;
        if (_isUnreadPanelOpen)
            vm.CloseUnreadPanelCommand.Execute(null);
        PositionShelf();
        RefreshProjectSwitcher(vm);
        // Fit the translated labels and counts once, so a live update never moves a target.
        ShelfStatusFilters.Columns = 4;
        ShelfStatusFilters.Measure(Size.Infinity);
        if (ShelfStatusFilters.DesiredSize.Width + 28 > ProjectSwitchRevealHost.Width)
            ShelfStatusFilters.Columns = 2;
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
        var shelfWidth = Math.Min(536, width - (beside ? sidebar + 26 : 24));
        ProjectSwitchRevealHost.Width = Math.Max(0, shelfWidth);
        ProjectSwitchRevealHost.Margin = new Thickness(beside ? sidebar + 11 : 12,
            BaseTitleBarHeight + (beside ? 2 : 40), 0, 0);
        ProjectSwitchRevealHost.MaxHeight = Math.Max(0, _mainPanel.Bounds.Height - ProjectSwitchRevealHost.Margin.Top - 10);
        // Keep one project row below the search, heading and insets even at high UI zoom.
        const double headerAndInsets = 104;
        ShelfFiltersScroller.MaxHeight = Math.Max(ShelfPillHeight,
            ProjectSwitchRevealHost.MaxHeight - headerAndInsets - ShelfPillHeight - ShelfGap);
        ShelfFiltersScroller.Offset = default;
        _shelfColumns = shelfWidth >= 460 ? 3 : 2;
        ProjectSwitchRevealHost.Classes.Set("compact", shelfWidth < 380);
        ToolTip.SetTip(ProjectSwitcherNewButton, shelfWidth < 380 ? Loc.Projects_New : null);
    }

    private void RefreshProjectSwitcher(MainViewModel vm)
    {
        UpdateProjectSwitcherSummary(vm);
        if (!_isProjectSwitcherOpen || _sliding)
            return;
        _shelfProjects = vm.GetProjectShelf(_shelfColumns * VisibleShelfRows);
        var hint = vm.ChatTagsVM.HasTags ? Loc.Get("ChatFilter_Search") : Loc.ProjectSwitcher_SearchPlaceholder;
        ProjectFilterSearchBox.PlaceholderText = ProjectSwitchRevealHost.Width >= 380 ? hint : Loc.Get("Sidebar_Search_Short");
        AutomationProperties.SetName(ProjectFilterSearchBox, hint);
        _shelfCounts = vm.GetChatFilterCounts();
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
        if (DataContext is not MainViewModel vm)
            return;
        var selected = preservePosition ? ShelfResultAt(_shelfCursor) : null;
        var offset = preservePosition ? ProjectShelfScroller.Offset : default;
        var tagOffset = preservePosition ? ShelfTagScroller.Offset : default;
        var query = ProjectFilterSearchBox.Text;
        _shelfMatches = MainViewModel.SearchProjectShelf(_shelfProjects, query);
        _tagMatches = vm.SearchShelfTags(query);
        _shelfCursor = selected switch
        {
            ProjectShelfEntry p => Enumerable.Range(0, _shelfMatches.Count)
                .FirstOrDefault(i => _shelfMatches[i].Project.Id == p.Project.Id, -1),
            ChatTag t => Enumerable.Range(_shelfMatches.Count, _tagMatches.Count)
                .FirstOrDefault(i => _tagMatches[i - _shelfMatches.Count].Id == t.Id, -1),
            _ => -1
        };
        // Virtualize whole rows. Searching and the scrollbar cover every project, but even a
        // large catalog builds only the capsules in the viewport.
        ProjectFilterResults.ItemsSource = _shelfMatches.Chunk(_shelfColumns).ToArray();
        ProjectShelfScroller.Offset = offset;
        ShelfProjectsHeading.IsVisible = _shelfMatches.Count > 0 || string.IsNullOrWhiteSpace(query);
        ProjectSwitchMetaText.Text = _shelfMatches.Count == 0 ? Loc.Get("Customize_Projects")
            : ManagementText.Count(_shelfMatches.Count, Loc.ProjectSwitcher_CountOne, Loc.ProjectSwitcher_CountMany);
        ProjectFilterEmpty.IsVisible = _shelfMatches.Count == 0 && _tagMatches.Count == 0;
        ProjectFilterEmpty.Text = string.IsNullOrWhiteSpace(query) ? Loc.ProjectSwitcher_NoProjects
            : vm.ChatTagsVM.HasTags ? Loc.Get("ChatFilter_NoMatches") : Loc.ProjectSwitcher_NoMatches;
        ShelfTagsSection.IsVisible = _tagMatches.Count > 0;
        ShelfTagFilters.Children.Clear();
        foreach (var tag in _tagMatches)
            ShelfTagFilters.Children.Add(FilterPill(tag, tag.Name));
        ShelfTagScroller.Offset = tagOffset;
        UpdateFilterCounts(vm);
        HighlightShelfItem(ShelfResultAt(_shelfCursor));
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
        button.Classes.Set("hot", ReferenceEquals(ShelfResultAt(_shelfCursor), entry));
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
        button.Click += (_, _) => ChooseShelfItem(entry);
        UpdateShelfIndicator(vm, button, indicator, entry);
        return button;
    }

    private void RefreshProjectIndicators(MainViewModel vm)
    {
        foreach (var indicator in ProjectFilterResults.GetVisualDescendants().OfType<TextBlock>())
            if (indicator.Tag is ProjectShelfEntry entry && indicator.FindAncestorOfType<Button>() is { } button)
                UpdateShelfIndicator(vm, button, indicator, entry);
    }

    private void UpdateShelfIndicator(MainViewModel vm, Button button, TextBlock indicator, ProjectShelfEntry entry)
    {
        var project = entry.Project;
        var number = _shelfCounts.Projects.GetValueOrDefault(project.Id);
        var filtered = vm.HasChatFilters;
        button.Classes.Set("no-matches", filtered && number == 0);
        indicator.Text = number switch
        {
            > 99 => "99+",
            > 0 => number.ToString(Loc.Culture),
            _ when filtered => "",
            _ => project.IsRunning ? "●" : ""
        };
        var chats = filtered ? number : entry.ChatCount;
        var count = chats switch
        {
            0 => Loc.ProjectSwitcher_NoChats,
            1 => string.Format(Loc.Culture, Loc.Project_ChatCount, chats),
            _ => string.Format(Loc.Culture, Loc.Project_ChatCounts, chats)
        };
        AutomationProperties.SetHelpText(button, !filtered && number > 0
            ? $"{count} · {string.Format(Loc.Culture, Loc.Unread_ProjectTooltip, number)}" : count);
    }

    private sealed class ShelfFilterButton(string label) : ToggleButton
    {
        protected override Type StyleKeyOverride => typeof(ToggleButton);
        public string Label { get; } = label;
        public TextBlock Count { get; } = new() { Classes = { "filter-count" }, VerticalAlignment = VerticalAlignment.Center };
    }

    private static void SetFilterGlyph(StrataLineIcon icon, object choice)
    {
        icon.Classes.Set("filter-needs", choice is ChatFilterStatus.NeedsYou);
        icon.Classes.Set("filter-working", choice is ChatFilterStatus.Working);
        icon.Classes.Set("filter-unread", choice is ChatFilterStatus.Unread);
        icon.Classes.Set("filter-read", choice is ChatFilterStatus.Read);
        icon.Data = choice switch
        {
            ChatFilterStatus.NeedsYou => StrataIcons.Bell,
            ChatFilterStatus.Working => StrataIcons.Wave,
            ChatFilterStatus.Unread => StrataIcons.Mail,
            ChatFilterStatus.Read => StrataIcons.CheckCircle,
            _ => StrataIcons.Tag
        };
        if (choice is ChatTag tag)
            icon.Foreground = ChatTagBrushConverter.CreateBrush(tag.Color);
        else
            icon.ClearValue(StrataLineIcon.ForegroundProperty);
    }

    private ShelfFilterButton FilterPill(object choice, string label)
    {
        var button = new ShelfFilterButton(label)
        {
            Tag = choice, Classes = { "shelf-filter" },
            Name = choice is ChatTag tag ? $"TagFilter_{tag.Id:N}" : $"{choice}FilterPill"
        };
        button.Classes.Set("tag", choice is ChatTag);
        var icon = new StrataLineIcon
        {
            Width = 16, Height = 16, StrokeThickness = 1.9, Margin = new Thickness(0, 0, 5, 0)
        };
        SetFilterGlyph(icon, choice);
        var title = new TextBlock
        {
            Text = label, Classes = { "filter-name" }, FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        };
        if (choice is ChatFilterStatus)
        {
            title.TextWrapping = TextWrapping.Wrap;
            title.MaxLines = 2;
            title.LineHeight = 15;
        }
        DockPanel.SetDock(button.Count, Dock.Right);
        button.Count.Margin = new Thickness(6, 0, 0, 0);
        button.Content = new DockPanel { Children = { icon, button.Count, title } };
        button.Click += (_, _) => ChooseShelfItem(choice);
        if (choice is ChatFilterStatus.Working)
        {
            var hint = Loc.Get("ChatFilter_WorkingHint");
            AutomationProperties.SetHelpText(button, hint);
            ToolTip.SetTip(button, hint);
            ToolTip.SetPlacement(button, PlacementMode.Bottom);
            ToolTip.SetVerticalOffset(button, 6);
        }
        return button;
    }

    private void QueueShelfCounts(MainViewModel vm)
    {
        if (!_isProjectSwitcherOpen || _shelfCountsQueued)
            return;
        _shelfCountsQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _shelfCountsQueued = false;
            if (_isProjectSwitcherOpen && ReferenceEquals(vm, DataContext))
            {
                _shelfCounts = vm.GetChatFilterCounts();
                UpdateFilterCounts(vm);
                RefreshProjectIndicators(vm);
            }
        }, DispatcherPriority.Loaded);
    }

    private void UpdateFilterCounts(MainViewModel vm)
    {
        foreach (var button in ShelfStatusFilters.Children.Concat(ShelfTagFilters.Children).OfType<ShelfFilterButton>())
        {
            var (count, active) = button.Tag switch
            {
                ChatTag tag => (_shelfCounts.Tags.GetValueOrDefault(tag.Id), vm.ChatFilter.IncludesTag(tag.Id)),
                ChatFilterStatus status => (_shelfCounts.Statuses.GetValueOrDefault(status), vm.ChatFilter.Status == status),
                _ => throw new InvalidOperationException("Unknown chat filter.")
            };
            button.IsChecked = active;
            button.Classes.Set("no-matches", !active && count == 0);
            button.Count.Text = count.ToString(Loc.Culture);
            AutomationProperties.SetName(button, $"{button.Label} · {button.Count.Text}");
        }
    }

    private object? ShelfResultAt(int index) => index < _shelfMatches.Count
        ? _shelfMatches.ElementAtOrDefault(index)
        : _tagMatches.ElementAtOrDefault(index - _shelfMatches.Count);

    private void OnProjectFilterSearchKeyDown(object? sender, KeyEventArgs e)
    {
        var count = _shelfMatches.Count + _tagMatches.Count;
        if (e.Source != ProjectFilterSearchBox || e.KeyModifiers != KeyModifiers.None || count == 0)
            return;

        if (e.Key == Key.Enter)
        {
            var query = ProjectFilterSearchBox.Text?.Trim();
            // An exact tag takes precedence over a fuzzy match in a project's instructions.
            var preferTag = _tagMatches.Count > 0 && string.Equals(query, _tagMatches[0].Name, StringComparison.CurrentCultureIgnoreCase)
                && !string.Equals(query, _shelfMatches.FirstOrDefault()?.Project.Name, StringComparison.CurrentCultureIgnoreCase);
            var index = _shelfCursor >= 0 ? _shelfCursor : preferTag ? _shelfMatches.Count : 0;
            ChooseShelfItem(ShelfResultAt(index)!, dismiss: true);
            e.Handled = true;
            return;
        }

        // While editing the query, Left/Right belong to the caret. Up/Down must still
        // reach every match, including the other projects on the same row.
        var editing = !string.IsNullOrEmpty(ProjectFilterSearchBox.Text);
        var horizontal = ProjectFilterSearchBox.FlowDirection == FlowDirection.RightToLeft ? -1 : 1;
        var vertical = editing || _shelfCursor >= _shelfMatches.Count ? 1 : _shelfColumns;
        var delta = e.Key switch
        {
            Key.Down => vertical,
            Key.Up => -vertical,
            Key.Right when !editing => horizontal,
            Key.Left when !editing => -horizontal,
            _ => 0
        };
        if (delta == 0)
            return;
        _shelfCursor = _shelfCursor < 0 ? 0 : Math.Clamp(_shelfCursor + delta, 0, count - 1);
        if (_shelfCursor < _shelfMatches.Count)
            ProjectFilterResults.ScrollIntoView(_shelfCursor / _shelfColumns);
        else
            ShelfTagFilters.Children[_shelfCursor - _shelfMatches.Count].BringIntoView();
        HighlightShelfItem(ShelfResultAt(_shelfCursor));
        e.Handled = true;
    }

    private void HighlightShelfItem(object? choice)
    {
        foreach (var button in ProjectFilterResults.GetVisualDescendants().OfType<Button>())
            if (button.Tag is ProjectShelfEntry item)
                button.Classes.Set("hot", ReferenceEquals(item, choice));
        foreach (var button in ShelfStatusFilters.Children.Concat(ShelfTagFilters.Children))
            button.Classes.Set("hot", Equals(button.Tag, choice));
    }

    private bool IsWithinProjectSwitcher(object? source) => source is Visual visual
        && (IsVisualOrDescendantOf(visual, ProjectSwitcherRoot) || IsVisualOrDescendantOf(visual, ProjectSwitchRevealHost));

    private void OnProjectSwitcherActionClick(object? sender, RoutedEventArgs e) => SetProjectSwitcherOpen(false);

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

    private void OnShelfClearAll(object? sender, RoutedEventArgs e)
    {
        SelectShelfProject(null);
        if (DataContext is MainViewModel vm)
            vm.ClearChatFiltersCommand.Execute(null);
    }

    private static ChatListFilter FilterForChoice(ChatListFilter filter, object choice) => choice switch
    {
        ChatTag tag => filter.Toggle(tag),
        ChatFilterStatus status => filter.Toggle(status),
        _ => filter
    };

    private void ChooseShelfItem(object choice, bool dismiss = false)
    {
        if (DataContext is not MainViewModel vm)
            return;
        if (choice is ProjectShelfEntry entry)
        {
            SelectShelfProject(entry.Project.Id == vm.SelectedProjectFilter ? null : entry.Project);
            return;
        }

        // Keep the shelf open for a second filter; Enter and press-slide are quick picks.
        if (dismiss)
            SetProjectSwitcherOpen(false);
        else if (!string.IsNullOrEmpty(ProjectFilterSearchBox.Text))
        {
            ProjectFilterSearchBox.Focus();
            ProjectFilterSearchBox.Text = "";
        }
        vm.SetChatFilter(FilterForChoice(vm.ChatFilter, choice));
    }

    private void SelectShelfProject(Project? project)
    {
        SetProjectSwitcherOpen(false);
        DismissChatHoverPreview();
        if (DataContext is not MainViewModel vm || vm.SelectedProjectFilter == project?.Id ||
            (project is not null && !vm.Projects.Contains(project)))
            return;

        ArmProjectChatListReveal();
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
        var choice = ShelfItemAt(e);
        if (choice is null && (IsOver(ProjectShelfScroller) || IsOver(ShelfTagScroller) || IsOver(ShelfStatusFilters)))
            return;
        if (Equals(choice, _previewChoice))
            return;
        if (_previewChoice is null)
            SlideFadeEntrance.StopComposited(ProjectSwitchRevealHost);
        HighlightShelfItem(choice);
        PreviewShelfChoice(choice);

        bool IsOver(Control control) => control.IsEffectivelyVisible
            && new Rect(control.Bounds.Size).Contains(e.GetPosition(control));
    }

    private object? ShelfItemAt(PointerEventArgs e)
    {
        // The trigger has pointer capture. Hit test the shelf itself to respect both scroll clips.
        var hit = ProjectSwitchRevealHost.InputHitTest(e.GetPosition(ProjectSwitchRevealHost)) as Visual;
        return hit?.GetSelfAndVisualAncestors().OfType<Button>()
            .Select(b => b.Tag).FirstOrDefault(tag => tag is ProjectShelfEntry or ChatTag or ChatFilterStatus);
    }

    private void OnShelfReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _shelfPointer)
            return;
        e.Handled = true;
        var choice = ShelfItemAt(e);
        var moved = _sliding;
        ReleaseShelfPointer();
        if (choice is not null)
            ChooseShelfItem(choice, dismiss: true);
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

    private void PreviewShelfChoice(object? choice)
    {
        if (Equals(_previewChoice, choice) || DataContext is not MainViewModel vm)
            return;
        _previewChoice = choice;
        var projectId = choice is ProjectShelfEntry entry
            ? entry.Project.Id == vm.SelectedProjectFilter ? null : entry.Project.Id
            : vm.SelectedProjectFilter;
        var filter = choice is null ? default : FilterForChoice(vm.ChatFilter, choice);
        var rows = choice is null ? null : vm.PreviewProjectChats(projectId, filter,
            (int)Math.Ceiling(_chatListScroller!.Bounds.Height / 28) + 1);
        _chatListScroller!.Opacity = rows is null ? 1 : 0;
        ProjectChatPreview.ItemsSource = rows;
        ProjectChatPreview.IsVisible = rows is { Count: > 0 };
        ProjectPreviewEmpty.Text = filter == default ? Loc.ProjectSwitcher_NoChats : Loc.Get("ChatFilter_Empty");
        ProjectPreviewEmpty.IsVisible = rows is { Count: 0 };
    }
}
