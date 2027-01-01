using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lumi.Localization;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;

namespace Lumi.Services.Remote;

/// <summary>
/// Reaches another of the user's computers through its private tunnel. This PC proves to Microsoft that it belongs
/// to the tunnel's owner, which is separate from being paired with the Lumi behind it.
/// </summary>
internal sealed class HubDevTunnel : DelegatingHandler
{
    internal sealed record Grant(RemoteTunnelAccess Access, Func<CancellationToken, Task> VerifyOwner);

    /// <summary>One window's recent, connect-only grants. Neither a Lumi pairing nor a client is shared.</summary>
    internal sealed class RecentGrants(TimeProvider? time = null)
    {
        private const int Limit = 8;
        private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
        private readonly TimeProvider _time = time ?? TimeProvider.System;
        private readonly Dictionary<string, (Grant Grant, long Issued)> _grants = new(StringComparer.Ordinal);

        internal void Remember(string origin, Grant grant)
        {
            lock (_grants)
            {
                _grants[origin] = (grant, _time.GetTimestamp());
                if (_grants.Count > Limit)
                    _grants.Remove(_grants.MinBy(pair => pair.Value.Issued).Key);
            }
        }

        internal Grant? Find(string origin)
        {
            lock (_grants)
            {
                if (_grants.TryGetValue(origin, out var saved) && _time.GetElapsedTime(saved.Issued) < Lifetime)
                    return saved.Grant;
                _grants.Remove(origin);
                return null;
            }
        }

        internal void Forget(string origin)
        {
            lock (_grants)
                _grants.Remove(origin);
        }
    }

    internal RecentGrants? Recent { get; init; }
    private readonly string _origin;
    private readonly Func<CancellationToken, Task<Grant>> _issue;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Grant? _grant;

    internal HubDevTunnel(string origin, Func<CancellationToken, Task<Grant>> issue, HttpMessageHandler inner)
        : base(inner)
    {
        _origin = origin;
        _issue = issue;
    }

    /// <summary>The tunnel CLI and the Microsoft account it is signed in with, without installing it or signing in.</summary>
    private static async Task<(Func<string[], CancellationToken, Task<string>> Run, (string Username, string ObjectId, string TenantId) Owner)>
        OpenCliAsync(CancellationToken ct)
    {
        if (await RemoteDevTunnelCli.EnsureAvailableAsync(_ => Task.FromResult(false), _ => { }, ct).ConfigureAwait(false) is { } cli)
        {
            Task<string> Run(string[] args, CancellationToken token) => RemoteDevTunnelCli.RunAsync(cli, args, token);
            if (await RemoteDevTunnelHost.EnsureMicrosoftIdentityAsync(Run, () => { }, ct).ConfigureAwait(false) is { } owner)
                return (Run, owner);
        }
        throw new RemoteGatewaySignInException(Loc.Get("Remote_DevTunnelSignInRequired"));
    }

    internal static async Task SignInAsync(CancellationToken ct)
    {
        var cli = await RemoteDevTunnelCli.EnsureAvailableAsync(_ => Task.FromResult(true), _ => { }, ct)
            ?? throw new InvalidOperationException(Loc.Get("Remote_DevTunnelInstall"));
        Task<string> Run(string[] args, CancellationToken token) => RemoteDevTunnelCli.RunAsync(cli, args, token);
        if (await RemoteDevTunnelHost.EnsureMicrosoftIdentityAsync(Run, () => { }, ct) is null)
            await RemoteDevTunnelHost.EnsureMicrosoftIdentityAsync(Run, () => { }, ct, signIn: true);
    }

