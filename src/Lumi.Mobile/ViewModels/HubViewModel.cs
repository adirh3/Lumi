using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// Switches the Android app, or one desktop window, between the user's computers. Each computer gets a session of
/// its own (<see cref="MobileShellViewModel"/>), so a client and its commands never change computers. The desktop
/// keeps the last screen of a few recent computers in memory, independently of the drafts kept for every one.
/// </summary>
public sealed partial class HubViewModel : HubPickerViewModel
{
    private const int RecentDesktopScreens = 3;
    private readonly HubDeviceStore _store;
    private readonly Dictionary<string, MobileShellViewModel.HubState> _parked = new(StringComparer.OrdinalIgnoreCase);
    private SessionSettings? _sessionSettings;
    private (MobileConnectionSettings Settings, LumiRemoteClient Client)? _pairing;
    private MobileConnectionLaunchRequest? _invitation;

    public HubViewModel(HubDeviceStore store)
    {
        _store = store;
        Network = store.Network;
    }

    /// <summary>What one session saves. A session the user left can still finish a change, but no longer saves it.</summary>
    private sealed class SessionSettings(HubViewModel hub, MobileConnectionSettings settings) : IMobileSettingsStore
    {
        public MobileConnectionSettings Load() => settings;
        public void Save(MobileConnectionSettings value)
        {
            if (hub._sessionSettings == this)
                hub._store.SavePreferences(value);
        }
        public Task SavePairingAsync(MobileConnectionSettings value) => hub._store.RememberAsync(value);
        public IPhoneCopyStore? PhoneCopyStore => hub._store.PhoneStorage?.PhoneCopyStore;
        IMobileResumeStore? IMobileSettingsStore.ResumeStore => hub._store.PhoneStorage;
    }

    public bool IsDesktop => _store.IsDesktop;
    [ObservableProperty] private string _localDeviceName = "";
    /// <summary>The desktop chooses its network in Settings, where it also applies to incoming connections.</summary>
    public bool CanChooseNetwork => !IsDesktop;
    public string TunnelAction => _store.TunnelAction;
    public PairingApprovalViewModel Approval { get; } = new();
    public string PairInstructions => Strings.Get(IsDesktop ? "HubPair" : "PairCodeInstructions");
    public override string OpenLabel => Strings.Get(!IsDesktop && IsDevTunnel ? "AndroidSetup" : "HubConnect");
    public override string? AddressHint => IsDesktop ? null : Strings.Get("HubScan");
    // Desktop discovers tunnels through the CLI. A phone can also open a computer's Android QR.
    public override bool ShowAddressEntry => !IsDevTunnel || !IsDesktop && _invitation?.Invitation is not null;

    protected override string WrongNetworkMessage => Strings.Get("HubWrongNetwork");
    protected override MobileShellViewModel? CurrentSession => Session;
    protected override RemoteNetwork CurrentNetwork => _store.Network;
    protected override IEnumerable<RemoteComputer> SavedComputers => _store.Computers;
    protected override Task<List<RemoteComputer>> FindComputersAsync(CancellationToken cancellationToken) =>
        _store.DiscoverAsync(Session?.Client is { BaseUrl: { } address } client && IsOnNetwork(address) ? client : null, cancellationToken);

    /// <summary>Raised with the new session, or null for this PC, before the one it replaces ends.</summary>
    public event Action<MobileShellViewModel?>? SessionChanged;

    /// <summary>The computer in use; null while a desktop window shows its own.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRemote), nameof(SelectedName), nameof(IsConnecting))]
    private MobileShellViewModel? _session;
    public bool IsRemote => Session is not null;
    public bool IsConnecting => Session is { IsPaired: true, IsConnected: false, IsConnectionOffline: false,
        IsGatewaySignInRequired: false, Client.RequiresUpdate: false };
    public string SelectedName => Session is null ? Strings.Get("HubThisPc")
        : Session.HostName.Length > 0 ? Session.HostName : Strings.Get("HubDevices");

