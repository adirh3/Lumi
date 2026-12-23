using Lumi.Mobile.ViewModels;

namespace Lumi.ViewModels;

public partial class MainViewModel
{
    // While another computer covers this window, its own chat stays loaded but is not being read.
    private bool _isLocalChatCovered;

    /// <summary>Switches this window between This PC and the user's other computers.</summary>
    public HubViewModel Hub { get; }
    public bool ShowHub => IsOnboarded && (SettingsVM.HubEnabled || Hub.IsRemote);

    private void ConnectHub()
    {
        SettingsVM.Devices = Hub;
        Hub.SessionChanged += OnHubSessionChanged;
        SettingsVM.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SettingsViewModel.DeviceNetwork))
                Hub.IsOpen = false;
            if (args.PropertyName != nameof(SettingsViewModel.HubEnabled))
                return;
            OnPropertyChanged(nameof(ShowHub));
            if (SettingsVM.HubEnabled)
                return;
            Hub.IsOpen = false;
            if (Hub.IsRemote)
                Hub.LocalCommand.Execute(null);
        };
    }

    private void OnHubSessionChanged(MobileShellViewModel? session)
    {
        var isCovered = session is not null;
        if (_isLocalChatCovered != isCovered)
        {
            _isLocalChatCovered = isCovered;
            if (isCovered)
                ChatVM.RemoveDisplayHost();
            else
                ChatVM.AddDisplayHost();
        }
        OnPropertyChanged(nameof(ShowHub));
    }

    private void DisposeHub()
    {
        Hub.SessionChanged -= OnHubSessionChanged;
        _ = Hub.DisposeAsync();
    }
}