    internal static async Task<List<RemoteComputer>> DiscoverAsync(string? localId, string[] savedOrigins,
        List<RemoteComputer> answers, CancellationToken ct, RecentGrants? recent)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RemoteProtocol.TunnelDiscoveryDeadline);
        try
        {
            var (run, owner) = await OpenCliAsync(deadline.Token).ConfigureAwait(false);
            var json = await run(["list", "--json"], deadline.Token).ConfigureAwait(false);
            return await ProbeAsync(json, localId, savedOrigins, FindAsync, deadline.Token, ct, answers).ConfigureAwait(false);

            async Task<RemoteComputer?> FindAsync(string id, bool listed, CancellationToken token)
            {
                // A saved computer can still answer at its own route when the global list lags.
                // Confirm it's still a Lumi tunnel before the usual owner, access and live hello checks.
                if (!listed)
                    await RemoteDevTunnelHost.CheckProfileAsync(id, run, token).ConfigureAwait(false);
                var (port, access) = await RemoteDevTunnelHost.GetConnectAccessAsync(id, null, owner, run, token)
                    .ConfigureAwait(false);
                var parts = id.Split('.');
                var origin = FormattableString.Invariant($"https://{parts[0]}-{port}.{parts[1]}.devtunnels.ms");
                var grant = new Grant(access, verify => RemoteDevTunnelHost.RequireSameIdentityAsync(run, owner, verify));
                var transport = new HubDevTunnel(origin, _ => Task.FromResult(grant), CreateTransport());
                var computer = await HubDiscovery.FindComputerAsync(origin, transport, token, RemoteNetwork.DevTunnel).ConfigureAwait(false);
                if (computer is not null && !token.IsCancellationRequested)
                    recent?.Remember(origin, grant);
                return computer;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(Loc.Get("Remote_DevTunnelTimeout"));
        }
    }

    internal static async Task<List<RemoteComputer>> ProbeAsync(string json, string? localId, string[] savedOrigins,
        Func<string, bool, CancellationToken, Task<RemoteComputer?>> probe, CancellationToken deadline, CancellationToken ct,
        List<RemoteComputer>? answers = null)
    {
        var results = answers ?? [];
        var candidates = CandidateTunnels(json, localId, savedOrigins).DistinctBy(candidate => candidate.Id);
        var options = new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = deadline };
        var attempted = 0;
        var transientFailures = 0;
        try
        {
            await Parallel.ForEachAsync(candidates, options, async (candidate, token) =>
            {
                Interlocked.Increment(ref attempted);
                try
                {
                    if (await probe(candidate.Id, candidate.Listed, token).ConfigureAwait(false) is { } computer)
                        lock (results) results.Add(computer);
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException or JsonException
                    && ex is not RemoteDevTunnelCliException { RequiresSignIn: true }
                    && ex is not RemoteDevTunnelCliException { RequiresSignInReset: true })
                {
                    if (ex is RemoteDevTunnelCliException { CanRetry: true })
                        Interlocked.Increment(ref transientFailures);
                    Trace.TraceWarning("[Devices] Could not check a Dev Tunnel: {0}", ex.Message);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested && results.Count > 0)
        {
            Trace.TraceInformation("[Devices] Returning the computers that answered before the discovery deadline.");
        }
        if (attempted > 0 && transientFailures == attempted)
            throw new RemoteDevTunnelCliException(Loc.Get("Discover_ServersError", Loc.Get("Remote_TransportDevTunnelTitle")));
        return results.OrderBy(c => c.HostName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    internal static IEnumerable<(string Id, bool Listed)> CandidateTunnels(string json, string? localId, string[] savedOrigins)
    {
        using var document = JsonDocument.Parse(json);
        var saved = savedOrigins.Select(origin => ParseOrigin(origin)?.Id).OfType<string>()
            .Where(id => IsPeer(id, localId)).ToHashSet(StringComparer.Ordinal);
        HashSet<string> possible = [];
        IEnumerable<JsonElement> entries = document.RootElement.TryGetProperty("tunnels", out var tunnels)
            ? tunnels.EnumerateArray() : [];
        // Check online hosts first, then saved routes, then other single-port tunnels.
        // Microsoft's host count can lag behind a working relay.
        foreach (var tunnel in entries)
        {
            if (tunnel.ValueKind != JsonValueKind.Object
                || !tunnel.TryGetProperty("tunnelId", out var value) || value.ValueKind != JsonValueKind.String
                || value.GetString() is not { } id || !RemoteDevTunnelHost.IsValidProfileTunnelId(id) || !id.Contains('.')
                || !tunnel.TryGetProperty("description", out var description) || description.ValueKind != JsonValueKind.String
                || !description.ValueEquals(RemoteDevTunnelHost.TunnelDescription)
                || !tunnel.TryGetProperty("hostConnections", out var connections)
                || connections.ValueKind != JsonValueKind.Number || !connections.TryGetInt32(out var count))
                continue;
            if (!IsPeer(id, localId))
                continue;

            if (count > 0)
            {
                saved.Remove(id);
                yield return (id, true);
            }
            else if (count == 0 && tunnel.TryGetProperty("portCount", out var ports)
                && ports.ValueKind == JsonValueKind.Number && ports.TryGetInt32(out var n) && n == 1)
                possible.Add(id);
        }
        foreach (var id in saved)
            yield return (id, possible.Contains(id));
        foreach (var id in possible)
            yield return (id, true);
    }

    private static bool IsPeer(string id, string? localId)
    {
        var baseId = id[..id.IndexOf('.')];
        return id != localId && baseId != localId
            && (Program.DevicePreviewTunnels.Length == 0 || Program.DevicePreviewTunnels.Contains(baseId));
    }

    private static (string Id, int Port)? ParseOrigin(string origin)
    {
        var match = Regex.Match(origin, @"\Ahttps://(lumi-[0-9a-f]{32})-([0-9]{1,5})\.([a-z0-9]+)\.devtunnels\.ms\z");
        if (!match.Success || !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
            return null;
        return (match.Groups[1].Value + "." + match.Groups[3].Value, port);
    }

    internal static HubDevTunnel Create(string origin, RecentGrants recent)
    {
        var (id, port) = ParseOrigin(origin) ?? throw new InvalidOperationException(Loc.Get("Remote_DevTunnelInvalidResponse"));
        return new HubDevTunnel(origin, async ct =>
        {
            var (run, owner) = await OpenCliAsync(ct).ConfigureAwait(false);
            var access = await RemoteDevTunnelHost.IssueConnectAccessAsync(id, port, owner, run, ct).ConfigureAwait(false);
            return new Grant(access, token => RemoteDevTunnelHost.RequireSameIdentityAsync(run, owner, token));
        }, CreateTransport()) { Recent = recent };
    }

    private static HttpClientHandler CreateTransport() => new()
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.GZip
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri;
        if (uri is { Scheme: "wss", AbsolutePath: RemoteProtocol.Routes.BrowserLive })
            uri = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps }.Uri;
        if (uri?.GetLeftPart(UriPartial.Authority) != _origin)
            throw new HttpRequestException(Loc.Get("Remote_DevTunnelInvalidResponse"));

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = _grant;
            var grant = current ?? Recent?.Find(_origin);
            if (grant is null || grant.Access.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1))
            {
                _grant = grant = await _issue(ct).ConfigureAwait(false);
                Recent?.Remember(_origin, grant);
            }
            else if (current is null || uri.AbsolutePath is RemoteProtocol.Routes.Events
                         or RemoteProtocol.Routes.Hello or RemoteProtocol.Routes.Pair or RemoteProtocol.Routes.BrowserTicket)
            {
                // The first request may be a page read. Check the owner before any reuse by a new client.
                await grant.VerifyOwner(ct).ConfigureAwait(false);
                if (current is null)
                    _grant = grant;
            }
            request.Headers.Add(RemoteTunnelSignIn.AuthorizationHeader, $"tunnel {grant.Access.Token}");
        }
        catch (RemoteDevTunnelCliException error) when (error.RequiresSignIn)
        {
            _grant = null;
            Recent?.Forget(_origin);
            throw new RemoteGatewaySignInException(error.Message);
        }
        finally { _gate.Release(); }

        var response = await base.SendAsync(request, ct).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and < 400 or 401 or 403
            && !response.Headers.Contains(RemoteProtocol.ServerResponseHeader))
        {
            response.Dispose();
            _grant = null;
            Recent?.Forget(_origin);
            throw new RemoteGatewaySignInException(Loc.Get("Remote_DevTunnelSignInRequired"));
        }
        return response;
    }
}
