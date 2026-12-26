using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Converters;
using Lumi.UI;
using StrataTheme.Animation;
using StrataTheme.Controls;

namespace Lumi.Views.Controls;

/// <summary>
/// The card that narrows a list of chats to a project, tags and a state, over an <see cref="IChatFilter"/>. Its opener opens
/// it with a click, or in one stroke: pressed and slid onto a choice, the choice is made as the press ends.
/// </summary>
public sealed partial class ChatFilterShelf : SidebarCard
{
    public const double WidestShelf = 536;
    private const int VisibleRows = 4;
    private const double PillHeight = 40;
    private const double PillGap = 8;

    private static readonly (ChatFilterKind Kind, string Word)[] States =
    [
        (ChatFilterKind.NeedsYou, "NeedsYou_Title"), (ChatFilterKind.Working, "ChatHover_StateWorking"),
        (ChatFilterKind.Unread, "ChatFilter_Unread"), (ChatFilterKind.Read, "ChatFilter_Read")
    ];

    private IReadOnlyList<ChatFilterOption> _projects = [];
    private IReadOnlyList<ChatFilterOption> _tags = [];
    private IChatFilter? _filter;
    private int _columns = 3;
    private int _cursor = -1;
    private Button _opener = null!;
    private IPointer? _pointer;
    private Point _press;
    private bool _isSliding;
    private ChatFilterOption? _previewed;
    private bool _isRefreshQueued;
    private bool _areCountsQueued;

