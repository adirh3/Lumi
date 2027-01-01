using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using Lumi.Mobile.Appearance;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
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
        var shell = this.GetControl<MobileShellView>("HubShell");
        shell.GetControl<Mobile.Views.FilePreviewView>("FilePreviewPane").DesktopPreviewFactory = CreateFilePreview;
        shell.DesktopBrowserChromeFactory = static browser => new BrowserView(browser);
        TakeFiles();
        TakeCards();
        ApplyAccent();
        // Another window can change it while this one shows the other computer.
        ResourcesChanged += (_, _) => ApplyAccent();
    }

    /// <inheritdoc cref="MobileShellView.WaitForChatsAsync"/>
    public Task WaitForChatsAsync(TimeSpan limit) =>
        this.GetControl<MobileShellView>("HubShell").WaitForChatsAsync(limit);

    /// <inheritdoc cref="MobileShellView.TakeShortcut"/>
    public void TakeShortcut(KeyEventArgs e) => this.GetControl<MobileShellView>("HubShell").TakeShortcut(e);

    /// <summary>Has the next keys go to the chat's composer, where one shows.</summary>
    public void FocusComposer() =>
        this.GetVisualDescendants().OfType<StrataChatComposer>().FirstOrDefault(static composer => composer.IsEffectivelyVisible)
            ?.FocusInput();

    private void ApplyAccent()
    {
        if (Application.Current is { } app)
            MobileAccentPalettes.Apply(Resources, AccentPalettes.AppliedId(app.Resources), shellOnly: true);
    }
}
