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
using StrataTheme.Controls;

namespace Lumi.Views.Controls;

/// <summary>
/// What narrows a list of chats to a project, tags and a state, over an <see cref="IChatFilter"/>: in a card beside the list
/// (<see cref="ChatFilterShelf"/>), or in a phone's sheet. It fits the room it gets. The class "touch" is for a finger, whose
/// keyboard covers what it chooses from, so the search only takes the focus when it is tapped.
/// </summary>
public sealed partial class ChatFilterPanel : Grid
{
    private const int VisibleRows = 4;
    private const double PillGap = 8;

    public static readonly StyledProperty<IChatFilter?> FilterProperty =
        AvaloniaProperty.Register<ChatFilterPanel, IChatFilter?>(nameof(Filter));

    public static readonly StyledProperty<bool> IsLiveProperty =
        AvaloniaProperty.Register<ChatFilterPanel, bool>(nameof(IsLive));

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
    private bool _isCompact;
    private bool _areStatesFitted;
    private double _width;
    private bool _isRefreshQueued;
    private bool _areCountsQueued;

    public ChatFilterPanel()
    {
        AvaloniaXamlLoader.Load(this);
        foreach (var (kind, word) in States)
            StatePills.Children.Add(FilterPill(new(kind, default, UIText.Lookup(word))));

        ProjectRows.ItemTemplate = new FuncDataTemplate<ChatFilterOption[]>((options, _) =>
        {
            var row = new UniformGrid
            {
                Classes = { "filter-projects" }, Columns = _columns, Rows = 1, ColumnSpacing = PillGap,
                Margin = new Thickness(0, 0, 0, PillGap)
            };
            foreach (var option in options ?? [])
                row.Children.Add(PillFor(option));
            return row;
        });
        // TextChanged is posted. A fast Enter must choose from the text already in the box.
        Search.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && _filter is not null)
                Find();
        };
        Search.AddHandler(KeyDownEvent, OnSearchKeyDown, RoutingStrategies.Tunnel);
        GroupsByStatus.IsCheckedChanged += (_, _) =>
        {
            if (_filter is { } filter)
                filter.ChatListGroupByStatus = GroupsByStatus.IsChecked == true;
        };
    }

    private TextBox Search => this.GetControl<TextBox>("ProjectFilterSearchBox");
    private Button ClearAllButton => this.GetControl<Button>("ShelfClearAllButton");
    private ScrollViewer ProjectScroller => this.GetControl<ScrollViewer>("ProjectShelfScroller");
    private ItemsControl ProjectRows => this.GetControl<ItemsControl>("ProjectFilterResults");
    private ScrollViewer FilterScroller => this.GetControl<ScrollViewer>("ShelfFiltersScroller");
    private ScrollViewer TagScroller => this.GetControl<ScrollViewer>("ShelfTagScroller");
    private WrapPanel TagPills => this.GetControl<WrapPanel>("ShelfTagFilters");
    private UniformGrid StatePills => this.GetControl<UniformGrid>("ShelfStatusFilters");
    private ToggleSwitch GroupsByStatus => this.GetControl<ToggleSwitch>("GroupByStatusToggleButton");
    private bool IsTouch => Classes.Contains("touch");

    public IChatFilter? Filter
    {
        get => GetValue(FilterProperty);
        set => SetValue(FilterProperty, value);
    }

    /// <summary>It shows, so it follows what there is to choose. Each time it starts afresh.</summary>
    public bool IsLive
    {
        get => GetValue(IsLiveProperty);
        set => SetValue(IsLiveProperty, value);
    }

    /// <summary>A press slides over it, so nothing moves.</summary>
    internal bool HoldsStill { get; set; }

    /// <summary>That was the last choice: a project, what Enter took, everything cleared, or going to set something up.</summary>
    public event Action? Done;

    public void FocusSearch() => Search.Focus();

    /// <summary>Lets go of the rows, once nobody sees them.</summary>
    internal void Release()
    {
        ProjectRows.ItemsSource = null;
        TagPills.Children.Clear();
        _projects = _tags = [];
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsLiveProperty || change.Property == FilterProperty)
            Follow();
    }

    private void Follow()
    {
        if (_filter is { } last)
        {
            last.ChoicesChanged -= QueueRefresh;
            last.CountsChanged -= QueueCounts;
            _filter = null;
        }
        if (!IsLive || Filter is not { } filter)
            return;

        HoldsStill = false;
        Search.Text = "";
        _cursor = -1;
        FilterScroller.Offset = default;
        GroupsByStatus.IsChecked = filter.ChatListGroupByStatus;
        this.GetControl<Button>("ProjectSwitcherNewButton").IsVisible = filter.CanManage;
        this.GetControl<Button>("ProjectSwitcherManageButton").IsVisible = filter.CanManage;
        this.GetControl<Button>("ShelfManageTagsButton").IsVisible = filter.CanManage;
        this.GetControl<StackPanel>("ShelfStatusSection").IsVisible = filter.CanFilterByStatus;
        _filter = filter;
        filter.ChoicesChanged += QueueRefresh;
        filter.CountsChanged += QueueCounts;
        Refresh(isNew: true);
        _areStatesFitted = false;
        InvalidateMeasure();
    }

    // ── The room it has ─────────────────────────────────────────────────────

    protected override Size MeasureOverride(Size room)
    {
        if (_filter is not null)
            Fit(room);
        return base.MeasureOverride(room);
    }

    private void Fit(Size room)
    {
        // One row of projects stays below the search and headings, even at a high zoom or over a phone's keyboard.
        const double insets = 12;
        var row = SizeOf("Size.FilterProject");
        FilterScroller.MaxHeight = Math.Max(row,
            room.Height - SizeOf("Size.FilterSearch") - SizeOf("Size.FilterHeading") - insets - row - PillGap);

        if (room.Width != _width)
        {
            _width = room.Width;
            _isCompact = _width < 376;
            Classes.Set("compact", _isCompact);
            ToolTip.SetTip(this.GetControl<Button>("ProjectSwitcherNewButton"), _isCompact ? UIText.Lookup("Projects_New") : null);
            _columns = _width >= 456 ? 3 : 2;
            _areStatesFitted = false;
            Refresh();
        }

        // Fit the translated labels and counts once, so a live update never moves a target.
        if (_areStatesFitted)
            return;
        _areStatesFitted = true;
        StatePills.Columns = 4;
        StatePills.Measure(Size.Infinity);
        if (StatePills.DesiredSize.Width + 28 > _width)
            StatePills.Columns = 2;
    }

    private double SizeOf(string size) => this.TryFindResource(size, out var value) && value is double number ? number : 0;

    // ── What it shows ───────────────────────────────────────────────────────

    private void QueueRefresh()
    {
        if (_isRefreshQueued)
            return;
        _isRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _isRefreshQueued = false;
            if (!HoldsStill)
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
            ShowCounts();
            foreach (var pill in ProjectRows.GetVisualDescendants().OfType<ProjectPill>())
                ShowProjectCount(pill);
        }, DispatcherPriority.Loaded);
    }

    private void Refresh(bool isNew = false)
    {
        if (_filter is not { } filter)
            return;
        filter.LoadProjects(_columns * VisibleRows);
        var hint = UIText.Lookup(filter.HasTags ? "ChatFilter_Search" : "ProjectSwitcher_SearchPlaceholder");
        Search.PlaceholderText = _isCompact ? UIText.Lookup("Sidebar_Search_Short") : hint;
        AutomationProperties.SetName(Search, hint);
        Find(preservePosition: !isNew);
    }

    private void Find(bool preservePosition = false)
    {
        if (_filter is not { } filter)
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
        this.GetControl<Button>("ShelfClearSearchButton").IsVisible = IsTouch && !string.IsNullOrEmpty(query);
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
        if (_filter is not { } filter)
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
        public TextBlock Count { get; } = new() { Classes = { "shelf-unread" } };
    }

    private ProjectPill PillFor(ChatFilterOption option)
    {
        var filter = _filter;
        var isChosen = filter?.IsChosen(option) == true;
        var folder = new PathIcon
        {
            Data = Glyph("Icon.Folder"), Classes = { "filter-folder" },
            Foreground = new SolidColorBrush(ChatMark.HueFor(option.Id))
        };
        var label = new TextBlock { Text = option.Name, Classes = { "filter-name" } };
        var pill = new ProjectPill(option) { Classes = { "project-switcher-row" }, Tag = option };
        var edge = new Panel { MinWidth = 22, Height = 20, Children = { pill.Count } };
        DockPanel.SetDock(edge, Dock.Right);
        pill.Content = new DockPanel { Children = { folder, edge, label } };
        pill.Classes.Set("selected", isChosen);
        pill.Classes.Set("hot", option.IsSameAs(OptionAt(_cursor)));
        AutomationProperties.SetName(pill, option.Name);
        if (filter is { CanManage: true })
        {
            pill.Classes.Add("editable");
            var edit = new Button
            {
                Name = isChosen ? "ProjectEditButton" : null, Classes = { "subtle", "project-switcher-row-edit" },
                Content = new PathIcon { Data = Glyph("Icon.Gear"), Width = 12, Height = 12 }
            };
            AutomationProperties.SetName(edit, UIText.Lookup("ProjectSwitcher_EditTooltip"));
            edit.Click += (_, e) =>
            {
                e.Handled = true;
                Done?.Invoke();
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
        if (_filter is not { } filter)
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
            Classes = { "filter-icon" },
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
        var title = new TextBlock { Text = option.Name, Classes = { "filter-name" } };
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

    /// <param name="isLast">Enter and a press that slides are quick picks. Otherwise a second filter can follow.</param>
    internal void Choose(ChatFilterOption option, bool isLast = false)
    {
        if (_filter is not { } filter)
            return;

        if (isLast || option.Kind == ChatFilterKind.Project)
            Done?.Invoke();
        else if (!string.IsNullOrEmpty(Search.Text))
        {
            if (!IsTouch)
                Search.Focus();
            Search.Text = "";
        }
        filter.Choose(option);
    }

    private void OnClearSearch(object? sender, RoutedEventArgs e) => Search.Text = "";

    private void OnClearAll(object? sender, RoutedEventArgs e)
    {
        Done?.Invoke();
        Filter?.ClearAll();
    }

    private void OnAddProject(object? sender, RoutedEventArgs e)
    {
        Done?.Invoke();
        Filter?.AddProject();
    }

    private void OnManageProjects(object? sender, RoutedEventArgs e)
    {
        Done?.Invoke();
        Filter?.ManageProjects();
    }

    private void OnManageTags(object? sender, RoutedEventArgs e)
    {
        Done?.Invoke();
        Filter?.ManageTags();
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source != Search || e.KeyModifiers != KeyModifiers.None)
            return;

        var count = _projects.Count + _tags.Count;
        if (e.Key == Key.Enter && IsTouch && _cursor < 0)
        {
            // Search on a phone's keyboard puts it away, to show what it covers.
            TopLevel.GetTopLevel(this)?.FocusManager?.Focus(null);
            e.Handled = true;
            return;
        }
        if (count == 0)
            return;

        if (e.Key == Key.Enter)
        {
            var query = Search.Text?.Trim();
            // An exact tag takes precedence over a fuzzy match in a project's instructions.
            var preferTag = _tags.Count > 0 && string.Equals(query, _tags[0].Name, StringComparison.CurrentCultureIgnoreCase)
                && !string.Equals(query, _projects.FirstOrDefault()?.Name, StringComparison.CurrentCultureIgnoreCase);
            var index = _cursor >= 0 ? _cursor : preferTag ? _projects.Count : 0;
            Choose(OptionAt(index)!, isLast: true);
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

    // ── A press that slides over it (ChatFilterShelf) ───────────────────────

    internal void Highlight(ChatFilterOption? option)
    {
        foreach (var pill in ProjectRows.GetVisualDescendants().OfType<Button>().Concat(StatePills.Children).Concat(TagPills.Children))
        {
            if (pill.Tag is ChatFilterOption shown)
                pill.Classes.Set("hot", shown.IsSameAs(option));
        }
    }

    /// <summary>The choice under a pointer something else captured. Hit testing here respects both scroll clips.</summary>
    internal ChatFilterOption? OptionUnder(PointerEventArgs e) =>
        (this.InputHitTest(e.GetPosition(this)) as Visual)?.GetSelfAndVisualAncestors().OfType<Button>()
            .Select(static button => button.Tag).OfType<ChatFilterOption>().FirstOrDefault();

    /// <summary>It is over the choices, perhaps in the gap between two.</summary>
    internal bool IsOverChoices(PointerEventArgs e) => new Control[] { ProjectScroller, TagScroller, StatePills }
        .Any(list => list.IsEffectivelyVisible && new Rect(list.Bounds.Size).Contains(e.GetPosition(list)));
}