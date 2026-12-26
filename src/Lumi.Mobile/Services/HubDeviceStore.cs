using Lumi.Remote.Protocol;

namespace Lumi.Mobile.Services;

/// <summary>
/// The computers this device can switch to: the ones it is paired with, whose credentials its platform keeps, and
/// how it finds others. A computer that was only found never brings a credential.
/// </summary>
public abstract class HubDeviceStore
{
    public abstract bool IsDesktop { get; }
    public abstract RemoteNetwork Network { get; }
    /// <summary>What the button that prepares this device for Dev Tunnel says, where that is possible.</summary>
    public virtual string TunnelAction => "";
    public abstract IEnumerable<RemoteComputer> Computers { get; }
    public abstract Task<MobileConnectionSettings> LoadAsync(RemoteComputer computer);
    public abstract Task RememberAsync(MobileConnectionSettings settings);
    public abstract Task ForgetAsync(RemoteComputer computer);
    public abstract LumiRemoteClient CreateClient(MobileConnectionSettings settings);
    /// <param name="connected">The computer in use, when it is on this network: it may know the others.</param>
    public abstract Task<List<RemoteComputer>> DiscoverAsync(LumiRemoteClient? connected, CancellationToken cancellationToken);
    public virtual Task SignInAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    /// <summary>Keeps changes from the session in use. A desktop remembers only the paired computer's name.</summary>
    protected internal virtual void SavePreferences(MobileConnectionSettings settings) { }
    /// <summary>Where a phone keeps each computer's chats, last screen and drafts. A desktop stores none of them.</summary>
    internal virtual MobileSettingsStore? PhoneStorage => null;
}

/// <summary>The active entry stays in the original location used by Android's notification service.</summary>
internal sealed class PhoneHubDeviceStore(MobileSettingsStore store) : HubDeviceStore
{
    public override bool IsDesktop => false;
    internal override MobileSettingsStore PhoneStorage => store;
    public override RemoteNetwork Network => store.Load().DiscoveryNetwork;

    public override IEnumerable<RemoteComputer> Computers
    {
        get
        {
            var current = store.Load();
            if (current.Token.Length > 0)
                yield return new(current.HostName, current.BaseUrl);
            foreach (var other in current.OtherComputers ?? [])
                yield return new(other.HostName, other.BaseUrl);
        }
    }

    public override Task<MobileConnectionSettings> LoadAsync(RemoteComputer computer)
    {
        var settings = store.Load();
        if (settings.BaseUrl != computer.BaseUrl)
        {
            var others = settings.OtherComputers ??= [];
            var selected = others.Find(item => item.BaseUrl == computer.BaseUrl);
            if (selected is not null)
                others.Remove(selected);
            if (settings.Token.Length > 0)
                others.Add(new() { BaseUrl = settings.BaseUrl, HostName = settings.HostName, HostId = settings.HostId, Token = settings.Token });
            settings.BaseUrl = computer.BaseUrl;
            settings.HostName = computer.HostName;
            settings.HostId = selected?.HostId;
            settings.Token = selected?.Token ?? "";
        }
        return Task.FromResult(settings);
    }

    public override Task RememberAsync(MobileConnectionSettings settings)
    {
        store.SaveConnection(settings);
        return Task.CompletedTask;
    }

    public override async Task ForgetAsync(RemoteComputer computer)
    {
        var settings = store.Load();
        var other = settings.OtherComputers?.Find(item => item.BaseUrl == computer.BaseUrl);
        if (other is not null)
            settings.OtherComputers!.Remove(other);
        if (settings.BaseUrl == computer.BaseUrl)
        {
            settings.HostId = null;
            settings.BaseUrl = settings.HostName = settings.Token = "";
        }
        await RememberAsync(settings);
        // The session of the computer in use removes that one's chats itself.
        if (other is null)
            return;
        if (RemoteTunnelSignIn.IsOrigin(other.BaseUrl))
            MobilePlatformServices.PhoneTunnels?.Forget(other.BaseUrl, other.Token);
        LumiRemoteClient.DeletePictureFiles([other.Token]);
        await new PhoneCopy(store.PhoneCopyStore).ForgetAsync(kept: PhoneCopy.ScopesOf(settings));
    }

    protected internal override void SavePreferences(MobileConnectionSettings settings) => store.Save(settings);

    public override LumiRemoteClient CreateClient(MobileConnectionSettings settings) =>
        new(settings.DeviceId, settings.DeviceName);

    // Only a computer can list the user's tailnet or private tunnels.
    public override async Task<List<RemoteComputer>> DiscoverAsync(LumiRemoteClient? connected, CancellationToken cancellationToken)
    {
        var network = Network;
        if (network == RemoteNetwork.LocalNetwork)
            return await LumiDiscoveryClient.FindComputersAsync(null, cancellationToken);
        if (connected is not { State: RemoteLinkState.Connected })
            return [];

        if (network == RemoteNetwork.Tailscale)
            return await connected.GetComputersAsync(cancellationToken);
        if (network != RemoteNetwork.DevTunnel || connected.BaseUrl is not { } address || !RemoteTunnelSignIn.IsOrigin(address))
            return [];

        // The phone pairs with the exact HTTPS origin in the QR, not the desktop's management-ID alias.
        var computers = await connected.GetComputersAsync(cancellationToken);
        return [.. computers.Where(c => c.WebAppOrigin is { } origin && RemoteTunnelSignIn.IsOrigin(origin))
            .Select(c => new RemoteComputer(c.HostName, c.WebAppOrigin!))];
    }
}
