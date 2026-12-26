using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>What letting go of the dragged files does, over the chat they are over.</summary>
public partial class DropHint : Panel
{
    public DropHint() => AvaloniaXamlLoader.Load(this);

    protected override Type StyleKeyOverride => typeof(Panel);
}