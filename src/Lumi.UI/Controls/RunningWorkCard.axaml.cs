using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>Everything still running in a chat once Lumi is ready, live, with the way to stop it.</summary>
public sealed partial class RunningWorkCard : StackPanel
{
    public RunningWorkCard() => AvaloniaXamlLoader.Load(this);
}