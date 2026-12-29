using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>Where a chat works, on its pill: a branch on a tile in the project's hue, its name, and Local or Worktree.</summary>
public sealed partial class CheckoutLabel : Grid
{
    public CheckoutLabel() => AvaloniaXamlLoader.Load(this);
}