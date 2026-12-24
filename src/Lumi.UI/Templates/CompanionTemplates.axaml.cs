using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml;

namespace Lumi.UI;

/// <summary>What My Lumi's chat shows: its bubbles, the chats it started, and what woke it.</summary>
public sealed partial class CompanionTemplates : DataTemplates
{
    public CompanionTemplates() => AvaloniaXamlLoader.Load(this);
}
