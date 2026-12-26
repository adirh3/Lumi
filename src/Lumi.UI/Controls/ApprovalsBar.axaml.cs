using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>What waits for the user's approval, and the ways to it.</summary>
public partial class ApprovalsBar : Border
{
    public ApprovalsBar() => AvaloniaXamlLoader.Load(this);

    protected override Type StyleKeyOverride => typeof(Border);
}
