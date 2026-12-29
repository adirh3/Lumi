using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>A dot that breathes while something runs.</summary>
public sealed partial class LiveDot : Border
{
    public LiveDot() => AvaloniaXamlLoader.Load(this);
}