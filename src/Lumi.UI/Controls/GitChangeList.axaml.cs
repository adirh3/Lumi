using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Lumi.ViewModels;

namespace Lumi.Views.Controls;

/// <summary>
/// A grouped, filterable index of the working-tree changes (the project's repository plus every submodule that has
/// changes). Selecting a row raises the view model's <see cref="GitChangesViewModel.FileActivated"/> callback; the host
/// shows the diff and can restore this list, scroll offset included, on the way back.
/// </summary>
public partial class GitChangeList : UserControl
{
    /// <summary>The summary and the filter scroll away with the rows, where the page is short of height.</summary>
    public static readonly StyledProperty<bool> SummaryScrollsProperty =
        AvaloniaProperty.Register<GitChangeList, bool>(nameof(SummaryScrolls));

    private ScrollViewer? _scroller;
    private ItemsControl? _list;

    public GitChangeList()
    {
        InitializeComponent();
        _scroller = this.FindControl<ScrollViewer>("GitChangesScroller");
        _list = this.FindControl<ItemsControl>("GitChangesList");
    }

    public bool SummaryScrolls
    {
        get => GetValue(SummaryScrollsProperty);
        set => SetValue(SummaryScrollsProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SummaryScrollsProperty)
            PlaceSummary();
    }

    private void PlaceSummary()
    {
        Panel Part(string name) => this.FindControl<Panel>(name)!;
        Control[] top = [this.FindControl<Border>("GitChangesSummary")!, Part("GitChangesTools")];
        var noMatches = Part("GitChangesNoMatches");
        foreach (var part in top.Append(noMatches))
            ((Panel)part.Parent!).Children.Remove(part);

        Part(SummaryScrolls ? "GitChangesFlow" : "GitChangesRoot").Children.InsertRange(0, top);
        Part(SummaryScrolls ? "GitChangesFlow" : "GitChangesBody").Children.Add(noMatches);
    }

    /// <summary>Vertical scroll offset, so drilling into a file and coming back keeps the position.</summary>
    public double ScrollOffset
    {
        get => _scroller?.Offset.Y ?? 0;
        set
        {
            if (_scroller is not null)
                _scroller.Offset = _scroller.Offset.WithY(value);
        }
    }

    /// <summary>
    /// Scrolls just enough to show the selected file — after stepping through diffs with previous/next,
    /// the file the reader ended on may be far from where they left the list.
    /// </summary>
    public void RevealSelected()
    {
        if (_list is null || DataContext is not GitChangesViewModel changes)
            return;

        for (var i = 0; i < changes.Rows.Count; i++)
        {
            if (changes.Rows[i] is GitFileChangeViewModel { IsSelected: true })
            {
                _list.ScrollIntoView(i);
                return;
            }
        }
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
