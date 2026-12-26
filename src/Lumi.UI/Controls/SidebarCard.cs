using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using StrataTheme.Animation;

namespace Lumi.Views.Controls;

/// <summary>
/// A card that opens beside the chat list, such as the inbox: next to what was pressed and over the chat, so nothing under
/// the pointer moves. It says when the user turned to something else; whoever holds it opens and closes it.
/// </summary>
public class SidebarCard : Border
{
    private static readonly TimeSpan OpenDuration = TimeSpan.FromMilliseconds(180);
    private TopLevel? _window;

    public SidebarCard()
    {
        IsVisible = false;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias);
    }

    protected override Type StyleKeyOverride => typeof(Border);

    /// <summary>What opens the card, and closes it when pressed again. Turning to it leaves the card open.</summary>
    public Control? Trigger { get; set; }

    /// <summary>Takes the focus back when Escape closes the card.</summary>
    protected virtual Control? ReturnsFocusTo => Trigger;

    /// <summary>A press or the focus went elsewhere, or another window came forward.</summary>
    public event Action? Dismissed;

    /// <summary>Puts the card in <paramref name="area"/>, the panel it lies over: beside the list where there is room, else over it.</summary>
    /// <param name="chrome">How much of the area's top the window's title bar takes.</param>
    public void Place(Control area, double listWidth, double chrome, Control trigger, double maxWidth)
    {
        var bounds = area.Bounds;
        var beside = bounds.Width - listWidth >= 280;
        var top = chrome + 2;
        var anchor = trigger.TranslatePoint(default, area)?.Y ?? top;
        // Align with the trigger when there's room for the card, otherwise slide up under the title bar.
        top = beside ? Math.Clamp(anchor - 2, top, Math.Max(top, bounds.Height - 490)) : chrome + 40;
        Margin = new Thickness(beside ? listWidth + 11 : 12, top, 0, 0);
        Width = Math.Clamp(bounds.Width - (beside ? listWidth + 26 : 24), 0, maxWidth);
        MaxHeight = Math.Max(0, bounds.Height - top - 10);
    }

    public void Open(bool animate)
    {
        IsVisible = true;
        Watch(TopLevel.GetTopLevel(this));
        if (animate)
            SlideFadeEntrance.PlayComposited(this, offsetY: 0, duration: OpenDuration, fromScale: 0.96, scaleOrigin: new Point(0, 0));
    }

    public void Close()
    {
        Watch(null);
        IsVisible = false;
        SlideFadeEntrance.StopComposited(this);
    }

    /// <summary>Escape puts the card away, and the focus back on what opened it.</summary>
    public bool TryDismiss(KeyEventArgs e)
    {
        if (!IsVisible || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None)
            return false;
        if (IsWithin(e.Source))
            ReturnsFocusTo?.Focus(NavigationMethod.Tab);
        Dismissed?.Invoke();
        return e.Handled = true;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (IsVisible)
            Dismissed?.Invoke();
        Watch(null);
    }

    private void Watch(TopLevel? window)
    {
        if (_window == window)
            return;
        if (_window is { } old)
        {
            old.RemoveHandler(PointerPressedEvent, OnTurnedTo);
            old.RemoveHandler(GotFocusEvent, OnTurnedTo);
            if (old is Window from)
                from.Deactivated -= OnDeactivated;
        }
        _window = window;
        if (window is null)
            return;
        window.AddHandler(PointerPressedEvent, OnTurnedTo, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.AddHandler(GotFocusEvent, OnTurnedTo, RoutingStrategies.Bubble, handledEventsToo: true);
        if (window is Window to)
            to.Deactivated += OnDeactivated;
    }

    private void OnDeactivated(object? sender, EventArgs e) => Dismissed?.Invoke();

    private void OnTurnedTo(object? sender, RoutedEventArgs e)
    {
        if (!IsWithin(e.Source))
            Dismissed?.Invoke();
    }

    private bool IsWithin(object? source) => source is Visual visual
        && (this == visual || this.IsVisualAncestorOf(visual)
            || Trigger is { } trigger && (trigger == visual || trigger.IsVisualAncestorOf(visual)));
}