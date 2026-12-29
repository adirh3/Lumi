using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.ViewModels;
using Lumi.UI;
using Lumi.ViewModels;
using Lumi.Views.Controls;
using StrataTheme.Animation;

namespace Lumi.Mobile.Views;

/// <summary>The chat's Git changes in the pane a file opens in.</summary>
public partial class GitChangesView : UserControl
{
    private const double SplitWidth = 720;
    private const double SplitListWidth = 320;

    /// <summary>
    /// A phone or a tablet puts the list and a diff side by side where they fit, and lets the list's summary scroll away. A
    /// desktop's window shows them as its own Workspace does: one at a time, under a summary that stays.
    /// </summary>
    public static readonly StyledProperty<bool> CanSplitProperty =
        AvaloniaProperty.Register<GitChangesView, bool>(nameof(CanSplit), defaultValue: true);

    private GitReviewViewModel? _review;
    private GitFileChangeViewModel? _shownFile;
    private bool _initialized;

    public GitChangesView()
    {
        SizeChanged += (_, _) => Arrange();
        AddHandler(KeyDownEvent, OnPageKeyDown, RoutingStrategies.Tunnel);
    }

    public bool CanSplit
    {
        get => GetValue(CanSplitProperty);
        set => SetValue(CanSplitProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CanSplitProperty)
            Arrange();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_review is not null)
            _review.PropertyChanged -= OnReviewChanged;
        _review = DataContext as GitReviewViewModel;
        _shownFile = _review?.File;
        if (_review is null)
            return;

        _review.PropertyChanged += OnReviewChanged;
        if (!_initialized)
        {
            _initialized = true;
            AvaloniaXamlLoader.Load(this);
        }
        Arrange();
    }

    private void OnReviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(GitReviewViewModel.File) || _review is not { } review)
            return;

        var (left, file) = (_shownFile, review.File);
        _shownFile = file;
        if (review.IsWide || left is null && file is null)
            return;

        if (file is null)
        {
            // Back where the reader was, or at the file they ended on.
            PlayPage("GitListPane", back: true);
            Dispatcher.UIThread.Post(() => List?.RevealSelected(), DispatcherPriority.Loaded);
        }
        else
            PlayPage("GitDetailPane", back: left is not null && review.Changes is { } changes
                && changes.PositionOf(file).Position < changes.PositionOf(left).Position);
    }

    private GitChangeList? List =>
        this.FindControl<ContentControl>("GitListPane")?.GetVisualDescendants().OfType<GitChangeList>().FirstOrDefault();

    /// <summary>As the desktop's pages follow one another, on the render thread: a phone is busy with the diff meanwhile.</summary>
    private void PlayPage(string name, bool back)
    {
        if (!UIMotion.GetIsOff(this) && this.FindControl<Control>(name) is { } page)
            SlideFadeEntrance.PlayCompositedFrom(page, offsetY: 0, WorkspaceMotion.PageDuration,
                offsetX: back ? -WorkspaceMotion.PageOffset : WorkspaceMotion.PageOffset);
    }

    private void Arrange()
    {
        if (!_initialized || _review is not { } review)
            return;

        var wide = CanSplit && Bounds.Width >= SplitWidth;
        review.IsWide = wide;
        var panes = this.FindControl<Grid>("GitPanes")!;
        panes.ColumnDefinitions[0].Width = wide ? new GridLength(SplitListWidth) : GridLength.Star;
        panes.ColumnDefinitions[1].Width = wide ? GridLength.Star : new GridLength(0);
        Grid.SetColumn(this.FindControl<Panel>("GitDetailPane")!, wide ? 1 : 0);
    }

    // Alt+Up and Alt+Down step through the files, as in the desktop's Workspace, before the diff takes them as arrows.
    private void OnPageKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Up or Key.Down) || _review is not { } review)
            return;

        var step = e.Key == Key.Up ? review.PreviousFileCommand : review.NextFileCommand;
        if (!step.CanExecute(null))
            return;
        step.Execute(null);
        e.Handled = true;
    }
}