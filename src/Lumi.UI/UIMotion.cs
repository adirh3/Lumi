using Avalonia;
using Avalonia.Controls;
using StrataTheme.Animation;

namespace Lumi.UI;

/// <summary>Whether motion is off for everything inside a control. Each app sets it on its chat.</summary>
public sealed class UIMotion : AvaloniaObject
{
    public static readonly AttachedProperty<bool> IsOffProperty =
        AvaloniaProperty.RegisterAttached<UIMotion, Control, bool>("IsOff", inherits: true);

    public static bool GetIsOff(Control control) => control.GetValue(IsOffProperty);

    public static void SetIsOff(Control control, bool value) => control.SetValue(IsOffProperty, value);

    /// <summary>A piece that appears mid-chat rises into place rather than pops.</summary>
    /// <param name="isComposited">It moves on the render thread, for one that can appear while a chat opens.</param>
    public static void RiseIn(Control piece, bool isComposited = false) => piece.PropertyChanged += (_, e) =>
    {
        if (e.Property != Visual.IsVisibleProperty || !piece.IsVisible || GetIsOff(piece))
            return;
        if (isComposited)
            SlideFadeEntrance.PlayComposited(piece, offsetY: 6);
        else
            SlideFadeEntrance.Play(piece, offsetY: 6);
    };
}