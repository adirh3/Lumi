using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Lumi.UI;

namespace Lumi.Views.Controls;

/// <summary>Voice typing's cards, inside the composer. They rise as they take over from one another.</summary>
public partial class VoiceCards : StackPanel
{
    public VoiceCards()
    {
        AvaloniaXamlLoader.Load(this);
        foreach (var card in Children)
            UIMotion.RiseIn(card);
    }

    protected override Type StyleKeyOverride => typeof(StackPanel);
}
