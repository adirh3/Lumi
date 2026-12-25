using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>The bubble of the user's being edited in My Lumi. Sending puts the new words in it.</summary>
public partial class CompanionEditCard : Border
{
    public CompanionEditCard() => AvaloniaXamlLoader.Load(this);

    protected override Type StyleKeyOverride => typeof(Border);
}