    [ObservableProperty] private string _code = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChoosing), nameof(TargetName), nameof(PairAddress))]
    private RemoteComputer? _pairTarget;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChoosing), nameof(TargetName))]
    private RemoteComputer? _forgetTarget;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChoosing), nameof(TargetName))]
    private RemoteComputer? _replaceTarget;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsChoosing), nameof(CancelLabel))]
    private string? _qrTarget;
    public bool IsChoosing => PairTarget is null && ForgetTarget is null && ReplaceTarget is null && QrTarget is null;
    public string CancelLabel => Strings.Get(QrTarget is null ? "Cancel" : "Back");
    public string? TargetName => (PairTarget ?? ForgetTarget ?? ReplaceTarget)?.HostName;
    public string? PairAddress => PairTarget?.BaseUrl;

    // ── Sessions ────────────────────────────────────────────────────────────────────────────

    internal MobileShellViewModel StartPhone(MobileConnectionSettings settings)
    {
        var shell = CreateSession(settings);
        Session = shell;
        return shell;
    }

    private MobileShellViewModel CreateSession(MobileConnectionSettings settings, LumiRemoteClient? pairedClient = null)
    {
        if (_parked.Remove(settings.BaseUrl, out var previous)
            && (previous.HostId != settings.HostId || previous.PairingScope != PhoneCopy.ScopeOf(settings.Token)))
            previous = null;
        _sessionSettings = new SessionSettings(this, settings);
        var shell = new MobileShellViewModel(pairedClient ?? _store.CreateClient(settings), discovery: null, _sessionSettings,
            post: null, connection: null, copy: previous?.Preview, hub: this);
        if (Session is { } leaving)
            shell.ContinueRunOf(leaving);
        shell.RestoreHubState(previous);
        return shell;
    }

    partial void OnSessionChanged(MobileShellViewModel? oldValue, MobileShellViewModel? newValue)
    {
        oldValue?.PropertyChanged -= OnSessionPropertyChanged;
        newValue?.PropertyChanged += OnSessionPropertyChanged;
        // A phone asks the selected PC. A desktop always discovers from This PC, even while viewing another.
        if (!IsDesktop)
            ResetDiscovery();
        ShowRows();
    }

    protected override void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileShellViewModel.HostName))
            OnPropertyChanged(nameof(SelectedName));
        if (e.PropertyName is nameof(MobileShellViewModel.ConnectionStateLabel) or nameof(MobileShellViewModel.IsPaired))
            OnPropertyChanged(nameof(IsConnecting));
        base.OnSessionPropertyChanged(sender, e);
    }

    private void EnsureCanSwitch()
    {
        if (Session?.CanSwitchComputer == false)
            throw new InvalidOperationException(Strings.Get("HubBusy"));
    }

    private async Task ActivateAsync(MobileConnectionSettings? settings, CancellationToken cancellationToken, LumiRemoteClient? pairedClient = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureCanSwitch();
        // The Android app also saves which computer is in use: its notifications come from that one.
        if (settings is not null && (pairedClient is not null || !IsDesktop))
        {
            await _store.RememberAsync(settings);
            cancellationToken.ThrowIfCancellationRequested();
        }
        var previous = Session;
        if (previous is { IsPaired: true, Client.BaseUrl: { Length: > 0 } address })
            _parked[address] = previous.ParkHubState();
        var next = settings is null ? null : CreateSession(settings, pairedClient);
        if (IsDesktop && _parked.Count > RecentDesktopScreens)
            foreach (var older in _parked.Values.OrderByDescending(state => state.ParkedAt).Skip(RecentDesktopScreens))
                older.Preview = null;
        if (pairedClient is not null)
            _pairing = null;
        Session = next;
        IsOpen = false;
        SessionChanged?.Invoke(next);
        // The old client can drain its cancelled reads while the new one connects.
        var closing = previous?.DisposeAsync() ?? default;
        if (next is not null && !IsDisposed)
            _ = next.StartAsync();
        await closing;
    }

    /// <summary>Returns a desktop window to its own computer.</summary>
    [RelayCommand]
    private Task LocalAsync() => RunAsync(cancellationToken => ActivateAsync(null, cancellationToken));

    // ── Connecting and pairing ──────────────────────────────────────────────────────────────

    [RelayCommand]
    private Task ReplacePairingAsync() => RunAsync(ct => ReplaceTarget is { } target
        ? OpenComputerAsync(target, ct) : Task.CompletedTask);

    protected override async Task OpenComputerAsync(RemoteComputer computer, CancellationToken cancellationToken)
    {
        var replacing = ReplaceTarget == computer;
        var invitation = _invitation?.BaseUrl == computer.BaseUrl ? _invitation : null;
        if (!replacing)
            Back();
        EnsureCanSwitch();
        var settings = await _store.LoadAsync(computer);
        cancellationToken.ThrowIfCancellationRequested();
        if (settings.Token.Length > 0 && !replacing)
        {
            await ActivateAsync(settings, cancellationToken);
            return;
        }
        if (!IsDesktop && IsDevTunnel && invitation?.Invitation is null)
        {
            // Discovery can tell us where a PC is, but only that PC can invite this phone.
            QrTarget = computer.HostName;
            return;
        }

        // The same client says hello, pairs and then serves the session, so its device identity and its way
        // through a private gateway stay the ones that were approved.
        var client = _store.CreateClient(settings);
        try
        {
            if (!IsDesktop && IsDevTunnel)
                await client.SignInForPairingAsync(settings.BaseUrl, invitation, cancellationToken);
            var hello = await client.HelloAsync(settings.BaseUrl, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (hello is null)
                throw new InvalidOperationException(client.StateMessage ?? Strings.Get("AddressNoAnswer"));
            if (!RemoteProtocol.IsCompatibleVersion(hello.ProtocolVersion) || !RemoteProtocol.HasRequiredCapabilities(hello.Capabilities)
                || IsDesktop && !client.SupportsDevices)
                throw new InvalidOperationException(Strings.Get("VersionMismatch"));
            if (!replacing)
            {
                _pairing = (settings, client);
                PairTarget = computer with { HostName = hello.HostName };
                if (!client.OffersPairingApproval(hello))
                    return;
                _invitation = null;
            }

            var response = invitation?.Invitation is { } ticket
                ? await client.ExchangePairingAsync(computer.BaseUrl, RemotePairMethod.Invitation, ticket, cancellationToken)
                : await Approval.RequestAsync(client, computer.BaseUrl, hello.HostName, cancellationToken);
            if (response is not null && (replacing || _pairing?.Client == client))
                await CompletePairingAsync(settings, client, response, cancellationToken);
        }
        finally
        {
            if (_pairing?.Client != client && Session?.Client != client)
                await client.DisposeAsync();
        }
    }

    [RelayCommand]
    private Task PairAsync() => RunAsync(async cancellationToken =>
    {
        EnsureCanSwitch();
        if (PairTarget is not { } target || _pairing is not { } pairing
            || Code.Trim() is not { Length: 6 } code || !code.All(char.IsAsciiDigit))
            throw new InvalidOperationException(Strings.Get("PairCodeAccessible"));
        var response = await pairing.Client.PairAsync(target.BaseUrl, code, cancellationToken);
        await CompletePairingAsync(pairing.Settings, pairing.Client, response, cancellationToken);
    });

    private async Task CompletePairingAsync(MobileConnectionSettings settings, LumiRemoteClient client,
        RemotePairResponse response, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!response.Ok || string.IsNullOrEmpty(response.Token))
            throw new InvalidOperationException(response.Error ?? Strings.Get("PairingFailed"));
        // An expired grant isn't a revocation. Keep the previous pairing and offline copy
        // until the user confirms replacement and the PC actually accepts the invitation.
        if (ReplaceTarget is { } previous)
        {
            if (Session is { } session && previous.BaseUrl == session.Client.BaseUrl)
                await session.ForgetPcLocallyCommand.ExecuteAsync(null);
            else
                await ForgetSavedAsync(previous);
        }
        settings.Token = response.Token;
        settings.HostId = response.HostId;
        if (response.HostName.Length > 0)
            settings.HostName = response.HostName;
        await ActivateAsync(settings, cancellationToken, client);
    }

    /// <summary>Stops pairing with a computer, whatever is still on its way, or removing one.</summary>
    [RelayCommand]
    private void Cancel()
    {
        if (ReplaceTarget is not null)
        {
            IsOpen = false;
            return;
        }
        CancelAction();
        Back();
    }

    /// <summary>Returns to the list. A request already on the other computer is withdrawn.</summary>
    private void Back()
    {
        if (_pairing is { } pending)
        {
            _pairing = null;
            if (Approval.IsWaiting)
                Approval.UseCode();
            else
                _ = pending.Client.DisposeAsync();
        }
        Error = null;
        Code = "";
        PairTarget = null;
        ForgetTarget = null;
        ReplaceTarget = null;
        QrTarget = null;
    }

    protected override void Reset()
    {
        _invitation = null;
        OnPropertyChanged(nameof(ShowAddressEntry));
        Back();
    }

    /// <summary>An Android setup link or QR for another computer, which the user still has to confirm.</summary>
    internal void OpenAddress(MobileConnectionLaunchRequest request)
    {
        Open();
        if (IsBusy)
            return;
        Reset();
        _invitation = request;
        OnPropertyChanged(nameof(ShowAddressEntry));
        if (!IsDesktop && RemoteTunnelSignIn.IsOrigin(request.BaseUrl))
        {
            SelectNetwork(RemoteNetwork.DevTunnel);
            if (request.Invitation is not null)
                ReplaceTarget = SavedComputers.FirstOrDefault(pc => pc.BaseUrl == request.BaseUrl);
        }
        ShowAddress = true;
        Address = request.BaseUrl;
        if (!IsOnNetwork(Address))
            Error = WrongNetworkMessage;
    }

    [RelayCommand]
    private void SelectNetwork(RemoteNetwork network)
    {
        if (!CanChooseNetwork || Session is null || IsBusy || network == Network)
            return;
        Session.SetDiscoveryNetwork(network);
        Address = _invitation?.BaseUrl ?? "";
        Error = null;
        RefreshCommand.Execute(null);
    }

    [RelayCommand]
    private Task SignInAsync() => RunAsync(async cancellationToken =>
    {
        await _store.SignInAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (Session is { IsGatewaySignInRequired: true } session)
            await session.RetryConnectionCommand.ExecuteAsync(null);
        await RefreshCommand.ExecuteAsync(null);
    });

    // ── Forgetting ──────────────────────────────────────────────────────────────────────────

    protected override void AskForget(HubRow row) => ForgetTarget = row.Computer;

    [RelayCommand]
    private Task ForgetAsync() => RunAsync(async _ =>
    {
        if (ForgetTarget is not { } target || target.BaseUrl == Session?.Client.BaseUrl)
            return;
        await ForgetSavedAsync(target);
        Back();
        ShowRows();
    });

    private async Task ForgetSavedAsync(RemoteComputer target)
    {
        await _store.ForgetAsync(target);
        // The session in use saves this list with its own settings, and must not bring the computer back.
        _sessionSettings?.Load().OtherComputers?.RemoveAll(other => other.BaseUrl == target.BaseUrl);
        _parked.Remove(target.BaseUrl);
    }

    /// <summary>The computer in use no longer accepts this device.</summary>
    internal async Task OnRevokedAsync(MobileShellViewModel shell, RemoteComputer target)
    {
        if (Session != shell || IsDisposed)
            return;
        _parked.Remove(target.BaseUrl);
        Open();
        Error = Strings.Get("NoLongerPaired");
        try
        {
            await _store.ForgetAsync(target);
            ShowRows();
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            Error = Describe(ex);
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        Back();
        _parked.Clear();
        if (Session is not null)
            await Session.DisposeAsync();
    }
}
