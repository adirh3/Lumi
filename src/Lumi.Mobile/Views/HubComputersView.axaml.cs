using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Lumi.Mobile.ViewModels;

namespace Lumi.Mobile.Views;

public partial class HubComputersView : UserControl
{
    public HubComputersView() => AvaloniaXamlLoader.Load(this);

    private void OnAddressKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not HubPickerViewModel { IsBusy: false } picker)
            return;
        picker.ConnectCommand.Execute(null);
        e.Handled = true;
    }
}
