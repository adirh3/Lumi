using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Lumi.Mobile.ViewModels;
using Lumi.UI;

namespace Lumi.Mobile.Views;

/// <summary>The chat's plan, what one agent did, or a skill's instructions, in the pane a file opens in.</summary>
public partial class ChatPageView : UserControl
{
    private ChatPageViewModel? _page;
    private string? _runId;

    public ChatPageView() => AvaloniaXamlLoader.Load(this);

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_page is not null)
            _page.PropertyChanged -= OnPageChanged;
        _page = DataContext as ChatPageViewModel;
        _runId = _page?.Run?.Id;
        if (_page is not null)
            _page.PropertyChanged += OnPageChanged;
    }

    /// <summary>Another agent's run starts at its top and fades in, as on the desktop. The same one drawn anew stays where it is.</summary>
    private void OnPageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ChatPageViewModel.Run) || _page?.Run is not { } run || run.Id == _runId)
            return;

        _runId = run.Id;
        var scroller = this.FindControl<ScrollViewer>("ChatPageScroller")!;
        scroller.ScrollToHome();
        _ = WorkspaceMotion.FadeInAsync(scroller);
    }
}
