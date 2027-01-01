using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class DiscoveredHostViewModel : ObservableObject
{
    public required string HostName { get; init; }

    public required string UserName { get; init; }

    public required string BaseUrl { get; init; }

    public string Subtitle => string.IsNullOrWhiteSpace(UserName) ? BaseUrl : $"{UserName} · {BaseUrl}";
}

/// <summary>Steps of the onboarding flow, in order.</summary>
public enum ConnectStep
{
    FindPc,
    EnterCode,
    Connecting
}

/// <summary>
/// Discovery → pairing → connected. Kept deliberately linear: one decision per screen so the whole
/// flow works one-handed on a compact phone.
/// </summary>
public sealed partial class ConnectViewModel : ObservableObject
{
    private readonly LumiRemoteClient _client;
    private readonly ILumiDiscoveryClient _discovery;
    private readonly Func<string, string, Task> _onPaired;
    private readonly string? _fixedBaseUrl;
    private readonly string _fixedEndpointName;
    private CancellationTokenSource? _searchCts;
    private MobileConnectionLaunchRequest? _invitation;

    [ObservableProperty] private ConnectStep _step = ConnectStep.FindPc;
    [ObservableProperty] private bool _isSearching;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsTunnelAddress), nameof(ContinueLabel), nameof(NetworkAdvice))]
    private string _manualAddress = "";
    [ObservableProperty] private string _pairingCode = "";
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private string? _statusText;
    [ObservableProperty] private DiscoveredHostViewModel? _selectedHost;
    [ObservableProperty] private string _targetHostName = "";
    [ObservableProperty] private bool _allowInsecureLanDiscovery;
    [ObservableProperty] private bool _canRequestApproval;
    public PairingApprovalViewModel Approval { get; } = new();

    public ConnectViewModel(
        LumiRemoteClient client,
        ILumiDiscoveryClient discovery,
        Func<string, string, Task> onPaired,
        IMobileHostEnvironment? hostEnvironment = null)
    {
        _client = client;
        _discovery = discovery;
        _onPaired = onPaired;
        hostEnvironment ??= MobilePlatformServices.HostEnvironment;
        _fixedBaseUrl = hostEnvironment.HasFixedEndpoint
            ? hostEnvironment.FixedBaseUrl
            : null;
        _fixedEndpointName = hostEnvironment.FixedEndpointName;
    }

    public ObservableCollection<DiscoveredHostViewModel> Hosts { get; } = [];

    public bool HasHosts => Hosts.Count > 0;

    public bool IsFindStep => Step == ConnectStep.FindPc;

    public bool IsCodeStep => Step == ConnectStep.EnterCode;

    public bool IsBusy => Step == ConnectStep.Connecting;

    public bool CanSubmitCode => PairingCode.Length == 6;

    public bool HasFixedEndpoint => _fixedBaseUrl is { Length: > 0 };

    public bool CanChooseDifferentPc => !HasFixedEndpoint;

    public bool IsTunnelAddress => !HasFixedEndpoint && RemoteTunnelSignIn.IsOrigin(ManualAddress.Trim().TrimEnd('/'));
    private bool HasTunnelInvitation => IsTunnelAddress && _invitation is { Invitation: not null }
        && _invitation.BaseUrl == ManualAddress.Trim().TrimEnd('/');
    public string ContinueLabel => Strings.Get(HasTunnelInvitation ? "TunnelSignIn" : "Continue");
    public string NetworkAdvice => Strings.Get(HasTunnelInvitation ? "TunnelConfirm"
        : IsTunnelAddress ? "TunnelScan" : "PhoneNetworkAdvice");

    public string PairActionText => Strings.Get(HasFixedEndpoint ? "ConnectWebApp" : "ConnectPhone");

    private string _targetBaseUrl = "";

    partial void OnStepChanged(ConnectStep value)
    {
        OnPropertyChanged(nameof(IsFindStep));
        OnPropertyChanged(nameof(IsCodeStep));
        OnPropertyChanged(nameof(IsBusy));
    }

    public Task InitializeAsync()
    {
        if (Step != ConnectStep.FindPc)
            return Task.CompletedTask;
        return HasFixedEndpoint
            ? BeginPairingAsync(_fixedBaseUrl!, _fixedEndpointName)
            : Task.CompletedTask;
    }

    public Task ApplyLaunchRequestAsync(MobileConnectionLaunchRequest request)
    {
        if (IsBusy || Approval.IsWaiting)
            return Task.CompletedTask;
        ErrorText = null;
        SetInvitation(request);
        ManualAddress = request.BaseUrl;
        Step = ConnectStep.FindPc;
        StatusText = IsTunnelAddress ? null : RequiresTrustedAddressConfirmation(request.BaseUrl)
            ? Strings.Get("AddressReadyTrust")
            : Strings.Get("AddressReady");
        return Task.CompletedTask;
    }

    private void SetInvitation(MobileConnectionLaunchRequest? request)
    {
        _invitation = request;
        OnPropertyChanged(nameof(ContinueLabel));
        OnPropertyChanged(nameof(NetworkAdvice));
    }

    // A web renderer can still fall back while the page boots. Claim its invitation only after hello.
    internal Func<string?>? TakeWebInvitation { private get; set; }

    partial void OnPairingCodeChanged(string value)
    {
        var digits = new string(value
            .Where(static character => character is >= '0' and <= '9')
            .Take(6)
            .ToArray());
        if (!string.Equals(digits, value, StringComparison.Ordinal))
        {
            PairingCode = digits;
            return;
        }

        OnPropertyChanged(nameof(CanSubmitCode));
    }

    partial void OnAllowInsecureLanDiscoveryChanged(bool value)
    {
        if (value)
            return;

        _searchCts?.Cancel();
        Hosts.Clear();
        StatusText = null;
        OnPropertyChanged(nameof(HasHosts));
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        if (IsSearching)
            return;
        if (!AllowInsecureLanDiscovery)
        {
            ErrorText = Strings.Get("ConfirmLanSearch");
            return;
        }

        IsSearching = true;
        ErrorText = null;
        StatusText = Strings.Get("LookingForLumi");
        var searchCts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _searchCts, searchCts);
        previous?.Cancel();
        previous?.Dispose();

        try
        {
            var found = await _discovery.DiscoverAsync(
                TimeSpan.FromSeconds(2),
                searchCts.Token);
            if (!AllowInsecureLanDiscovery)
                return;

            Hosts.Clear();
            foreach (var beacon in found)
            {
                Hosts.Add(new DiscoveredHostViewModel
                {
                    HostName = beacon.HostName,
                    UserName = beacon.UserName,
                    BaseUrl = beacon.BaseUrl
                });
            }

            StatusText = Hosts.Count == 0
                ? Strings.Get("NoLumiFound")
                : null;
        }
        catch (OperationCanceledException) when (searchCts.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorText = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _searchCts, null, searchCts), searchCts))
                searchCts.Dispose();
            IsSearching = false;
            OnPropertyChanged(nameof(HasHosts));
        }
    }

    [RelayCommand]
    private Task ChooseHostAsync(DiscoveredHostViewModel? host)
    {
        if (host is null)
            return Task.CompletedTask;
        if (!AllowInsecureLanDiscovery && RequiresTrustedAddressConfirmation(host.BaseUrl))
        {
            ErrorText = Strings.Get("EnableLanBeforeContinuing");
            return Task.CompletedTask;
        }

        return BeginPairingAsync(host.BaseUrl, host.HostName);
    }

    [RelayCommand]
    private Task ConnectManuallyAsync()
    {
        var address = ManualAddress.Trim();
        var baseUrl = LumiRemoteClient.NormalizeBaseUrl(address);
        if (!AllowInsecureLanDiscovery && RequiresTrustedAddressConfirmation(baseUrl))
        {
            ErrorText = Strings.Get("DirectLanWarning");
            return Task.CompletedTask;
        }

        return address.Length == 0
            ? Task.CompletedTask
            : BeginPairingAsync(baseUrl, address);
    }

    internal static bool RequiresTrustedAddressConfirmation(string baseUrl)
    {
        if (RemoteTunnelSignIn.IsOrigin(baseUrl))
            return false;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
            return false;

        var host = uri.Host.Trim('[', ']');
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!IPAddress.TryParse(host, out var address))
            return true;

        return !IPAddress.IsLoopback(address) && !RemoteProtocol.IsTailscaleAddress(address);
    }

    private async Task BeginPairingAsync(string baseUrl, string displayName)
    {
        ErrorText = null;
        StatusText = Strings.Get("SayingHello");
        Step = ConnectStep.Connecting;

        try
        {
            if (!HasFixedEndpoint && RemoteTunnelSignIn.IsOrigin(baseUrl))
            {
                StatusText = Strings.Get("BrowserSignIn");
                await _client.SignInForPairingAsync(baseUrl, _invitation, CancellationToken.None);
                StatusText = Strings.Get("SayingHello");
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var hello = await _client.HelloAsync(baseUrl, timeout.Token);

            if (hello is null)
            {
                ErrorText = _client.State == RemoteLinkState.GatewaySignInRequired
                    ? _client.StateMessage : Strings.Get("AddressNoAnswer");
                Step = ConnectStep.FindPc;
                return;
            }

            if (!RemoteProtocol.IsCompatibleVersion(hello.ProtocolVersion)
                || !RemoteProtocol.HasRequiredCapabilities(hello.Capabilities))
            {
                ErrorText = Strings.Get("VersionMismatch");
                Step = ConnectStep.FindPc;
                return;
            }

            _targetBaseUrl = LumiRemoteClient.NormalizeBaseUrl(baseUrl);
            TargetHostName = string.IsNullOrWhiteSpace(hello.HostName) ? displayName : hello.HostName;

            var invitation = _invitation;
            if (_fixedBaseUrl == _targetBaseUrl && TakeWebInvitation?.Invoke() is { } webTicket)
                invitation = new(_targetBaseUrl, webTicket);

            if (hello.IsPaired)
            {
                StatusText = null;
                await _onPaired(_targetBaseUrl, TargetHostName);
                return;
            }

            StatusText = null;
            PairingCode = "";
            CanRequestApproval = _client.OffersPairingApproval(hello);
            SetInvitation(null);
            if (invitation?.BaseUrl == _targetBaseUrl && invitation.Invitation is { } ticket && CanRequestApproval)
            {
                await CompletePairingAsync(await _client.ExchangePairingAsync(
                    _targetBaseUrl, RemotePairMethod.Invitation, ticket, timeout.Token));
                return;
            }
            Step = ConnectStep.EnterCode;
            // Opening a normal web link isn't a request to interrupt the computer's owner.
            if (CanRequestApproval && !HasFixedEndpoint)
                await RequestApprovalAsync();
        }
        catch (UriFormatException)
        {
            ErrorText = Strings.Get("InvalidPcAddress");
            Step = ConnectStep.FindPc;
        }
        catch (OperationCanceledException)
        {
            ErrorText = Strings.Get("AddressTimeout");
            Step = ConnectStep.FindPc;
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            Step = ConnectStep.FindPc;
        }
    }

    [RelayCommand]
    private async Task RequestApprovalAsync()
    {
        if (!CanRequestApproval || !IsCodeStep || Approval.IsWaiting)
            return;

        ErrorText = null;
        var response = await Approval.RequestAsync(_client, _targetBaseUrl, TargetHostName);
        if (!IsCodeStep)
            return;
        if (response is null)
            UseCode();
        else
            await CompletePairingAsync(response);
    }

    [RelayCommand]
    private void UseCode()
    {
        ErrorText = null;
        CanRequestApproval = false;
    }

    [RelayCommand]
    private async Task SubmitCodeAsync()
    {
        if (!CanSubmitCode || Approval.IsWaiting)
            return;

        ErrorText = null;
        StatusText = Strings.Get("Pairing");
        Step = ConnectStep.Connecting;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await CompletePairingAsync(await _client.PairAsync(_targetBaseUrl, PairingCode.Trim(), timeout.Token));
        }
        catch (OperationCanceledException)
        {
            ErrorText = Strings.Get("PairingTimeout");
            Step = ConnectStep.EnterCode;
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            Step = ConnectStep.EnterCode;
        }
    }

    private async Task CompletePairingAsync(RemotePairResponse response)
    {
        if (!response.Ok || string.IsNullOrEmpty(response.Token))
        {
            ErrorText = response.Error ?? Strings.Get("PairingFailed");
            Step = ConnectStep.EnterCode;
            return;
        }

        Step = ConnectStep.Connecting;
        TargetHostName = string.IsNullOrWhiteSpace(response.HostName) ? TargetHostName : response.HostName;
        StatusText = null;
        try
        {
            await _onPaired(_targetBaseUrl, TargetHostName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorText = ex.Message;
            Step = ConnectStep.EnterCode;
        }
    }

    partial void OnErrorTextChanged(string? value)
    {
        if (!string.IsNullOrEmpty(value))
            StatusText = null;
    }

    internal void Reset()
    {
        Approval.UseCode();
        SetInvitation(null);
        _searchCts?.Cancel();
        Hosts.Clear();
        PairingCode = "";
        TargetHostName = "";
        ErrorText = null;
        StatusText = null;
        _targetBaseUrl = "";
        Step = ConnectStep.FindPc;
        OnPropertyChanged(nameof(HasHosts));
    }

    [RelayCommand]
    private void Back()
    {
        Approval.UseCode();
        ErrorText = null;
        StatusText = null;
        Step = ConnectStep.FindPc;
    }
}
