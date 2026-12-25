using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>What still runs, summed up on a pill: the faces of the agents at work, a terminal for commands, and how many.</summary>
public sealed partial class RunningWorkLabel : StackPanel
{
    public RunningWorkLabel() => AvaloniaXamlLoader.Load(this);
}