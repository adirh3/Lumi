using Avalonia.Threading;
using Lumi.Mobile.ViewModels;

namespace Lumi.ViewModels;

public partial class MainViewModel
{
    // While another computer covers this window, its own chat stays loaded but is not being read.
    private bool _isLocalChatCovered;
    private IDisposable? _tunnelCatchUp;

    /// <summary>Switches this window between This PC and the user's other computers.</summary>
    public HubViewModel Hub { get; }
    public bool ShowHub => IsOnboarded && (SettingsVM.HubEnabled || Hub.IsRemote);

    private void ConnectHub()
    {
        SettingsVM.Devices = Hub;
        Hub.LocalDeviceName = _dataStore.Data.Settings.DeviceDisplayName;
        Hub.SessionChanged += OnHubSessionChanged;
        SettingsVM.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SettingsViewModel.DeviceName))
                Hub.LocalDeviceName = _dataStore.Data.Settings.DeviceDisplayName;
            if (args.PropertyName == nameof(SettingsViewModel.IsDevTunnelSetupBusy))
                OnTunnelSetupChanged();
            if (args.PropertyName == nameof(SettingsViewModel.DeviceNetwork))
                Hub.IsOpen = false;
            if (args.PropertyName != nameof(SettingsViewModel.HubEnabled))
                return;
            _chatSessionStore.ApplyToSurfaces(static surface => surface.InvalidateAgentSession());
            OnPropertyChanged(nameof(ShowHub));
            if (SettingsVM.HubEnabled)
                return;
            Hub.IsOpen = false;
            if (Hub.IsRemote)
                Hub.LocalCommand.Execute(null);
        };
    }

    private void OnTunnelSetupChanged()
    {
        _tunnelCatchUp?.Dispose();
        _tunnelCatchUp = null;
        bool LookingForComputers() => SettingsVM.HubEnabled && SettingsVM.HasDevTunnelAddress
            && (Hub.IsOpen || SelectedNavIndex == 7 && SettingsVM.SelectedPageIndex == SettingsViewModel.MobilePageIndex);
        if (!LookingForComputers())
            return;

        // Computers switched on together can finish hosting tens of seconds apart. Check once more
        // if the list is still on screen, rather than polling the account while Lumi is idle.
        if (!Hub.IsSearching || Hub.Network != SettingsVM.DeviceNetwork)
            Hub.RefreshCommand.Execute(null);
        _tunnelCatchUp = DispatcherTimer.RunOnce(() =>
        {
            if (LookingForComputers() && !Hub.IsSearching && !Hub.IsBusy)
                Hub.RefreshCommand.Execute(null);
        }, TimeSpan.FromSeconds(30));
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
        _tunnelCatchUp?.Dispose();
        Hub.SessionChanged -= OnHubSessionChanged;
        _ = Hub.DisposeAsync();
    }
}
