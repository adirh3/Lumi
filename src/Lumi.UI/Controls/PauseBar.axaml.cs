using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>A chat that is held, or whose reply broke off, and the way on.</summary>
public partial class PauseBar : Border
{
    public PauseBar() => AvaloniaXamlLoader.Load(this);

    protected override Type StyleKeyOverride => typeof(Border);
}