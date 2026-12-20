using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;

namespace Lumi.Views.Controls;

/// <summary>What waits for the user, over an <see cref="Lumi.UI.IChatInbox"/>. The bell that opens it stays in its keyboard order.</summary>
public sealed partial class InboxPanel : Grid
{
    public InboxPanel()
    {
        AvaloniaXamlLoader.Load(this);
        Actions.AddHandler(Button.ClickEvent, ReturnFocusToBell);
        this.GetControl<Button>("UnreadOverflowButton").AddHandler(Button.ClickEvent, ReturnFocusToBell);
    }

    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<InboxPanel, string?>(nameof(Title));

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>What opens the card: Tab goes from it to the first row, and Shift+Tab back.</summary>
    public Control? Bell { get; set; }

    private UniformGrid Actions => this.GetControl<UniformGrid>("NotificationChatActions");

    public void ScrollToTop() => this.GetControl<ScrollViewer>("NotificationScroller").Offset = default;

    private void ReturnFocusToBell(object? sender, RoutedEventArgs e)
    {
        // The command can hide its own button. Keep Tab in the inbox without focusing the opposite action.
        if (e.Source is Button button && button.Classes.Contains(":focus-visible"))
            Bell?.Focus(NavigationMethod.Tab);
    }

    /// <summary>The card is next to the bell on screen, but elsewhere in the tab order.</summary>
    public bool TryMoveFocus(KeyEventArgs e)
    {
        if (e.Key != Key.Tab || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift) || Bell is not { } bell
            || (this.GetControl<ItemsControl>("NotificationList").GetVisualDescendants().OfType<Button>().FirstOrDefault()
                ?? Actions.Children.OfType<Button>()
                    .FirstOrDefault(button => button.IsEffectivelyVisible && button.IsEffectivelyEnabled)) is not { } first)
            return false;

        if (e.KeyModifiers == KeyModifiers.None && e.Source == bell)
            e.Handled = first.Focus(NavigationMethod.Tab);
        else if (e.KeyModifiers == KeyModifiers.Shift && e.Source == first)
            e.Handled = bell.Focus(NavigationMethod.Tab);
        return e.Handled;
    }
}