using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>What an agent's own page says before its work: why it failed, and the task it was given.</summary>
public partial class AgentRunBrief : StackPanel
{
    public AgentRunBrief() => AvaloniaXamlLoader.Load(this);
}
