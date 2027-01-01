using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Lumi.Services.Remote;

namespace Lumi.ViewModels;

public sealed record RemotePairedDeviceItem(
    string DeviceId,
    string DeviceName,
    string LastSeenText,
    bool IsReceivingNotifications = false)
{
    public DateTimeOffset PairedAt { get; init; }
    public bool AllowLiveBrowser { get; init; }
    public bool ShowLiveBrowser { get; init; }
    public string? ComputerAccess { get; init; }
}

internal enum MobileSetupKind
{
    Web,
    Android
}

/// <summary>
/// Settings for the mobile companion. Kept in its own partial so the phone feature adds no noise
/// to the main settings view model.
/// </summary>
public partial class SettingsViewModel
{
    /// <summary>This window's switcher, which also lists the computers on this page.</summary>
    public HubViewModel? Devices { get; internal set; }
    internal DesktopHubDeviceStore ComputerStore { get; }
    internal string? RemoteInstanceId => _remoteServer?.InstanceId;
    internal bool HasDevTunnelAddress => _remoteServer?.DevTunnelOrigin is not null;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsDeviceNameModified))]
    private string _deviceName = "";
    public string DefaultDeviceName => Program.RemoteDeviceName;
    public bool IsDeviceNameModified => !string.IsNullOrWhiteSpace(DeviceName);

    partial void OnDeviceNameChanged(string value)
    {
        if (_attachingRemoteServer)
            return;
        _dataStore.Data.Settings.DeviceName = value?.Trim() ?? "";
        Save();
        _remoteServer?.NotifyDeviceNameChanged();
    }

    [RelayCommand]
    private void RevertDeviceName() => DeviceName = "";

    /// <summary>The one network Devices uses, for finding computers and for incoming connections.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMobileTailscaleSelected), nameof(IsMobileLocalNetworkSelected), nameof(IsMobileDevTunnelSelected))]
    [NotifyPropertyChangedFor(nameof(IsMobileExperienceSectionVisible), nameof(IsDevTunnelSetupVisible), nameof(ShowViewerTunnelSignIn), nameof(RequiresAndroidQr))]
    private RemoteNetwork _deviceNetwork;
    /// <summary>The network picked while devices may be connected. Changing to it waits for the user to confirm.</summary>
    [ObservableProperty] private RemoteNetwork? _pendingDeviceNetwork;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDeviceNetwork), nameof(ShowComputerAccess), nameof(ShowAvailability), nameof(ShowViewerTunnelSignIn))]
    [NotifyPropertyChangedFor(nameof(IsMobileTailscaleSelected), nameof(IsMobileLocalNetworkSelected), nameof(IsMobileDevTunnelSelected))]
    private bool _hubEnabled;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLegacyPhoneAccess), nameof(ShowAvailability))]
    private bool _hubDiscoverable;
    [ObservableProperty] private bool _isPairingComputer;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowComputerAccess))] private bool _showIncomingDevices;
    [ObservableProperty] private DeviceConnectionRequest? _deviceRequest;

    /// <summary>Phones paired before Devices still connect, though this computer was never made available.</summary>
    public bool HasLegacyPhoneAccess => RemoteAccessEnabled && !HubDiscoverable;
    public bool ShowAvailability => HubEnabled && !HasLegacyPhoneAccess;
    public bool ShowDeviceNetwork => HubEnabled || RemoteAccessEnabled;
    public bool ShowComputerAccess => HubEnabled || ShowIncomingDevices;
    public bool ShowViewerTunnelSignIn => HubEnabled && UsesDevTunnel && !RemoteAccessEnabled;
    private bool UsesDevTunnel => DeviceNetwork == RemoteNetwork.DevTunnel;

    [RelayCommand]
    private void AllowDevice(DeviceConnectionRequest? request) => _remoteServer?.AnswerPairing(request, true);

    [RelayCommand]
    private void RejectDevice(DeviceConnectionRequest? request) => _remoteServer?.AnswerPairing(request, false);

    [RelayCommand]
    private void ShareThisComputer()
    {
        HubEnabled = true;
        HubDiscoverable = true;
    }

    [RelayCommand]
    private void PausePhoneAccess() => RemoteAccessEnabled = false;

    [RelayCommand]
    private void TurnDevicesOff()
    {
        if (HubEnabled)
            HubEnabled = false;
        else if (HasLegacyPhoneAccess)
            PausePhoneAccess();
    }

    partial void OnHubEnabledChanged(bool value)
    {
        if (_attachingRemoteServer)
            return;
        if (!CanManageRemoteSecurity)
        {
            RefreshRemoteState();
            return;
        }
        _dataStore.Data.Settings.HubEnabled = value;
        if (!value && RemoteAccessEnabled)
        {
            RemoteAccessEnabled = false;
            return;
        }
        SaveDeviceVisibility();
    }

    partial void OnHubDiscoverableChanged(bool value)
    {
        if (_attachingRemoteServer)
            return;
        if (!CanManageRemoteSecurity || !HubEnabled)
        {
            RefreshRemoteState();
            return;
        }
        _dataStore.Data.Settings.HubDiscoverable = value;
        if (value != RemoteAccessEnabled)
            RemoteAccessEnabled = value;
        else
            SaveDeviceVisibility();
    }

    private void SaveDeviceVisibility()
    {
        _dataStore.MarkRemoteSecurityChanged();
        _ = PersistRemoteSettingsAsync();
        if (_remoteServer is { } server)
            server.RefreshDevices();
        else
            RefreshRemoteState();
    }

    [RelayCommand]
    private void PairComputer()
    {
        if (_remoteServer is not { IsRunning: true } server)
            return;
        if (server.IsPairingComputer)
            server.CancelPairing();
        else
            server.BeginComputerPairing();
    }

    private LumiRemoteServer? _remoteServer;
    private IDisposable? _remotePairingExpiryRegistration;
    private bool _attachingRemoteServer;
    private MobileSetupKind _activeMobileSetupKind;
    private bool _mobileSetupNeedsPairing;
    private string? _openedDevTunnelSignInCode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDeviceNetwork), nameof(ShowViewerTunnelSignIn))]
    [NotifyPropertyChangedFor(nameof(IsMobileTailscaleSelected), nameof(IsMobileLocalNetworkSelected), nameof(IsMobileDevTunnelSelected))]
    [NotifyPropertyChangedFor(nameof(HasLegacyPhoneAccess), nameof(ShowAvailability))]
    [NotifyPropertyChangedFor(nameof(IsMobileExperienceSectionVisible))]
    [NotifyPropertyChangedFor(nameof(IsDevTunnelSetupVisible))]
    private bool _remoteAccessEnabled;
    [ObservableProperty] private string _devTunnelStatusText = "";
    [ObservableProperty] private string _devTunnelSetupTitle = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDevTunnelErrorDetails))]
    private string _devTunnelErrorDetails = "";
    [ObservableProperty] private bool _isDevTunnelSetupBusy;
    [ObservableProperty] private bool _isDevTunnelInstallDialogOpen;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDevTunnelSignInCode))]
    private string _devTunnelSignInCode = "";
    [ObservableProperty] private string _devTunnelSignInUrl = "";
    [ObservableProperty] private string _devTunnelBrowserMessage = "";
    [ObservableProperty] private string _remotePairingCode = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPhoneInvitation))] private bool _isRemotePairing;
    [ObservableProperty] private string _remotePairActionText = Loc.Get("Remote_PairButton");
    [ObservableProperty] private string _remoteStatusText = "";
    [ObservableProperty] private string _remoteDevicesText = "";
    [ObservableProperty] private bool _canManageRemoteSecurity = true;
    [ObservableProperty] private bool _isMobileSetupActive;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowMobileAppChoices))] private bool _isMobileSetupChoiceEnabled;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowMobileAppChoices))] private bool _isMobileAndroidSetupChoiceEnabled;
    [ObservableProperty] private string _phoneSetupIssue = "";
    [ObservableProperty] private bool _isMobileWebSetup;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RequiresAndroidQr))] private bool _isMobileAndroidSetup;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMobileExperienceSectionVisible))]
    [NotifyPropertyChangedFor(nameof(IsDevTunnelSetupVisible))]
    private bool _isMobileSetupReady;
    [ObservableProperty] private bool _isMobileTailscaleAvailable;
    [ObservableProperty] private string _mobileSetupDescription = "";
    [ObservableProperty] private string _mobileSetupInstructions = "";
    [ObservableProperty] private string _mobileSetupUrl = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPhoneInvitation))] private string _mobileSetupQrValue = "";
    [ObservableProperty] private bool _isTailscaleHttpsBusy;
    [ObservableProperty] private bool _isTailscaleHttpsPromptVisible;
    [ObservableProperty] private bool _isTailscaleHttpsManagedByLumi;
    [ObservableProperty] private bool _needsTailscaleHttpsAdminEnable;
    [ObservableProperty] private string _tailscaleHttpsDescription = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTailscaleHttpsError))]
    private string _tailscaleHttpsError = "";

    public bool HasTailscaleHttpsError => TailscaleHttpsError.Length > 0;

    public ObservableCollection<RemotePairedDeviceItem> RemoteDevices { get; } = [];

    public bool IsMobileTailscaleSelected => ShowDeviceNetwork && DeviceNetwork == RemoteNetwork.Tailscale;
    public bool IsMobileLocalNetworkSelected => ShowDeviceNetwork && DeviceNetwork == RemoteNetwork.LocalNetwork;
    public bool IsMobileDevTunnelSelected => ShowDeviceNetwork && UsesDevTunnel;
    public bool ShowMobileAppChoices => IsMobileSetupChoiceEnabled || IsMobileAndroidSetupChoiceEnabled;
    public bool ShowPhoneInvitation => IsRemotePairing && MobileSetupQrValue.Length != 0;
    public bool RequiresAndroidQr => IsMobileAndroidSetup && UsesDevTunnel;
    public bool IsMobileExperienceSectionVisible =>
        RemoteAccessEnabled && (!UsesDevTunnel || IsMobileSetupReady);
    public bool IsDevTunnelSetupVisible =>
        RemoteAccessEnabled && UsesDevTunnel && !IsMobileSetupReady;
    public bool HasDevTunnelErrorDetails => DevTunnelErrorDetails.Length > 0;

    public bool CanRetryMobileDevTunnel =>
        RemoteAccessEnabled && UsesDevTunnel
        && _remoteServer is { RequiresDevTunnelSignIn: false, RequiresDevTunnelSignInReset: false } server
        && (!server.IsDevTunnelStarting || server.IsDevTunnelReconnecting);

    public bool CanSignInMobileDevTunnel =>
        RemoteAccessEnabled && UsesDevTunnel
        && _remoteServer is { IsRunning: true, IsDevTunnelStarting: false, RequiresDevTunnelSignIn: true };

    public bool CanResetMobileDevTunnelSignIn =>
        RemoteAccessEnabled && UsesDevTunnel
        && _remoteServer is { IsRunning: true, IsDevTunnelStarting: false, RequiresDevTunnelSignInReset: true };

    public bool CanCancelMobileDevTunnelSetup =>
        _remoteServer is { IsDevTunnelStarting: true, RequiresDevTunnelInstallConfirmation: false };

    public bool HasDevTunnelSignInCode => DevTunnelSignInCode.Length > 0;

    public bool CanUseDevTunnelBrowserSignIn =>
        RemoteAccessEnabled && UsesDevTunnel && _remoteServer is { IsRunning: true } server
        && (server.RequiresDevTunnelSignIn && !server.IsDevTunnelStarting
            || server.IsDevTunnelSigningIn && server.DevTunnelSignInCode is null);

    public string DevTunnelRetryActionText => Loc.Get(
        _remoteServer?.DevTunnelOrigin is not null ? "Remote_DevTunnelReconnect" : "Remote_DevTunnelRetry");

    internal void AttachRemoteServer(LumiRemoteServer server)
    {
        if (_remoteServer is { } previous)
            previous.StateChanged -= OnRemoteServerStateChanged;

        _remotePairingExpiryRegistration?.Dispose();
        _remotePairingExpiryRegistration = null;
        _remoteServer = server;
        ComputerStore.Discovery = server.Discovery;
        server.StateChanged += OnRemoteServerStateChanged;
        RefreshRemoteState();
    }

    private void OnRemoteServerStateChanged()
    {
        if (_remoteServer is not { } source)
            return;

        if (Dispatcher.UIThread.CheckAccess())
            RefreshRemoteState();
        else
        {
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (ReferenceEquals(_remoteServer, source))
                        RefreshRemoteState();
                },
                DispatcherPriority.Background);
        }
    }

    private void RefreshRemoteState() => RefreshRemoteState(DateTimeOffset.UtcNow);

    internal void RefreshRemoteState(DateTimeOffset now)
    {
        var server = _remoteServer;
        CanManageRemoteSecurity = server is null
            || server.CanManageSecurityState && server.IsSecurityStateReady;
        var devices = _dataStore.SnapshotRemotePairedDevices();
        _attachingRemoteServer = true;
        try
        {
            if (DeviceName?.Trim() != _dataStore.Data.Settings.DeviceName)
                DeviceName = _dataStore.Data.Settings.DeviceName;
            HubEnabled = _dataStore.Data.Settings.HubEnabled;
            HubDiscoverable = _dataStore.Data.Settings.IsDiscoverable;
            RemoteAccessEnabled = _dataStore.Data.Settings.RemoteAccessEnabled;
            DeviceNetwork = _dataStore.Data.Settings.DeviceNetwork;
        }
        finally
        {
            _attachingRemoteServer = false;
        }
        IsMobileTailscaleAvailable = server is { IsRunning: true, IsTailscaleAvailable: true };
        IsDevTunnelSetupBusy = server is { IsDevTunnelStarting: true, RequiresDevTunnelInstallConfirmation: false };
        DevTunnelSetupTitle = Loc.Get(server switch
        {
            { DevTunnelError: not null } or { StartError: not null } or { RequiresDevTunnelSignInReset: true } =>
                "Remote_DevTunnelErrorTitle",
            { DevTunnelOrigin: not null, IsWebAppAvailable: false } => "Status_Connected",
            { RequiresDevTunnelInstallConfirmation: true } => "Remote_DevTunnelInstallTitle",
            { RequiresDevTunnelSignIn: true } or { IsDevTunnelSigningIn: true } => "Remote_DevTunnelSignInTitle",
            { IsDevTunnelReconnecting: true } => "Remote_DevTunnelReconnect",
            _ => "Remote_DevTunnelSetupTitle"
        });
        DevTunnelErrorDetails = server?.DevTunnelError ?? "";
        DevTunnelStatusText = server switch
        {
            { StartError: { } error } => error,
            { DevTunnelError: not null } => Loc.Get("Remote_DevTunnelErrorSummary"),
            { DevTunnelOrigin: not null, IsWebAppAvailable: false } => Loc.Get("Remote_WebAppUnavailable"),
            { DevTunnelOrigin: not null, DevTunnelAccount: { } account } =>
                Loc.Get("Remote_DevTunnelReady", account),
            { DevTunnelSetupMessage: { } message } => message,
            { IsDevTunnelStarting: true } => Loc.Get("Remote_DevTunnelStarting"),
            _ => Loc.Get("Remote_DevTunnelInstall")
        };
        IsDevTunnelInstallDialogOpen = server?.RequiresDevTunnelInstallConfirmation == true;
        DevTunnelSignInUrl = server?.DevTunnelSignInUrl ?? "";
        DevTunnelSignInCode = server?.DevTunnelSignInCode ?? "";
        if (DevTunnelSignInCode.Length == 0)
        {
            _openedDevTunnelSignInCode = null;
            DevTunnelBrowserMessage = "";
        }
        else if (_openedDevTunnelSignInCode != DevTunnelSignInCode)
        {
            _openedDevTunnelSignInCode = DevTunnelSignInCode;
            OpenDevTunnelSignIn();
        }
        RetryMobileDevTunnelCommand.NotifyCanExecuteChanged();
        SignInMobileDevTunnelCommand.NotifyCanExecuteChanged();
        ResetMobileDevTunnelSignInCommand.NotifyCanExecuteChanged();
        UseDevTunnelBrowserSignInCommand.NotifyCanExecuteChanged();
        CancelMobileDevTunnelSetupCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanRetryMobileDevTunnel));
        OnPropertyChanged(nameof(CanSignInMobileDevTunnel));
        OnPropertyChanged(nameof(CanResetMobileDevTunnelSignIn));
        OnPropertyChanged(nameof(CanUseDevTunnelBrowserSignIn));
        OnPropertyChanged(nameof(CanCancelMobileDevTunnelSetup));
        OnPropertyChanged(nameof(DevTunnelRetryActionText));
        var pairing = server is null
            ? (Code: (string?)null, ExpiresAt: (DateTimeOffset?)null)
            : server.GetPairingDisplayState(now);
        DeviceRequest = server?.PendingPairing(now);
        ShowIncomingDevices = RemoteAccessEnabled || devices.Count != 0;

        RemoteStatusText = server switch
        {
            { StartError: { } error } => error,
            { IsRunning: true } when server.ListenAddresses.Count > 0 =>
                Loc.Get("Remote_ListeningOn", PreferredRemoteAddress(server, DeviceNetwork)),
            { IsRunning: true } => Loc.Get("Remote_WaitingForConnection"),
            _ => Loc.Get("Remote_NotRunning")
        };

        RemoteDevicesText = devices.Count == 0
            ? Loc.Get("Remote_NoDevices")
            : Loc.Get("Remote_DeviceCount", devices.Count.ToString());
        var listening = server is { IsRunning: true } ? server.NotificationDeviceIds : new HashSet<string>();
        RemoteDevices.Clear();
        foreach (var device in devices.OrderBy(static device => device.DeviceName, StringComparer.CurrentCultureIgnoreCase))
        {
            RemoteDevices.Add(new RemotePairedDeviceItem(
                device.DeviceId,
                string.IsNullOrWhiteSpace(device.DeviceName) ? Loc.Get("Remote_UnknownDevice") : device.DeviceName,
                device.LastSeenAt is { } lastSeen
                    ? Loc.Get("Remote_LastSeen", lastSeen.ToLocalTime().ToString("g"))
                    : Loc.Get("Remote_LastSeenNever"),
                listening.Contains(device.DeviceId))
            {
                PairedAt = device.PairedAt,
                AllowLiveBrowser = device.AllowLiveBrowser,
                ShowLiveBrowser = !device.IsComputer && RemoteProjector.OffersLiveBrowser(_dataStore),
                ComputerAccess = device.IsComputer ? Loc.Get("Hub_Managed") : null
            });
        }
        RefreshPhoneNotificationStatus();

        RemotePairingCode = pairing.Code ?? "";
        IsPairingComputer = RemotePairingCode.Length > 0 && server is { IsPairingComputer: true };
        IsRemotePairing = RemotePairingCode.Length > 0 && !IsPairingComputer;
        RemotePairActionText = Loc.Get(IsRemotePairing ? "Remote_PairStop"
            : HubDiscoverable ? "Devices_ShowInvite" : "Remote_PairButton");
        var reachable = RemoteAccessEnabled && server is { IsRunning: true } && server.ListenAddresses.Count > 0;
        IsMobileSetupChoiceEnabled = reachable && server is { IsWebAppAvailable: true };
        IsMobileAndroidSetupChoiceEnabled = reachable && (!UsesDevTunnel || HubDiscoverable)
            && server is { HasAndroidInstaller: true };
        PhoneSetupIssue = server switch
        {
            _ when !RemoteAccessEnabled => "",
            { StartError: { } error } => error,
            _ when !reachable && IsMobileTailscaleSelected => Loc.Get("Remote_TransportUnavailable"),
            _ when !reachable => Loc.Get("Remote_SetupNoAddress"),
            _ when !ShowMobileAppChoices => Loc.Get("Remote_WebAppUnavailable"),
            _ => ""
        };
        var expiry = pairing.ExpiresAt;
        if (DeviceRequest is { } prompt && (expiry is null || prompt.ExpiresAt < expiry))
            expiry = prompt.ExpiresAt;
        ScheduleRemotePairingExpiry(expiry, now);
        if (RemoteAccessEnabled && UsesDevTunnel && !IsMobileSetupActive
            && server is { IsRunning: true })
            StartMobileSetup(MobileSetupKind.Web, requested: false);
        else
            RefreshMobileOnboarding(server);
    }

    private void ScheduleRemotePairingExpiry(DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        _remotePairingExpiryRegistration?.Dispose();
        _remotePairingExpiryRegistration = null;

        if (expiresAt is not { } expiry)
            return;

        var delay = expiry - now;
        if (delay <= TimeSpan.Zero)
            return;

        _remotePairingExpiryRegistration = DispatcherTimer.RunOnce(
            () =>
            {
                _remotePairingExpiryRegistration = null;
                RefreshRemoteState();
            },
            delay,
            DispatcherPriority.Background);
    }

    private static string PreferredRemoteAddress(LumiRemoteServer server, RemoteNetwork network) =>
        server.DevTunnelOrigin
        ?? (network == RemoteNetwork.Tailscale ? server.TailscaleHttps.Origin : null)
        ?? MobileOnboardingLinks.SelectEndpoint(server.ListenAddresses, network)?.BaseUrl
        ?? "http://127.0.0.1";

    partial void OnRemoteAccessEnabledChanged(bool value)
    {
        if (_attachingRemoteServer)
            return;
        if (_remoteServer is { CanManageSecurityState: false })
        {
            RefreshRemoteState();
            return;
        }

        if (_dataStore.Data.Settings.RemoteAccessEnabled == value && _remoteServer?.IsRunning == value)
            return;

        _dataStore.Data.Settings.RemoteAccessEnabled = value;
        if (!value)
        {
            _dataStore.Data.Settings.HubDiscoverable = false;
            PendingDeviceNetwork = null;
        }
        if (value && UsesDevTunnel)
            _remoteServer?.EnsureDevTunnelId();
        _dataStore.MarkRemoteSecurityChanged();
        _ = PersistRemoteSettingsAsync();

        if (value)
            _remoteServer?.Start();
        else
        {
            _remoteServer?.DisableTailscaleHttps();
            ResetMobileOnboarding();
            _remoteServer?.Stop();
        }

        RefreshRemoteState();
    }

    partial void OnDeviceNetworkChanged(RemoteNetwork oldValue, RemoteNetwork newValue)
    {
        if (_attachingRemoteServer)
            return;
        if (_remoteServer is { CanManageSecurityState: false })
        {
            RefreshRemoteState();
            return;
        }

        // The tunnel has a listener of its own, so changing to or from it starts the server again. Between
        // Tailscale and Wi-Fi, only the callers it accepts change.
        var restart = RemoteAccessEnabled && (oldValue == RemoteNetwork.DevTunnel || newValue == RemoteNetwork.DevTunnel);
        if (restart)
        {
            _remoteServer?.Stop();
            ResetMobileOnboarding();
        }
        var settings = _dataStore.Data.Settings;
        settings.RemoteUseDevTunnel = newValue == RemoteNetwork.DevTunnel;
        settings.RemoteAllowInsecureLan = newValue == RemoteNetwork.LocalNetwork;
        if (RemoteAccessEnabled && newValue != RemoteNetwork.Tailscale)
            _remoteServer?.DisableTailscaleHttps();
        if (RemoteAccessEnabled && newValue == RemoteNetwork.DevTunnel)
            _remoteServer?.EnsureDevTunnelId();
        _dataStore.MarkRemoteSecurityChanged();
        _ = PersistRemoteSettingsAsync();
        if (!RemoteAccessEnabled)
            _remoteServer?.RefreshDevices();
        else if (restart)
            _remoteServer?.Start();
        else
            _remoteServer?.RefreshNetworkPolicy();
        RefreshRemoteState();
    }

    partial void OnIsMobileTailscaleAvailableChanged(bool value)
    {
        if (value && IsMobileWebSetup && _remoteServer is { } server)
            _ = server.CheckTailscaleHttpsAsync();
    }

    private async Task PersistRemoteSettingsAsync()
    {
        try
        {
            await _dataStore.SaveAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Remote] Failed to persist phone settings: {ex.Message}");
        }
    }

    [RelayCommand]
    private void StartMobileWebSetup() =>
        StartMobileSetup(MobileSetupKind.Web);

    [RelayCommand]
    private void StartMobileAndroidSetup() => StartMobileSetup(MobileSetupKind.Android);

    private void StartMobileSetup(MobileSetupKind kind, bool requested = true)
    {
        if (!RemoteAccessEnabled || _remoteServer is not { IsRunning: true } server)
            return;

        if (requested && server.IsPairingComputer)
            server.CancelPairing();
        _activeMobileSetupKind = kind;
        IsMobileSetupActive = true;
        IsMobileWebSetup = kind == MobileSetupKind.Web;
        IsMobileAndroidSetup = kind == MobileSetupKind.Android;
        _mobileSetupNeedsPairing = requested || !HubEnabled;
        RefreshMobileOnboarding(server);
        if (kind == MobileSetupKind.Web)
            _ = server.CheckTailscaleHttpsAsync();
    }

    [RelayCommand]
    private void EnableTailscaleHttps()
    {
        if (!RemoteAccessEnabled
            || DeviceNetwork != RemoteNetwork.Tailscale
            || !IsMobileWebSetup
            || _remoteServer is not { IsRunning: true } server)
        {
            return;
        }

        _ = server.CheckTailscaleHttpsAsync(enable: true);
    }

    [RelayCommand]
    private void DisableTailscaleHttps()
    {
        if (_remoteServer is not { TailscaleHttps.IsManagedByLumi: true } server)
            return;

        server.DisableTailscaleHttps();
    }

    [RelayCommand]
    private void OpenTailscaleAdminSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo(RemoteTailscaleServe.AdminDnsUrl) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or System.IO.IOException)
        {
            Trace.TraceWarning($"[Remote] Could not open Tailscale admin settings: {ex.Message}");
        }
    }

    [RelayCommand]
    private void SelectMobileTailscale() => SelectDeviceNetwork(RemoteNetwork.Tailscale);

    [RelayCommand]
    private void SelectMobileLocalNetwork() => SelectDeviceNetwork(RemoteNetwork.LocalNetwork);

    [RelayCommand]
    private void SelectMobileDevTunnel() => SelectDeviceNetwork(RemoteNetwork.DevTunnel);

    private void SelectDeviceNetwork(RemoteNetwork network)
    {
        if (!CanManageRemoteSecurity)
            return;
        if (HubDiscoverable && network != DeviceNetwork)
        {
            PendingDeviceNetwork = network;
            return;
        }
        PendingDeviceNetwork = null;
        DeviceNetwork = network;
        if (network == RemoteNetwork.Tailscale && IsMobileWebSetup && _remoteServer is { } server)
            _ = server.CheckTailscaleHttpsAsync();
        // Selecting a network turns on the picker, never the listener.
        HubEnabled = true;
    }

    [RelayCommand]
    private void CancelDeviceNetworkChange() => PendingDeviceNetwork = null;

    [RelayCommand]
    private void ChangeDeviceNetwork()
    {
        if (PendingDeviceNetwork is not { } network)
            return;
        HubDiscoverable = false;
        SelectDeviceNetwork(network);
    }

    [RelayCommand(CanExecute = nameof(CanRetryMobileDevTunnel))]
    private void RetryMobileDevTunnel()
    {
        if (_remoteServer is { IsRunning: true } server)
            server.RestartDevTunnel();
        else
            _remoteServer?.Start();
        RefreshRemoteState();
    }

    [RelayCommand(CanExecute = nameof(CanSignInMobileDevTunnel))]
    private void SignInMobileDevTunnel()
    {
        _remoteServer?.RestartDevTunnel(signIn: true);
        RefreshRemoteState();
    }

    [RelayCommand(CanExecute = nameof(CanResetMobileDevTunnelSignIn))]
    private void ResetMobileDevTunnelSignIn()
    {
        _remoteServer?.RestartDevTunnel(signIn: true, resetSignIn: true);
        RefreshRemoteState();
    }

    [RelayCommand(CanExecute = nameof(CanUseDevTunnelBrowserSignIn))]
    private void UseDevTunnelBrowserSignIn()
    {
        _remoteServer?.RestartDevTunnel(signIn: true, useDeviceCode: true);
        RefreshRemoteState();
    }

    [RelayCommand(CanExecute = nameof(CanCancelMobileDevTunnelSetup))]
    private void CancelMobileDevTunnelSetup()
    {
        _remoteServer?.CancelDevTunnelSetup();
        RefreshRemoteState();
    }

    [RelayCommand]
    private void OpenDevTunnelSignIn()
    {
        if (!RemoteDevTunnelHost.IsAllowedSignInUrl(DevTunnelSignInUrl))
        {
            DevTunnelBrowserMessage = Loc.Get("Remote_DevTunnelInvalidResponse");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(DevTunnelSignInUrl) { UseShellExecute = true });
            DevTunnelBrowserMessage = "";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or System.IO.IOException)
        {
            Trace.TraceWarning($"[Remote] Could not open Microsoft sign-in: {ex.Message}");
            DevTunnelBrowserMessage = Loc.Get("Remote_DevTunnelBrowserOpenFailed");
        }
    }

    [RelayCommand]
    private async Task CopyDevTunnelSignInCodeAsync()
    {
        if (HasDevTunnelSignInCode)
            await Services.ClipboardHelper.CopyTextAsync(DevTunnelSignInCode);
    }

    [RelayCommand]
    private void ApproveDevTunnelInstall()
    {
        _remoteServer?.RespondToDevTunnelInstallConfirmation(true);
        IsDevTunnelInstallDialogOpen = false;
    }

    [RelayCommand]
    private void CancelDevTunnelInstall()
    {
        _remoteServer?.RespondToDevTunnelInstallConfirmation(false);
        IsDevTunnelInstallDialogOpen = false;
    }

    [RelayCommand]
    private async Task CopyMobileSetupLinkAsync()
    {
        if (MobileSetupUrl.Length == 0)
            return;

        await Services.ClipboardHelper.CopyTextAsync(MobileSetupUrl);
        MobileSetupDescription = Loc.Get("Remote_SetupCopied");
    }

    private void RefreshMobileOnboarding(LumiRemoteServer? server)
    {
        var tailscaleWeb = IsMobileSetupActive && _activeMobileSetupKind == MobileSetupKind.Web
            && DeviceNetwork == RemoteNetwork.Tailscale;
        var https = tailscaleWeb ? server?.TailscaleHttps : null;
        IsTailscaleHttpsBusy = https?.IsBusy == true;
        IsTailscaleHttpsPromptVisible = tailscaleWeb && https?.Origin is null
            && server is { IsWebAppAvailable: true } && server.ListenAddresses.Count > 0;
        IsTailscaleHttpsManagedByLumi = https?.IsManagedByLumi == true;
        NeedsTailscaleHttpsAdminEnable = https?.NeedsAdminEnable == true;
        TailscaleHttpsError = https?.Error ?? "";
        TailscaleHttpsDescription = Loc.Get(NeedsTailscaleHttpsAdminEnable
            ? "Remote_TailscaleHttpsAdminRequired"
            : HasTailscaleHttpsError
                ? "Remote_TailscaleHttpsErrorSummary"
                : "Remote_TailscaleHttpsPrompt");

        if (!IsMobileSetupActive)
            return;

        MobileSetupInstructions = Loc.Get(
            _activeMobileSetupKind == MobileSetupKind.Web
                ? "Remote_SetupWebInstructions"
                : "Remote_SetupAndroidInstructions");
        if (UsesDevTunnel)
            MobileSetupInstructions = Loc.Get(IsMobileAndroidSetup ? "Remote_DevTunnelAndroid" : "Remote_DevTunnelInstructions");

        if (server is not { IsRunning: true })
        {
            SetMobileSetupUnavailable(Loc.Get("Remote_WebSetupStarting"));
            return;
        }

        if (_activeMobileSetupKind == MobileSetupKind.Web ? !server.IsWebAppAvailable : !server.HasAndroidInstaller)
        {
            SetMobileSetupUnavailable(Loc.Get("Remote_WebAppUnavailable"));
            return;
        }

        var endpoint = https?.Origin is { } origin
            ? new MobileOnboardingEndpoint(origin, RemoteNetwork.Tailscale)
            : MobileOnboardingLinks.SelectEndpoint(server.ListenAddresses, DeviceNetwork);
        if (endpoint is null)
        {
            SetMobileSetupUnavailable(UsesDevTunnel
                ? DevTunnelStatusText
                : Loc.Get("Remote_SetupNoAddress"));
            return;
        }

        MobileSetupUrl = _activeMobileSetupKind == MobileSetupKind.Web
            ? MobileOnboardingLinks.BuildWebAppUrl(endpoint.BaseUrl)
            : MobileOnboardingLinks.BuildAndroidInstallUrl(
                endpoint.BaseUrl,
                AppVersion);
        // The one-use invitation goes only into the QR fragment, never the copyable address.
        MobileSetupQrValue = server.PhoneInvitation is { } invitation
            ? MobileSetupUrl + RemoteProtocol.InvitationFragment + invitation
            : HubDiscoverable ? "" : MobileSetupUrl;
        MobileSetupDescription = Loc.Get("Remote_SetupScan");
        IsMobileSetupReady = true;
        if (_mobileSetupNeedsPairing)
        {
            _mobileSetupNeedsPairing = false;
            // A slow tunnel setup must not replace a computer code already on screen.
            if (!server.IsPairingComputer)
            {
                if (HubDiscoverable)
                    server.BeginPhoneInvitation();
                else
                    server.BeginPairing();
            }
        }
    }

    private void SetMobileSetupUnavailable(string description)
    {
        IsMobileSetupReady = false;
        MobileSetupDescription = description;
        MobileSetupUrl = "";
        MobileSetupQrValue = "";
    }

    private void ResetMobileOnboarding()
    {
        _mobileSetupNeedsPairing = false;
        IsMobileSetupActive = false;
        IsMobileSetupChoiceEnabled = false;
        IsMobileAndroidSetupChoiceEnabled = false;
        IsMobileWebSetup = false;
        IsMobileAndroidSetup = false;
        IsMobileSetupReady = false;
        IsMobileTailscaleAvailable = false;
        MobileSetupDescription = "";
        MobileSetupInstructions = "";
        MobileSetupUrl = "";
        MobileSetupQrValue = "";
        IsTailscaleHttpsBusy = false;
        IsTailscaleHttpsPromptVisible = false;
        IsTailscaleHttpsManagedByLumi = false;
        NeedsTailscaleHttpsAdminEnable = false;
        TailscaleHttpsDescription = "";
        TailscaleHttpsError = "";
    }

    [RelayCommand]
    private void ToggleRemotePairing()
    {
        if (_remoteServer is not { IsRunning: true } server)
            return;

        if (IsRemotePairing)
            server.CancelPairing();
        else if (HubDiscoverable)
            server.BeginPhoneInvitation();
        else
            server.BeginPairing();
    }

    [RelayCommand]
    private async Task ToggleRemoteBrowserAsync(RemotePairedDeviceItem? device)
    {
        if (device is null || _remoteServer is not { CanManageSecurityState: true } server)
            return;

        var saved = await server.SetBrowserAccessAsync(device.DeviceId, device.PairedAt, !device.AllowLiveBrowser);
        RefreshRemoteState();
        if (!saved)
            RemoteStatusText = Loc.Get("Remote_BrowserSaveFailed");
    }

    [RelayCommand]
    private async Task RevokeRemoteDeviceAsync(RemotePairedDeviceItem? device)
    {
        if (device is null || _remoteServer is not { CanManageSecurityState: true } server)
            return;

        await server.RevokeDeviceAsync(device.DeviceId);
        RefreshRemoteState();
    }

    private void DisposeRemoteState()
    {
        _remotePairingExpiryRegistration?.Dispose();
        _remotePairingExpiryRegistration = null;

        if (_remoteServer is { } server)
            server.StateChanged -= OnRemoteServerStateChanged;
        _remoteServer = null;
    }
}
