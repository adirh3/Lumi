using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>The title pill's second half: quiet until the window fills up, then it warms and gives its percentage.</summary>
public sealed partial class ContextRing : StackPanel
{
    public ContextRing() => AvaloniaXamlLoader.Load(this);
}