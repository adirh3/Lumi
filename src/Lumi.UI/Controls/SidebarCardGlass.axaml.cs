using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>The glass a <see cref="SidebarCard"/> is made of, under what it holds.</summary>
public sealed partial class SidebarCardGlass : Panel
{
    public SidebarCardGlass() => AvaloniaXamlLoader.Load(this);
}