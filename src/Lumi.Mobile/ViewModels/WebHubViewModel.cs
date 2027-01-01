using System.ComponentModel;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// The web app's picker. Every computer serves its own web app with its own pairing, so choosing one leaves this
/// page for that computer's, and nothing of this one goes along.
/// </summary>
public sealed class WebHubViewModel : HubPickerViewModel
{
    private readonly MobileShellViewModel _page;
    private readonly string _origin;

    private WebHubViewModel(MobileShellViewModel page, string origin)
    {
        (_page, _origin) = (page, origin);
        Network = CurrentNetwork;
        _page.PropertyChanged += OnSessionPropertyChanged;
    }

    /// <summary>The picker for a page served by a computer on one of the networks; null for any other.</summary>
    internal static WebHubViewModel? TryCreate(MobileShellViewModel page, string? origin) =>
        origin is not null && NetworkOf(origin) is not null ? new(page, origin) : null;

    public override string OpenLabel => Strings.Get("OpenLumi");
    public override string AddressHint => Strings.Get("HubWebAddress");
    protected override string WrongNetworkMessage => Strings.Get("HubWebAddress");
    protected override MobileShellViewModel CurrentSession => _page;
    protected override RemoteNetwork CurrentNetwork => NetworkOf(_origin)!.Value;
    protected override IEnumerable<RemoteComputer> SavedComputers => [];

    // A browser has no saved list. A failed refresh isn't an empty answer from the PC.
    protected override bool KeepDiscoveryOnError => IsDevTunnel && _page.IsPaired
        && _page.Client.State is not (RemoteLinkState.Unauthorized or RemoteLinkState.GatewaySignInRequired);

    protected override void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileShellViewModel.IsPaired) && !_page.IsPaired)
        {
            IsOpen = false;
            ResetDiscovery();
            ShowRows();
        }
        base.OnSessionPropertyChanged(sender, e);
    }

    // Another computer's loopback address leads nowhere, unless this page came from one: previews on one machine.
    protected override bool IsOnNetwork(string address) =>
        base.IsOnNetwork(address) && (!new Uri(address).IsLoopback || new Uri(_origin).IsLoopback);

    protected override async Task<List<RemoteComputer>> FindComputersAsync(CancellationToken cancellationToken)
    {
        if (_page.Client.State != RemoteLinkState.Connected)
            throw new InvalidOperationException(_page.ConnectionBannerText);
        var computers = await _page.Client.GetComputersAsync(cancellationToken);
        return [.. computers.Where(computer => computer.WebAppOrigin is not null)
            .Select(computer => new RemoteComputer(computer.HostName, computer.WebAppOrigin!))];
    }

    protected override Task OpenComputerAsync(RemoteComputer computer, CancellationToken cancellationToken)
    {
        _page.OpenWebComputer(computer.BaseUrl);
        IsOpen = false;
        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync()
    {
        _page.PropertyChanged -= OnSessionPropertyChanged;
        return base.DisposeAsync();
    }
}
