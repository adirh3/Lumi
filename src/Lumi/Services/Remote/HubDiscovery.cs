using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Mobile.Services;
using Lumi.Models;
using Lumi.Remote.Protocol;

namespace Lumi.Services.Remote;

/// <summary>Finds the user's other available computers on the network chosen for Devices.</summary>
internal sealed class HubDiscovery(TimeProvider? clock = null)
{
    internal delegate Task<List<RemoteComputer>> DiscoverTunnels(string? localId, List<RemoteComputer> answers, CancellationToken ct);

    private readonly object _gate = new();
    private TunnelSearch? _search;

    private sealed class TunnelSearch
    {
        public readonly string? LocalId;
        public readonly string? Instance;
        public readonly CancellationTokenSource Lifetime = new();
        public readonly List<RemoteComputer> Answers = [];
        public readonly Task<List<RemoteComputer>> Completion;
        public int Readers;

        public TunnelSearch(string? localId, string? instance, DiscoverTunnels discover)
        {
            (LocalId, Instance) = (localId, instance);
            Completion = discover(localId, Answers, Lifetime.Token);
        }
    }

    /// <param name="ownInstance">The server running here, which is never one of the others.</param>
    public async Task<List<RemoteComputer>> FindAsync(UserSettings settings, string? ownInstance, CancellationToken ct,
        bool shortWait = false, HubDevTunnel.RecentGrants? recent = null)
    {
        // An isolated profile (a test, a harness) stays off the user's network, unless it is a Devices preview
        // that was told where the other previews listen.
        var network = settings.DeviceNetwork;
        if (!settings.HubEnabled || DataStore.UsesIsolatedProfile && network switch
            {
                RemoteNetwork.Tailscale => Program.DevicePreviewPorts.Length == 0,
                RemoteNetwork.DevTunnel => Program.DevicePreviewTunnels.Length == 0,
                _ => true
            })
            return [];

        return network switch
        {
            RemoteNetwork.DevTunnel => await FindTunnelsAsync(settings.RemoteDevTunnelId, ownInstance, shortWait, Search, ct)
                .ConfigureAwait(false),
            RemoteNetwork.LocalNetwork => await LumiDiscoveryClient.FindComputersAsync(ownInstance, ct).ConfigureAwait(false),
            _ => await FindTailscaleComputersAsync(ownInstance, ct).ConfigureAwait(false)
        };

        async Task<List<RemoteComputer>> Search(string? localId, List<RemoteComputer> answers, CancellationToken token)
        {
            // The window owns the mutable pairing list. Only its addresses are discovery candidates.
            var saved = await Dispatcher.UIThread.InvokeAsync(() => settings.HubComputers.Select(pc => pc.BaseUrl).ToArray(),
                DispatcherPriority.Normal, token);
            return await HubDevTunnel.DiscoverAsync(localId, saved, answers, token, recent).ConfigureAwait(false);
        }
    }

