using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>How full a chat's context window is. It warms once the window fills up.</summary>
public sealed partial class ContextGauge : Panel
{
    public ContextGauge() => AvaloniaXamlLoader.Load(this);
}