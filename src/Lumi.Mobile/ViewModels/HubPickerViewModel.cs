using System.ComponentModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed record HubRow(RemoteComputer Computer, bool IsCurrent, bool IsSaved, string Detail)
{
    public string Name => Computer.HostName;
    public bool IsNew => !IsSaved && !IsCurrent;
    public bool CanForget => IsSaved && !IsCurrent;
}

/// <summary>
/// The user's computers on the network they chose for Devices. Choosing one depends on the client: the desktop
/// and Android apps switch to it in place (<see cref="HubViewModel"/>), and the web app opens that computer's own
/// page (<see cref="WebHubViewModel"/>).
/// </summary>
public abstract partial class HubPickerViewModel : ObservableObject, IAsyncDisposable
{
    private CancellationTokenSource? _discovery;
    private CancellationTokenSource? _operation;
    private IReadOnlyList<RemoteComputer> _found = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Picker))] private bool _isOpen;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty))] private bool _isSearching;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty))] private string? _discoveryIssue;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty))] private IReadOnlyList<HubRow> _rows = [];
    [ObservableProperty] private bool _showAddress;
    [ObservableProperty] private string _address = "";
    [ObservableProperty] private string? _error;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NetworkName), nameof(IsTailscale), nameof(IsLocalNetwork), nameof(IsDevTunnel), nameof(ShowAddressEntry))]
    private RemoteNetwork _network;

    /// <summary>The picker while it is open, so whatever shows it builds its view only then.</summary>
    public HubPickerViewModel? Picker => IsOpen ? this : null;
    public bool IsTailscale => Network == RemoteNetwork.Tailscale;
    public bool IsLocalNetwork => Network == RemoteNetwork.LocalNetwork;
    public bool IsDevTunnel => Network == RemoteNetwork.DevTunnel;
    public string NetworkName => Network switch
    {
        RemoteNetwork.LocalNetwork => Strings.Get("HubWifi"),
        RemoteNetwork.DevTunnel => "Microsoft Dev Tunnel",
        _ => Strings.Get("HubTailscale")
    };
    public bool IsEmpty => !IsSearching && DiscoveryIssue is null && Rows.All(row => row.IsCurrent && !row.IsSaved);

    /// <summary>What choosing a new computer does.</summary>
    public abstract string OpenLabel { get; }
    /// <summary>How to reach a computer that isn't listed.</summary>
    public abstract string? AddressHint { get; }
    public virtual bool ShowAddressEntry => true;

    protected bool IsDisposed { get; private set; }
    protected abstract MobileShellViewModel? CurrentSession { get; }
    protected abstract RemoteNetwork CurrentNetwork { get; }
    protected abstract IEnumerable<RemoteComputer> SavedComputers { get; }
    protected abstract string WrongNetworkMessage { get; }
    protected abstract Task<List<RemoteComputer>> FindComputersAsync(CancellationToken cancellationToken);
    protected abstract Task OpenComputerAsync(RemoteComputer computer, CancellationToken cancellationToken);

    /// <summary>Returns to the list when the picker opens or closes.</summary>
    protected virtual void Reset() => Error = null;

    [RelayCommand]
    public void Open()
    {
        if (!IsDisposed)
            IsOpen = true;
    }

    partial void OnIsOpenChanged(bool value)
    {
        CurrentSession?.NotifyComputerPickerChanged();
        _discovery?.Cancel();
        if (!value)
            CancelAction();
        Address = "";
        ShowAddress = false;
        Reset();
        if (value)
            _ = RefreshAsync();
    }

    /// <summary>Keeps the rows' names and connection state current while a session shows them.</summary>
    protected virtual void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsOpen && e.PropertyName is nameof(MobileShellViewModel.ConnectionStateLabel) or nameof(MobileShellViewModel.HostName))
            ShowRows();
    }

    protected void ShowRows()
    {
        var current = CurrentSession is { IsPaired: true, Client.BaseUrl: { Length: > 0 } address } session && IsOnNetwork(address)
            ? new RemoteComputer(session.HostName, address) : null;
        var saved = SavedComputers.Where(computer => IsOnNetwork(computer.BaseUrl)).ToArray();
        // A web page doesn't remember the computer it came from, but still lists it.
        var listed = current is null || saved.Any(computer => computer.BaseUrl == current.BaseUrl) ? saved : [current, .. saved];
        Rows = listed.Concat(_found).DistinctBy(computer => computer.BaseUrl, StringComparer.OrdinalIgnoreCase)
            .Select(computer =>
            {
                var isCurrent = computer.BaseUrl == CurrentSession?.Client.BaseUrl;
                return new HubRow(computer, isCurrent, saved.Contains(computer),
                    isCurrent ? CurrentSession!.ConnectionStateLabel : DescribeAddress(new Uri(computer.BaseUrl)));
            }).ToArray();
    }

    private string DescribeAddress(Uri address) =>
        IsDevTunnel ? NetworkName : IsTailscale ? $"{NetworkName} · {address.Authority}" : address.Authority;

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RefreshAsync()
    {
        _discovery?.Cancel();
        using var request = new CancellationTokenSource();
        _discovery = request;
        IsSearching = true;
        DiscoveryIssue = null;
        Network = CurrentNetwork;
        _found = [];
        ShowRows();
        try
        {
            var computers = await FindComputersAsync(request.Token);
            if (!request.IsCancellationRequested)
            {
                _found = computers.Where(computer => !string.IsNullOrWhiteSpace(computer.HostName) && IsOnNetwork(computer.BaseUrl))
                    .Select(computer => computer with { BaseUrl = OriginOf(computer.BaseUrl) }).ToArray();
                ShowRows();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            if (!request.IsCancellationRequested)
                DiscoveryIssue = Describe(ex);
        }
        finally
        {
            if (_discovery == request)
            {
                _discovery = null;
                IsSearching = false;
            }
        }
    }

    [RelayCommand]
    private Task ConnectAsync()
    {
        var address = Address.Trim().TrimEnd('/');
        // The link to a computer's web app names the computer too.
        if (address.EndsWith("/app", StringComparison.Ordinal))
            address = address[..^4];
        address = LumiRemoteClient.NormalizeBaseUrl(address);
        if (!IsOnNetwork(address))
        {
            Error = NetworkOf(address) is null ? Strings.Get("InvalidPcAddress") : WrongNetworkMessage;
            return Task.CompletedTask;
        }
        var origin = OriginOf(address);
        return ChooseAsync(Rows.FirstOrDefault(row => row.Computer.BaseUrl == origin)
            ?? new(new RemoteComputer(origin, origin), false, false, origin));
    }

    [RelayCommand]
    private Task ChooseAsync(HubRow row)
    {
        Open();
        if (row.Computer.BaseUrl == CurrentSession?.Client.BaseUrl)
        {
            IsOpen = false;
            return Task.CompletedTask;
        }
        return RunAsync(cancellationToken => IsOnNetwork(row.Computer.BaseUrl)
            ? OpenComputerAsync(row.Computer, cancellationToken)
            : throw new InvalidOperationException(WrongNetworkMessage));
    }

    /// <summary>Asks before forgetting a saved computer. A client that saves none has nothing to ask.</summary>
    [RelayCommand]
    protected virtual void AskForget(HubRow row) { }

    /// <summary>Runs one action at a time. A failure shows in the picker; closing it cancels the action.</summary>
    protected async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (IsDisposed || IsBusy)
            return;
        Error = null;
        IsBusy = true;
        using var request = new CancellationTokenSource();
        _operation = request;
        try
        {
            await action(request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            if (!request.IsCancellationRequested)
            {
                Open();
                Error = Describe(ex);
            }
        }
        finally
        {
            _operation = null;
            IsBusy = false;
        }
    }

    protected void CancelAction() => _operation?.Cancel();

    protected static string Describe(Exception error) =>
        error is OperationCanceledException ? Strings.Get("AddressTimeout") : error.Message;

    protected static bool IsConnectionError(Exception error) =>
        error is IOException or HttpRequestException or System.Net.Sockets.SocketException
            or UnauthorizedAccessException or InvalidOperationException or TimeoutException or PlatformNotSupportedException
            or OperationCanceledException or Win32Exception or FormatException
            or System.Text.Json.JsonException;

    protected virtual bool IsOnNetwork(string address) => NetworkOf(address) == Network;

    private static string OriginOf(string address) => new Uri(address).GetLeftPart(UriPartial.Authority);

    /// <summary>
    /// The network a computer's address belongs to, or null when it isn't an address of a computer on one of them.
    /// Loopback counts as Tailscale, which is how several Lumis on one machine try Devices.
    /// </summary>
    internal static RemoteNetwork? NetworkOf(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Port <= 0
            || uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" || uri.Fragment.Length != 0)
            return null;
        if (uri.IsLoopback)
            return RemoteNetwork.Tailscale;
        if (uri.HostNameType == UriHostNameType.Dns)
            return uri.Scheme != Uri.UriSchemeHttps ? null
                : uri.IdnHost.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase) ? RemoteNetwork.Tailscale
                : uri.IsDefaultPort && uri.IdnHost.EndsWith(".devtunnels.ms", StringComparison.OrdinalIgnoreCase) ? RemoteNetwork.DevTunnel
                : null;
        if (!IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip))
            return null;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (RemoteProtocol.IsTailscaleAddress(ip))
            return RemoteNetwork.Tailscale;
        return ip.IsIPv6UniqueLocal || ip.IsIPv6LinkLocal ||
            ip.GetAddressBytes() is [10, _, _, _] or [192, 168, _, _] or [172, >= 16 and <= 31, _, _] or [169, 254, _, _]
            ? RemoteNetwork.LocalNetwork : null;
    }

    public virtual ValueTask DisposeAsync()
    {
        IsDisposed = true;
        _discovery?.Cancel();
        CancelAction();
        return default;
    }
}
