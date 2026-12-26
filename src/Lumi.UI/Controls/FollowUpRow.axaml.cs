using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Lumi.UI;
using StrataTheme.Animation;
using StrataTheme.Controls;

namespace Lumi.Views.Controls;

/// <summary>What could be said next, over the composer.</summary>
public partial class FollowUpRow : StackPanel
{
    private readonly FitRowPanel _chips;
    private StrataChatComposer? _composer;

    public FollowUpRow()
    {
        AvaloniaXamlLoader.Load(this);
        _chips = this.FindControl<FitRowPanel>("SuggestionChipsRow")!;
        _chips.PropertyChanged += OnChipsChanged;
    }

    protected override Type StyleKeyOverride => typeof(StackPanel);

    /// <summary>The composer a right-clicked suggestion goes into, to be changed before it is sent.</summary>
    public void Serve(StrataChatComposer composer) => _composer = composer;

    private void OnChipRightTapped(object? sender, TappedEventArgs e)
    {
        if (_composer is null || sender is not Button { CommandParameter: string suggestion } || string.IsNullOrWhiteSpace(suggestion))
            return;

        _composer.SetCurrentValue(StrataChatComposer.PromptTextProperty, suggestion);
        _composer.FocusInputAtEnd();
        e.Handled = true;
    }

    // Suggestions are applied one at a time, so the chips rise once the set is complete, still before the next frame.
    private void OnChipsChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty && _chips.IsVisible && !UIMotion.GetIsOff(this))
            Dispatcher.UIThread.Post(RiseIn, DispatcherPriority.Normal);
    }

    // One after another, on the render thread: it still plays while opening a chat keeps the UI thread busy.
    private void RiseIn()
    {
        if (!_chips.IsVisible)
            return;

        var delay = TimeSpan.Zero;
        foreach (var chip in _chips.Children)
        {
            if (!chip.IsVisible)
                continue;
            SlideFadeEntrance.PlayComposited(chip, offsetY: 8, TimeSpan.FromMilliseconds(280), delay);
            delay += TimeSpan.FromMilliseconds(60);
        }
    }
}