    // The desktop and its phones look at one scan. Closing a picker stops only its own wait;
    // a refresh after the scan finishes always checks the account and its computers again.
    internal async Task<List<RemoteComputer>> FindTunnelsAsync(string? localId, string? instance, bool shortWait,
        DiscoverTunnels discover, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        TunnelSearch search;
        lock (_gate)
        {
            if (_search is null || _search.Completion.IsCompleted || _search.LocalId != localId || _search.Instance != instance)
                _search = new TunnelSearch(localId, instance, discover);
            search = _search;
            search.Readers++;
        }
        try
        {
            // Older phones have a 20-second HTTP deadline, including the relay.
            return shortWait
                ? await search.Completion.WaitAsync(TimeSpan.FromSeconds(16), clock ?? TimeProvider.System, ct).ConfigureAwait(false)
                : await search.Completion.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (TimeoutException) when (shortWait && !search.Completion.IsCompleted)
        {
            lock (search.Answers)
                return search.Answers.Count > 0
                    ? search.Answers.OrderBy(c => c.HostName, StringComparer.CurrentCultureIgnoreCase).ToList()
                    : throw new TimeoutException(Loc.Get("Remote_DevTunnelTimeout"));
        }
        finally
        {
            bool last;
            lock (_gate)
            {
                last = --search.Readers == 0;
                if (last && ReferenceEquals(_search, search))
                    _search = null;
            }
            if (last)
            {
                search.Lifetime.Cancel();
                search.Lifetime.Dispose();
            }
        }
    }

    private static async Task<List<RemoteComputer>> FindTailscaleComputersAsync(string? ownInstance, CancellationToken ct)
    {
        string[]? addresses = null;
        try
        {
            var status = await RemoteTailscaleServe.ReadCliAsync(["status", "--json"], ct).ConfigureAwait(false);
            addresses = TailscalePeers(status, Program.DevicePreviewPorts);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is Win32Exception or IOException or InvalidOperationException or JsonException or OperationCanceledException)
        {
            Trace.TraceInformation("[Devices] Tailscale discovery unavailable: {0}", ex.Message);
        }
        if (addresses is null)
            throw new InvalidOperationException(Loc.Get("Remote_TailscaleHttpsVerifyFailed"));

        var found = new List<RemoteComputer>();
        await Parallel.ForEachAsync(addresses, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (address, token) =>
            {
                if (await FindComputerAsync(address, null, token, ownInstance: ownInstance).ConfigureAwait(false) is { } computer)
                    lock (found) found.Add(computer);
            }).ConfigureAwait(false);
        return found.OrderBy(c => c.HostName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// Where Lumi may answer on the tailnet's online computers; null when Tailscale isn't running. Devices previews
    /// use ports of their own and can share this machine, which is never its own peer.
    /// </summary>
    internal static string[]? TailscalePeers(string json, params int[] previewPorts)
    {
        using var document = JsonDocument.Parse(json);
        var status = document.RootElement;
        if (!status.TryGetProperty("BackendState", out var state) || state.GetString() != "Running")
            return null;

        List<JsonElement> computers = [];
        if (status.TryGetProperty("Peer", out var peers) && peers.ValueKind == JsonValueKind.Object)
            computers.AddRange(peers.EnumerateObject().Select(peer => peer.Value));
        if (previewPorts.Length > 0 && status.TryGetProperty("Self", out var self))
            computers.Add(self);

        int[] ports = previewPorts.Length > 0 ? previewPorts : [RemoteProtocol.DefaultPort];
        return computers.Select(OnlineAddress).OfType<IPAddress>()
            .SelectMany(_ => ports, (address, port) => $"http://{address}:{port}").Distinct().ToArray();
    }

    private static IPAddress? OnlineAddress(JsonElement computer)
    {
        if (!computer.TryGetProperty("Online", out var online) || online.ValueKind != JsonValueKind.True
            || computer.TryGetProperty("OS", out var os) && os.GetString() is "android" or "iOS"
            || !computer.TryGetProperty("TailscaleIPs", out var addresses) || addresses.ValueKind != JsonValueKind.Array)
            return null;
        return addresses.EnumerateArray()
            .Select(value => IPAddress.TryParse(value.GetString(), out var address) ? address : null)
            .FirstOrDefault(address => address is { AddressFamily: AddressFamily.InterNetwork }
                && RemoteProtocol.IsTailscaleAddress(address));
    }

    /// <summary>The Lumi answering at an address, if it is another one that is available on this network.</summary>
    internal static async Task<RemoteComputer?> FindComputerAsync(string address, HttpMessageHandler? transport,
        CancellationToken ct, RemoteNetwork network = RemoteNetwork.Tailscale, string? ownInstance = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(transport is null ? 2 : 4));
        await using var client = new LumiRemoteClient("hub-discovery", "Lumi", transport);
        try
        {
            var hello = await client.HelloAsync(address, timeout.Token).ConfigureAwait(false);
            return hello is { HostName.Length: > 0 } && client.SupportsDevices
                && hello.DiscoveryNetwork == network && hello.InstanceId != ownInstance
                ? new(hello.HostName, address) { WebAppOrigin = hello.WebAppOrigin } : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
