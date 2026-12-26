using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>What changed in a checkout, on its pill: the lines it gained and lost, or how many files when those are unknown.</summary>
public sealed partial class ChangesLabel : Panel
{
    public ChangesLabel() => AvaloniaXamlLoader.Load(this);
}