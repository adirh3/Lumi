using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml;

namespace Lumi.ChatUI;

/// <summary>The rows inside a work card, which the desktop's sub-agent run page lists too.</summary>
public sealed partial class WorkRowTemplates : DataTemplates
{
    public WorkRowTemplates() => AvaloniaXamlLoader.Load(this);
}