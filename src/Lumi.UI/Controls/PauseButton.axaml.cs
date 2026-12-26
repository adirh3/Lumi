using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>Holds Lumi's work where it stands, beside the button that ends it.</summary>
public sealed partial class PauseButton : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    public PauseButton() => AvaloniaXamlLoader.Load(this);
}