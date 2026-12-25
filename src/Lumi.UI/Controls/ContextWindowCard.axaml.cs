using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>A chat's context window: how full it is and of what, what the chat used, and the way to make room.</summary>
public sealed partial class ContextWindowCard : StackPanel
{
    public ContextWindowCard() => AvaloniaXamlLoader.Load(this);
}