using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

public sealed partial class SessionCostRow : Border
{
    public SessionCostRow() => AvaloniaXamlLoader.Load(this);
}
