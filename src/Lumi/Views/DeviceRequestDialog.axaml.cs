using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using StrataTheme.Controls;

namespace Lumi.Views;

public partial class DeviceRequestDialog : UserControl
{
    public DeviceRequestDialog() => AvaloniaXamlLoader.Load(this);

    private void OnDialogPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != StrataDialog.IsDialogOpenProperty || sender is not StrataDialog { IsDialogOpen: true } dialog)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsDialogOpen)
                this.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == "DeviceRejectButton")?.Focus();
        }, DispatcherPriority.Loaded);
    }
}
