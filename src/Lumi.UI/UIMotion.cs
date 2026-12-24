using Avalonia;
using Avalonia.Controls;

namespace Lumi.UI;

/// <summary>Whether motion is off for everything inside a control. Each app sets it on its chat.</summary>
public sealed class UIMotion : AvaloniaObject
{
    public static readonly AttachedProperty<bool> IsOffProperty =
        AvaloniaProperty.RegisterAttached<UIMotion, Control, bool>("IsOff", inherits: true);

    public static bool GetIsOff(Control control) => control.GetValue(IsOffProperty);

    public static void SetIsOff(Control control, bool value) => control.SetValue(IsOffProperty, value);
}