using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Lumi.Mobile.ViewModels;

namespace Lumi.Mobile.Views;

public partial class HubPickerView : UserControl
{
    public HubPickerView() => AvaloniaXamlLoader.Load(this);

    private void OnCodeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not HubViewModel { IsBusy: false } hub)
            return;
        hub.PairCommand.Execute(null);
        e.Handled = true;
    }
}
