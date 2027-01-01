using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml;
using StrataTheme.Controls;

namespace Lumi.Views.Controls;

/// <summary>
/// Where a new chat will work, as a split chip beside its project: its checkout, then what changed there. Once the chat
/// starts, its header has it instead.
/// </summary>
public partial class CheckoutChip : ComposerChip
{
    private readonly Button _checkout;

    public CheckoutChip()
    {
        AvaloniaXamlLoader.Load(this);
        _checkout = this.FindControl<Button>("ComposerGitButton")!;
    }

    protected override Type StyleKeyOverride => typeof(ComposerChip);

    /// <summary>The choices its first half opens, which each app has its own of.</summary>
    public FlyoutBase? Menu
    {
        get => _checkout.Flyout;
        set => _checkout.Flyout = value;
    }
}