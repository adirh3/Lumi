using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>When a model picked while Lumi works takes over, and the way to have it now.</summary>
public partial class ModelSwitchBar : Border
{
    public ModelSwitchBar() => AvaloniaXamlLoader.Load(this);

    protected override Type StyleKeyOverride => typeof(Border);
}