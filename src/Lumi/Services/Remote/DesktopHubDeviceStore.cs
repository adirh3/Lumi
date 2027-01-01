using System.Security.Cryptography;
using System.Text;
using Lumi.Localization;
using Lumi.Mobile.Services;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services.Byok;

namespace Lumi.Services.Remote;

/// <summary>This desktop's outgoing pairings: the computers in its settings, their tokens in the system's key store.</summary>
internal sealed class DesktopHubDeviceStore(DataStore store, ISecureKeyStore keys, Func<string?> ownInstance) : HubDeviceStore
{
    // An isolated profile (a test, a preview) never leaves a credential in the user's own key store.
    private readonly ISecureKeyStore _keys = DataStore.UsesIsolatedProfile && ReferenceEquals(keys, SecureKeyStoreFactory.Instance)
        ? new MemoryKeyStore() : keys;
    private readonly HubDevTunnel.RecentGrants _tunnels = new();
    internal HubDiscovery Discovery { get; set; } = new();

    private List<HubComputer> Saved => store.Data.Settings.HubComputers;
    public override bool IsDesktop => true;
    public override RemoteNetwork Network => store.Data.Settings.DeviceNetwork;
    public override IEnumerable<RemoteComputer> Computers => Saved.Select(c => new RemoteComputer(c.HostName, c.BaseUrl));
    public override string TunnelAction => Loc.Get("Hub_ConnectTunnel");

    private static string KeyOf(HubComputer pc) =>
        "Hub." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{pc.DeviceId}\n{pc.HostId}\n{pc.BaseUrl}")));

    public override async Task<MobileConnectionSettings> LoadAsync(RemoteComputer computer)
    {
        if (!_keys.IsSupported)
            throw new InvalidOperationException(Loc.Get("Hub_NeedsKeyStore"));
        var saved = Saved.Find(c => c.BaseUrl == computer.BaseUrl);
        var token = saved is null ? null : await _keys.GetAsync(KeyOf(saved));
        return new()
        {
            DeviceId = saved?.DeviceId ?? Guid.NewGuid().ToString("N"),
            DeviceName = store.Data.Settings.DeviceDisplayName,
            HostId = saved?.HostId,
            HostName = saved?.HostName ?? computer.HostName,
            BaseUrl = computer.BaseUrl,
            Token = token ?? "",
            SendWithEnter = store.Data.Settings.SendWithEnter,
            Language = store.Data.Settings.Language
        };
    }

    protected override void SavePreferences(MobileConnectionSettings settings)
    {
        var index = Saved.FindIndex(c => c.HostId == settings.HostId && c.BaseUrl == settings.BaseUrl && c.DeviceId == settings.DeviceId);
        if (index < 0 || string.IsNullOrWhiteSpace(settings.HostName) || Saved[index].HostName == settings.HostName)
            return;

        Saved[index] = Saved[index] with { HostName = settings.HostName };
        _ = store.SaveAsync();
    }

    public override async Task RememberAsync(MobileConnectionSettings settings)
    {
        if (settings.HostId is not { } hostId || hostId == Guid.Empty)
            throw new InvalidOperationException(Lumi.Mobile.Localization.ChatSessionStrings.Get("VersionMismatch"));
        var entry = new HubComputer(settings.HostName, settings.BaseUrl, settings.DeviceId, hostId);
        await _keys.SetAsync(KeyOf(entry), settings.Token);
        if (Saved.Contains(entry))
            return;
        Saved.RemoveAll(c => c.BaseUrl == settings.BaseUrl);
        Saved.Add(entry);
        await store.SaveAsync();
    }

    public override async Task ForgetAsync(RemoteComputer computer)
    {
        _tunnels.Forget(computer.BaseUrl);
        if (Saved.Find(c => c.BaseUrl == computer.BaseUrl) is not { } entry)
            return;
        await _keys.DeleteAsync(KeyOf(entry));
        Saved.Remove(entry);
        await store.SaveAsync();
    }

    public override LumiRemoteClient CreateClient(MobileConnectionSettings settings)
    {
        HttpMessageHandler? transport = settings.BaseUrl.EndsWith(".devtunnels.ms", StringComparison.Ordinal)
            ? HubDevTunnel.Create(settings.BaseUrl, _tunnels) : null;
        return new LumiRemoteClient(settings.DeviceId, settings.DeviceName, transport) { IsDesktop = true };
    }

    public override Task<List<RemoteComputer>> DiscoverAsync(LumiRemoteClient? connected, CancellationToken cancellationToken) =>
        Discovery.FindAsync(store.Data.Settings, ownInstance(), cancellationToken, recent: _tunnels);

    public override Task SignInAsync(CancellationToken cancellationToken) => HubDevTunnel.SignInAsync(cancellationToken);

    private sealed class MemoryKeyStore : ISecureKeyStore
    {
        private readonly Dictionary<string, string> _secrets = [];
        public bool IsSupported => true;
        public Task<string?> GetAsync(string key) => Task.FromResult(_secrets.GetValueOrDefault(key));

        public Task SetAsync(string key, string? secret)
        {
            if (string.IsNullOrEmpty(secret))
                return DeleteAsync(key);
            _secrets[key] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string key)
        {
            _secrets.Remove(key);
            return Task.CompletedTask;
        }
    }
}
