using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>A chat on its header's pill: its mark, its title, and its project in the room the title leaves.</summary>
public sealed partial class ChatTitleLabel : Grid
{
    public ChatTitleLabel() => AvaloniaXamlLoader.Load(this);
}