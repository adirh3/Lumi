using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>What history passes under behind a chat's floating header. It shows only while there is some.</summary>
public partial class HeaderEdge : Panel
{
    public HeaderEdge() => AvaloniaXamlLoader.Load(this);
}