    public ChatFilterShelf()
    {
        AvaloniaXamlLoader.Load(this);
        foreach (var (kind, word) in States)
            StatePills.Children.Add(FilterPill(new(kind, default, UIText.Lookup(word))));

        ProjectScroller.MaxHeight = VisibleRows * (PillHeight + PillGap);
        ProjectRows.ItemTemplate = new FuncDataTemplate<ChatFilterOption[]>((options, _) =>
        {
            var row = new UniformGrid
            {
                Columns = _columns, Rows = 1, ColumnSpacing = PillGap, Height = PillHeight,
                Margin = new Thickness(0, 0, 0, PillGap)
            };
            foreach (var option in options ?? [])
                row.Children.Add(PillFor(option));
            return row;
        });
        // TextChanged is posted. A fast Enter must choose from the text already in the box.
        Search.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && IsOpen && _pointer is null)
                Find();
        };
        Search.AddHandler(KeyDownEvent, OnSearchKeyDown, RoutingStrategies.Tunnel);
        GroupsByStatus.IsCheckedChanged += (_, _) =>
        {
            if (IsOpen && Filter is { } filter)
                filter.ChatListGroupByStatus = GroupsByStatus.IsChecked == true;
        };
        // While a press slides, it keeps the card open wherever the focus goes.
        Dismissed += () =>
        {
            if (_pointer is null)
                SetOpen(false);
        };
    }

    private TextBox Search => this.GetControl<TextBox>("ProjectFilterSearchBox");
    private Button ClearAllButton => this.GetControl<Button>("ShelfClearAllButton");
    private Grid Body => this.GetControl<Grid>("ShelfContent");
    private ScrollViewer ProjectScroller => this.GetControl<ScrollViewer>("ProjectShelfScroller");
    private ItemsControl ProjectRows => this.GetControl<ItemsControl>("ProjectFilterResults");
    private ScrollViewer TagScroller => this.GetControl<ScrollViewer>("ShelfTagScroller");
    private WrapPanel TagPills => this.GetControl<WrapPanel>("ShelfTagFilters");
    private UniformGrid StatePills => this.GetControl<UniformGrid>("ShelfStatusFilters");
    private ToggleSwitch GroupsByStatus => this.GetControl<ToggleSwitch>("GroupByStatusToggleButton");

    public IChatFilter? Filter
    {
        get => _filter;
        set
        {
            if (_filter == value)
                return;
            SetOpen(false);
            _filter = value;
        }
    }

    public bool IsOpen { get; private set; }

    /// <summary>It is about to show, so its holder puts it in place.</summary>
    public event Action? Opening;

    /// <summary>It showed, or went away.</summary>
    public event Action? OpenChanged;

    /// <summary>The choice under a press that slides over the card, then none.</summary>
    public event Action<ChatFilterOption?>? Previewing;

    protected override Control ReturnsFocusTo => _opener;

    /// <param name="around">What belongs to the opener. Turning to it leaves the card open.</param>
    public void OpenWith(Button opener, Control around)
    {
        _opener = opener;
        Trigger = around;
        opener.Click += (_, e) =>
        {
            SetOpen(!IsOpen);
            e.Handled = true;
        };
        opener.AddHandler(PointerPressedEvent, OnOpenerPressed, RoutingStrategies.Tunnel);
        // Once pressed, the stroke is the card's, though a phone's shell takes a release after a drag for a scroll.
        opener.AddHandler(PointerMovedEvent, OnOpenerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        opener.AddHandler(PointerReleasedEvent, OnOpenerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        opener.PointerCaptureLost += (_, e) =>
        {
            if (ReferenceEquals(e.Pointer, _pointer))
                SetOpen(false);
        };
    }

    // ── Opening ─────────────────────────────────────────────────────────────

    public void SetOpen(bool open)
    {
        if (IsOpen == open || Filter is not { } filter)
            return;

        if (!open)
        {
            ReleasePointer();
            Preview(null);
            IsOpen = false;
            filter.ChoicesChanged -= QueueRefresh;
            filter.CountsChanged -= QueueCounts;
            Close();
            Search.Text = "";
            ProjectRows.ItemsSource = null;
            TagPills.Children.Clear();
            _projects = _tags = [];
            _cursor = -1;
            OpenChanged?.Invoke();
            return;
        }

        Opening?.Invoke();
        Fit();
        GroupsByStatus.IsChecked = filter.ChatListGroupByStatus;
        this.GetControl<Button>("ProjectSwitcherNewButton").IsVisible = filter.CanManage;
        this.GetControl<Button>("ProjectSwitcherManageButton").IsVisible = filter.CanManage;
        this.GetControl<Button>("ShelfManageTagsButton").IsVisible = filter.CanManage;
        IsOpen = true;
        filter.ChoicesChanged += QueueRefresh;
        filter.CountsChanged += QueueCounts;
        Refresh();
        // Fit the translated labels and counts once, so a live update never moves a target.
        StatePills.Columns = 4;
        StatePills.Measure(Size.Infinity);
        if (StatePills.DesiredSize.Width + 28 > Width)
            StatePills.Columns = 2;
        OpenChanged?.Invoke();
        Open(animate: !UIMotion.GetIsOff(this));
        if (_pointer is null)
            FocusSearch();
    }

    private void Fit()
    {
        // Keep one project row below the search, heading and insets even at high UI zoom.
        const double headerAndInsets = 104;
        var filters = this.GetControl<ScrollViewer>("ShelfFiltersScroller");
        filters.MaxHeight = Math.Max(PillHeight, MaxHeight - headerAndInsets - PillHeight - PillGap);
        filters.Offset = default;
        _columns = Width >= 460 ? 3 : 2;
        var isCompact = Width < 380;
        Body.Classes.Set("compact", isCompact);
        ToolTip.SetTip(this.GetControl<Button>("ProjectSwitcherNewButton"), isCompact ? UIText.Lookup("Projects_New") : null);
    }

    private void FocusSearch() => Dispatcher.UIThread.Post(() =>
    {
        if (IsOpen && _pointer is null)
            Search.Focus();
    }, DispatcherPriority.Input);

    // ── What it shows ───────────────────────────────────────────────────────

    private void QueueRefresh()
    {
        if (_isRefreshQueued)
            return;
        _isRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _isRefreshQueued = false;
            if (IsOpen && !_isSliding)
                Refresh();
        }, DispatcherPriority.Loaded);
    }

    private void QueueCounts()
    {
        if (_areCountsQueued)
            return;
        _areCountsQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _areCountsQueued = false;
            if (!IsOpen)
                return;
            ShowCounts();
            foreach (var pill in ProjectRows.GetVisualDescendants().OfType<ProjectPill>())
                ShowProjectCount(pill);
        }, DispatcherPriority.Loaded);
    }

    private void Refresh()
    {
        if (Filter is not { } filter)
            return;
        filter.LoadProjects(_columns * VisibleRows);
        var hint = UIText.Lookup(filter.HasTags ? "ChatFilter_Search" : "ProjectSwitcher_SearchPlaceholder");
        Search.PlaceholderText = Width >= 380 ? hint : UIText.Lookup("Sidebar_Search_Short");
        AutomationProperties.SetName(Search, hint);
        Find(preservePosition: ProjectRows.ItemsSource is not null);
    }

    private void Find(bool preservePosition = false)
    {
        if (Filter is not { } filter)
            return;
        var selected = preservePosition ? OptionAt(_cursor) : null;
        var offset = preservePosition ? ProjectScroller.Offset : default;
        var tagOffset = preservePosition ? TagScroller.Offset : default;
        var query = Search.Text;
        _projects = filter.FindProjects(query);
        _tags = filter.FindTags(query);
        _cursor = selected is null ? -1
            : Enumerable.Range(0, _projects.Count + _tags.Count).FirstOrDefault(i => selected.IsSameAs(OptionAt(i)), -1);
        // Virtualize whole rows. Searching and the scrollbar cover every project, but even a
        // large catalog builds only the capsules in the viewport.
        ProjectRows.ItemsSource = _projects.Chunk(_columns).ToArray();
        ProjectScroller.Offset = offset;
        var isSearching = !string.IsNullOrWhiteSpace(query);
        this.GetControl<Grid>("ShelfProjectsHeading").IsVisible = _projects.Count > 0 || !isSearching;
        this.GetControl<TextBlock>("ProjectSwitchMetaText").Text = _projects.Count switch
        {
            0 => UIText.Lookup("Customize_Projects"),
            1 => UIText.Lookup("ProjectSwitcher_CountOne"),
            var count => UIText.Format("ProjectSwitcher_CountMany", count)
        };
        var empty = this.GetControl<TextBlock>("ProjectFilterEmpty");
        empty.IsVisible = _projects.Count == 0 && _tags.Count == 0;
        empty.Text = UIText.Lookup(!isSearching ? "ProjectSwitcher_NoProjects"
            : filter.HasTags ? "ChatFilter_NoMatches" : "ProjectSwitcher_NoMatches");
        this.GetControl<StackPanel>("ShelfTagsSection").IsVisible = _tags.Count > 0;
        TagPills.Children.Clear();
        foreach (var tag in _tags)
            TagPills.Children.Add(FilterPill(tag));
        TagScroller.Offset = tagOffset;
        ShowCounts();
        Highlight(OptionAt(_cursor));
    }

    private ChatFilterOption? OptionAt(int index) => index < _projects.Count
        ? _projects.ElementAtOrDefault(index)
        : _tags.ElementAtOrDefault(index - _projects.Count);

    private void ShowCounts()
    {
        if (Filter is not { } filter)
            return;
        ClearAllButton.IsVisible = filter.HasChatScope;
        foreach (var pill in StatePills.Children.Concat(TagPills.Children).OfType<StatePill>())
        {
            var isChosen = filter.IsChosen(pill.Option);
            var count = filter.CountOf(pill.Option);
            pill.IsChecked = isChosen;
            pill.Classes.Set("no-matches", !isChosen && count is { Shown: 0 });
            pill.Count.Text = count?.Shown.ToString(CultureInfo.CurrentCulture) ?? "";
            AutomationProperties.SetName(pill, count is null ? pill.Option.Name : $"{pill.Option.Name} · {pill.Count.Text}");
        }
    }

    private sealed class ProjectPill(ChatFilterOption option) : Button
    {
        protected override Type StyleKeyOverride => typeof(Button);
        public ChatFilterOption Option { get; } = option;
        public TextBlock Count { get; } = new()
        {
            Classes = { "shelf-unread" }, FontSize = 11, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
        };
    }

    private ProjectPill PillFor(ChatFilterOption option)
    {
        var filter = Filter;
        var isChosen = filter?.IsChosen(option) == true;
        var folder = new PathIcon
        {
            Data = Glyph("Icon.Folder"), Width = 13, Height = 13,
            Foreground = new SolidColorBrush(ChatMark.HueFor(option.Id)),
            Margin = new Thickness(0, 0, 8, 0)
        };
        var label = new TextBlock
        {
            Text = option.Name, FontSize = 12.5, FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2
        };
        var pill = new ProjectPill(option) { Classes = { "project-switcher-row" }, Tag = option };
        var edge = new Panel { Width = 22, Height = 20, Children = { pill.Count } };
        DockPanel.SetDock(edge, Dock.Right);
        pill.Content = new DockPanel { Children = { folder, edge, label } };
        pill.Classes.Set("selected", isChosen);
        pill.Classes.Set("hot", option.IsSameAs(OptionAt(_cursor)));
        AutomationProperties.SetName(pill, option.Name);
        if (filter is { CanManage: true })
        {
            var edit = new Button
            {
                Name = isChosen ? "ProjectEditButton" : null, Classes = { "subtle", "project-switcher-row-edit" },
                Content = new PathIcon { Data = Glyph("Icon.Gear"), Width = 12, Height = 12 }
            };
            AutomationProperties.SetName(edit, UIText.Lookup("ProjectSwitcher_EditTooltip"));
            edit.Click += (_, e) =>
            {
                e.Handled = true;
                SetOpen(false);
                filter.EditProject(option.Id);
            };
            edge.Children.Add(edit);
        }
        pill.Click += (_, _) => Choose(option);
        ShowProjectCount(pill);
        return pill;
    }

    private Geometry? Glyph(string key) => this.TryFindResource(key, out var glyph) ? glyph as Geometry : null;

    private void ShowProjectCount(ProjectPill pill)
    {
        if (Filter is not { } filter)
            return;
        var isFiltered = filter.HasChatFilters;
        var known = filter.CountOf(pill.Option);
        pill.Classes.Set("no-matches", isFiltered && known is { Shown: 0 });
        pill.Count.Text = known switch
        {
            { Shown: > 99 } => "99+",
            { Shown: > 0 and var shown } => shown.ToString(CultureInfo.CurrentCulture),
            { IsWorking: true } when !isFiltered => "●",
            _ => ""
        };
        if (known is not { } count)
        {
            pill.ClearValue(AutomationProperties.HelpTextProperty);
            return;
        }

        var chats = (isFiltered ? count.Shown : count.Chats) switch
        {
            0 => UIText.Lookup("ProjectSwitcher_NoChats"),
            1 => UIText.Format("Project_ChatCount", 1),
            var many => UIText.Format("Project_ChatCounts", many)
        };
        AutomationProperties.SetHelpText(pill, !isFiltered && count.Shown > 0
            ? $"{chats} · {UIText.Format("Unread_ProjectTooltip", count.Shown)}" : chats);
    }

    private sealed class StatePill(ChatFilterOption option) : ToggleButton
    {
        protected override Type StyleKeyOverride => typeof(ToggleButton);
        public ChatFilterOption Option { get; } = option;
        public TextBlock Count { get; } = new() { Classes = { "filter-count" }, VerticalAlignment = VerticalAlignment.Center };
    }

    private StatePill FilterPill(ChatFilterOption option)
    {
        var isTag = option.Kind == ChatFilterKind.Tag;
        var pill = new StatePill(option)
        {
            Tag = option, Classes = { "shelf-filter" },
            Name = isTag ? $"TagFilter_{option.Id:N}" : $"{option.Kind}FilterPill"
        };
        pill.Classes.Set("tag", isTag);
        var icon = new StrataLineIcon
        {
            Width = 16, Height = 16, StrokeThickness = 1.9, Margin = new Thickness(0, 0, 5, 0),
            Data = option.Kind switch
            {
                ChatFilterKind.NeedsYou => StrataIcons.Bell,
                ChatFilterKind.Working => StrataIcons.Wave,
                ChatFilterKind.Unread => StrataIcons.Mail,
                ChatFilterKind.Read => StrataIcons.CheckCircle,
                _ => StrataIcons.Tag
            }
        };
        if (isTag)
            icon.Foreground = ChatTagBrushConverter.CreateBrush(option.Color);
        else
            icon.Classes.Add(option.Kind switch
            {
                ChatFilterKind.NeedsYou => "filter-needs",
                ChatFilterKind.Working => "filter-working",
                ChatFilterKind.Unread => "filter-unread",
                _ => "filter-read"
            });
        var title = new TextBlock
        {
            Text = option.Name, Classes = { "filter-name" }, FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        };
        if (!isTag)
        {
            title.TextWrapping = TextWrapping.Wrap;
            title.MaxLines = 2;
            title.LineHeight = 15;
        }
        DockPanel.SetDock(pill.Count, Dock.Right);
        pill.Count.Margin = new Thickness(6, 0, 0, 0);
        pill.Content = new DockPanel { Children = { icon, pill.Count, title } };
        pill.Click += (_, _) => Choose(option);
        if (option.Kind == ChatFilterKind.Working)
        {
            var hint = UIText.Lookup("ChatFilter_WorkingHint");
            AutomationProperties.SetHelpText(pill, hint);
            ToolTip.SetTip(pill, hint);
            ToolTip.SetPlacement(pill, PlacementMode.Bottom);
            ToolTip.SetVerticalOffset(pill, 6);
        }
        return pill;
    }

    // ── Choosing ────────────────────────────────────────────────────────────

    private void Choose(ChatFilterOption option, bool dismiss = false)
    {
        if (Filter is not { } filter)
            return;

        // Keep the shelf open for a second filter; Enter and press-slide are quick picks.
        if (dismiss || option.Kind == ChatFilterKind.Project)
            SetOpen(false);
        else if (!string.IsNullOrEmpty(Search.Text))
        {
            Search.Focus();
            Search.Text = "";
        }
        filter.Choose(option);
    }

    private void OnClearAll(object? sender, RoutedEventArgs e)
    {
        SetOpen(false);
        Filter?.ClearAll();
    }

    private void OnAddProject(object? sender, RoutedEventArgs e)
    {
        SetOpen(false);
        Filter?.AddProject();
    }

    private void OnManageProjects(object? sender, RoutedEventArgs e)
    {
        SetOpen(false);
        Filter?.ManageProjects();
    }

    private void OnManageTags(object? sender, RoutedEventArgs e)
    {
        SetOpen(false);
        Filter?.ManageTags();
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        var count = _projects.Count + _tags.Count;
        if (e.Source != Search || e.KeyModifiers != KeyModifiers.None || count == 0)
            return;

        if (e.Key == Key.Enter)
        {
            var query = Search.Text?.Trim();
            // An exact tag takes precedence over a fuzzy match in a project's instructions.
            var preferTag = _tags.Count > 0 && string.Equals(query, _tags[0].Name, StringComparison.CurrentCultureIgnoreCase)
                && !string.Equals(query, _projects.FirstOrDefault()?.Name, StringComparison.CurrentCultureIgnoreCase);
            var index = _cursor >= 0 ? _cursor : preferTag ? _projects.Count : 0;
            Choose(OptionAt(index)!, dismiss: true);
            e.Handled = true;
            return;
        }

        // While editing the query, Left/Right belong to the caret. Up/Down must still
        // reach every match, including the other projects on the same row.
        var isEditing = !string.IsNullOrEmpty(Search.Text);
        var horizontal = Search.FlowDirection == FlowDirection.RightToLeft ? -1 : 1;
        var vertical = isEditing || _cursor >= _projects.Count ? 1 : _columns;
        var delta = e.Key switch
        {
            Key.Down => vertical,
            Key.Up => -vertical,
            Key.Right when !isEditing => horizontal,
            Key.Left when !isEditing => -horizontal,
            _ => 0
        };
        if (delta == 0)
            return;
        _cursor = _cursor < 0 ? 0 : Math.Clamp(_cursor + delta, 0, count - 1);
        if (_cursor < _projects.Count)
            ProjectRows.ScrollIntoView(_cursor / _columns);
        else
            TagPills.Children[_cursor - _projects.Count].BringIntoView();
        Highlight(OptionAt(_cursor));
        e.Handled = true;
    }

    private void Highlight(ChatFilterOption? option)
    {
        foreach (var pill in ProjectRows.GetVisualDescendants().OfType<Button>().Concat(StatePills.Children).Concat(TagPills.Children))
        {
            if (pill.Tag is ChatFilterOption shown)
                pill.Classes.Set("hot", shown.IsSameAs(option));
        }
    }

    // ── One stroke: press the opener, slide onto a choice, let go ───────────

    private void OnOpenerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_pointer is not null || e.GetCurrentPoint(_opener).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;
        e.Handled = true;
        if (IsOpen)
        {
            SetOpen(false);
            return;
        }
        _pointer = e.Pointer;
        _press = e.GetPosition(_opener);
        e.Pointer.Capture(_opener);
        SetOpen(true);
    }

    private void OnOpenerMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _pointer)
            return;
        if (!_isSliding)
        {
            var delta = e.GetPosition(_opener) - _press;
            if (delta.X * delta.X + delta.Y * delta.Y < 36)
                return;
            _isSliding = true;
        }
        var option = OptionUnder(e);
        if (option is null && (IsOver(ProjectScroller) || IsOver(TagScroller) || IsOver(StatePills)))
            return;
        if (Equals(option, _previewed))
            return;
        if (_previewed is null)
            SlideFadeEntrance.StopComposited(this);
        Highlight(option);
        Preview(option);

        bool IsOver(Control control) => control.IsEffectivelyVisible
            && new Rect(control.Bounds.Size).Contains(e.GetPosition(control));
    }

    // The opener has pointer capture. Hit test the shelf itself to respect both scroll clips.
    private ChatFilterOption? OptionUnder(PointerEventArgs e) =>
        (this.InputHitTest(e.GetPosition(this)) as Visual)?.GetSelfAndVisualAncestors().OfType<Button>()
            .Select(static button => button.Tag).OfType<ChatFilterOption>().FirstOrDefault();

    private void OnOpenerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _pointer)
            return;
        e.Handled = true;
        var option = OptionUnder(e);
        var slid = _isSliding;
        ReleasePointer();
        // At high zoom the shelf can cover its opener. A plain click still just opens it.
        if (slid && option is not null)
            Choose(option, dismiss: true);
        else if (slid)
            SetOpen(false);
        else
            FocusSearch();
    }

    private void ReleasePointer()
    {
        var pointer = _pointer;
        _pointer = null;
        _isSliding = false;
        if (pointer?.Captured == _opener)
            pointer.Capture(null);
    }

    private void Preview(ChatFilterOption? option)
    {
        if (Equals(_previewed, option))
            return;
        _previewed = option;
        Previewing?.Invoke(option);
    }
}