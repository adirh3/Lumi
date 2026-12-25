using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Lumi.UI;
using StrataTheme.Animation;

namespace Lumi.Views.Controls;

/// <summary>
/// What a new chat offers over its composer: the greeting, the tabs with their starters, and the chats that wait on the
/// user. It centers in the space above the composer, fits itself to short windows, and composes itself in.
/// </summary>
public partial class LaunchpadWelcome : Panel
{
    public static readonly StyledProperty<ILaunchpad?> LaunchpadProperty =
        AvaloniaProperty.Register<LaunchpadWelcome, ILaunchpad?>(nameof(Launchpad));

    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<LaunchpadWelcome, bool>(nameof(IsActive));

    public static readonly StyledProperty<Control?> ComposerProperty =
        AvaloniaProperty.Register<LaunchpadWelcome, Control?>(nameof(Composer));

    public static readonly StyledProperty<Control?> ExtraProperty =
        AvaloniaProperty.Register<LaunchpadWelcome, Control?>(nameof(Extra));

    /// <summary>
    /// Below this much room for the whole welcome it goes compact: no mark, and four starters. It is read from its own
    /// size, which the compact layout doesn't change, so it can't flip back and forth.
    /// </summary>
    private const double CompactHeight = 680;

    /// <summary>Fades the lower edge while more lies below, so the cut reads as scrollable.</summary>
    private static readonly IImmutableBrush OverflowMask = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Colors.Black, 0),
            new GradientStop(Colors.Black, 0.9),
            new GradientStop(Colors.Transparent, 1),
        },
    }.ToImmutable();

    private readonly ScrollViewer _scroller;
    private readonly StackPanel _content;
    private readonly Control _hero;
    private readonly Control _ideas;
    private readonly ItemsControl _starters;
    private readonly TextBlock _reason;
    private readonly Control _needsYou;
    private ILaunchpad? _followed;
    private bool _isAttached;

    public LaunchpadWelcome()
    {
        AvaloniaXamlLoader.Load(this);
        _scroller = this.FindControl<ScrollViewer>("WelcomeScroller")!;
        _content = this.FindControl<StackPanel>("WelcomeGreeting")!;
        _hero = this.FindControl<Control>("LaunchpadHero")!;
        _ideas = this.FindControl<Control>("LaunchpadIdeas")!;
        _starters = this.FindControl<ItemsControl>("WelcomeSuggestions")!;
        _reason = this.FindControl<TextBlock>("LaunchpadIdeaReason")!;
        _needsYou = this.FindControl<Control>("LaunchpadNeedsYouCard")!;
        _scroller.SizeChanged += (_, _) => UpdateOverflowFade();
        _scroller.ScrollChanged += (_, _) => UpdateOverflowFade();
        SizeChanged += (_, e) => UpdateFit(e.NewSize.Height);
    }

    protected override Type StyleKeyOverride => typeof(Panel);

    public ILaunchpad? Launchpad
    {
        get => GetValue(LaunchpadProperty);
        set => SetValue(LaunchpadProperty, value);
    }

    /// <summary>A new chat is what shows. Otherwise it fades, and follows nothing.</summary>
    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    /// <summary>What stands on the composer's place, which it keeps clear of.</summary>
    public Control? Composer
    {
        get => GetValue(ComposerProperty);
        set => SetValue(ComposerProperty, value);
    }

    /// <summary>What an app adds under the starters.</summary>
    public Control? Extra
    {
        get => GetValue(ExtraProperty);
        set => SetValue(ExtraProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LaunchpadProperty || change.Property == IsActiveProperty)
        {
            Classes.Set("active", IsActive);
            Follow();
        }
        else if (change.Property == ComposerProperty)
        {
            if (change.GetOldValue<Control?>() is { } old)
                old.SizeChanged -= OnComposerSizeChanged;
            if (Composer is { } composer)
                composer.SizeChanged += OnComposerSizeChanged;
            KeepClearOfComposer();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        Follow();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        Follow();
    }

    private void Follow()
    {
        var launchpad = IsActive && _isAttached ? Launchpad : null;
        if (ReferenceEquals(launchpad, _followed))
            return;

        if (_followed is not null)
        {
            _followed.PropertyChanged -= OnLaunchpadChanged;
            LaunchpadPopup.Close(_needsYou);
        }

        _followed = launchpad;
        if (launchpad is null)
            return;

        launchpad.PropertyChanged += OnLaunchpadChanged;
        KeepClearOfComposer();
        UpdateFit(Bounds.Height);
        Dispatcher.UIThread.Post(ComposeIn, DispatcherPriority.Loaded);
    }

    /// <summary>The greeting, then what to start, rise in turn.</summary>
    private void ComposeIn()
    {
        if (_followed is null || UIMotion.GetIsOff(this))
            return;

        SlideFadeEntrance.Play(_hero, offsetY: 10, duration: TimeSpan.FromMilliseconds(340));
        SlideFadeEntrance.Play(_ideas, offsetY: 10, duration: TimeSpan.FromMilliseconds(340), delay: TimeSpan.FromMilliseconds(80));
    }

    /// <summary>
    /// Another tab's starters rise in one after another, so switching tabs reads as the capsules changing rather than a
    /// blink.
    /// </summary>
    private void OnLaunchpadChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ILaunchpad.SelectedCategory) || UIMotion.GetIsOff(this))
            return;

        _reason.Classes.Set("shown", false);
        // The capsules are made at the next layout pass; stagger them once they are.
        Dispatcher.UIThread.Post(() =>
        {
            var delay = 0;
            foreach (var capsule in _starters.GetRealizedContainers())
            {
                SlideFadeEntrance.Play(capsule, offsetY: 6, duration: TimeSpan.FromMilliseconds(240),
                    delay: TimeSpan.FromMilliseconds(delay));
                delay += 24;
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Says why a For you starter is offered while the pointer rests on it, on one line under the starters: the capsules
    /// themselves carry no tooltips, since they change with the tab under the pointer.
    /// </summary>
    private void OnIdeaPointerEntered(object? sender, PointerEventArgs e)
    {
        var starter = (sender as Control)?.DataContext as ILaunchpadStarter;
        if (starter is { HasReason: true })
            _reason.Text = starter.Reason;
        _reason.Classes.Set("shown", starter is { HasReason: true });
    }

    private void OnIdeaPointerExited(object? sender, PointerEventArgs e) => _reason.Classes.Set("shown", false);

    /// <summary>The card goes once its click is done: closing takes away what the click still runs.</summary>
    private void OnNeedsYouChatClick(object? sender, RoutedEventArgs e)
        => Dispatcher.UIThread.Post(() => LaunchpadPopup.Close(_needsYou), DispatcherPriority.Input);

    private void OnComposerSizeChanged(object? sender, SizeChangedEventArgs e) => KeepClearOfComposer();

    /// <summary>It stays in the space above the composer and the setups on it, whatever their height.</summary>
    private void KeepClearOfComposer()
    {
        // An open chat never sees it, so its composer growing must not lay it out again.
        if (_followed is not null && Composer is { } composer)
            _scroller.Margin = new Thickness(0, 0, 0, Math.Max(composer.Bounds.Height + composer.Margin.Bottom + 12, 120));
    }

    private void UpdateFit(double height)
    {
        if (_followed is null)
            return;

        _content.Classes.Set("compact", height < CompactHeight);
        _ideas.Classes.Set("compact", height < CompactHeight);
        UpdateOverflowFade();
    }

    private void UpdateOverflowFade()
    {
        var moreBelow = _scroller.Extent.Height - _scroller.Viewport.Height - _scroller.Offset.Y > 1;
        _scroller.OpacityMask = moreBelow ? OverflowMask : null;
    }
}

internal static class LaunchpadPopup
{
    /// <summary>
    /// Closes the popup a card is in, as Escape does, so it fades out as it looked. A flyout's Hide takes the card out of
    /// the window at once, and its exit would play without its styles.
    /// </summary>
    internal static void Close(Control card)
    {
        if (card.FindLogicalAncestorOfType<Popup>() is { IsOpen: true } popup)
            popup.IsOpen = false;
    }
}
