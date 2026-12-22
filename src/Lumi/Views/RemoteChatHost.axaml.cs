using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Lumi.Mobile.Appearance;
using Lumi.Mobile.ViewModels;
using Lumi.Services.Appearance;
using StrataTheme.Controls;

namespace Lumi.Views;

public partial class RemoteChatHost : UserControl
{
    public RemoteChatHost()
    {
        this.SetValue(StrataInteractiveBlock.PictureLoaderProperty, (block, item, cancellation) =>
            DataContext is MobileShellViewModel session
                ? session.LoadExplorerPictureAsync(block, item, cancellation)
                : Task.FromResult<byte[]?>(null));
        AvaloniaXamlLoader.Load(this);
        ApplyAccent();
        // Another window can change it while this one shows the other computer.
        ResourcesChanged += (_, _) => ApplyAccent();
    }

    private void ApplyAccent()
    {
        if (Application.Current is { } app)
            MobileAccentPalettes.Apply(Resources, AccentPalettes.AppliedId(app.Resources));
    }
}
