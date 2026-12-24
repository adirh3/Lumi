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

    internal static async Task<List<RemoteComputer>> DiscoverAsync(string? localId, CancellationToken ct)
    {
        var results = new List<RemoteComputer>();
        var (run, _) = await OpenCliAsync(ct).ConfigureAwait(false);
        var json = await run(["list", "--json"], ct).ConfigureAwait(false);
        foreach (var id in OnlineTunnels(json, localId))
        {
            using var ports = JsonDocument.Parse(await run(["port", "list", id, "--json"], ct).ConfigureAwait(false));
            if (!ports.RootElement.TryGetProperty("ports", out var entries) || entries.GetArrayLength() != 1
                || !entries[0].TryGetProperty("portNumber", out var port) || !port.TryGetInt32(out var number)
                || number is < 1 or > 65535)
                continue;
            var parts = id.Split('.');
            var origin = FormattableString.Invariant($"https://{parts[0]}-{number}.{parts[1]}.devtunnels.ms");
            var computer = await HubDiscovery.FindComputerAsync(origin, Create(origin), ct, RemoteNetwork.DevTunnel).ConfigureAwait(false);
            if (computer is not null)
                results.Add(computer);
        }
        return results;
    }

    internal static IEnumerable<string> OnlineTunnels(string json, string? localId)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("tunnels", out var tunnels))
            yield break;

        foreach (var tunnel in tunnels.EnumerateArray())
        {
            if (!tunnel.TryGetProperty("hostConnections", out var connections) || !connections.TryGetInt32(out var count) || count <= 0
                || !tunnel.TryGetProperty("tunnelId", out var value) || value.GetString() is not { } id
                || id == localId || !RemoteDevTunnelHost.IsValidProfileTunnelId(id) || !id.Contains('.')
                || !tunnel.TryGetProperty("description", out var description)
                || description.GetString() != RemoteDevTunnelHost.TunnelDescription)
                continue;
            yield return id;
        }
    }

    internal static HubDevTunnel Create(string origin)
    {
        var match = Regex.Match(origin, @"\Ahttps://(lumi-[0-9a-f]{32})-([0-9]{1,5})\.([a-z0-9]+)\.devtunnels\.ms\z");
        if (!match.Success || !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
            throw new InvalidOperationException(Loc.Get("Remote_DevTunnelInvalidResponse"));
        var id = match.Groups[1].Value + "." + match.Groups[3].Value;
        return new HubDevTunnel(origin, async ct =>
        {
            var (run, owner) = await OpenCliAsync(ct).ConfigureAwait(false);
            var access = await RemoteDevTunnelHost.IssueConnectAccessAsync(id, port, owner, run, ct).ConfigureAwait(false);
            return new Grant(access, token => RemoteDevTunnelHost.RequireSameIdentityAsync(run, owner, token));
        }, new HttpClientHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.GZip
        });
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri?.GetLeftPart(UriPartial.Authority) != _origin)
            throw new HttpRequestException(Loc.Get("Remote_DevTunnelInvalidResponse"));

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var grant = _grant;
            if (grant is null || grant.Access.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1))
                _grant = grant = await _issue(ct).ConfigureAwait(false);
            else if (request.RequestUri.AbsolutePath is RemoteProtocol.Routes.Events or RemoteProtocol.Routes.Hello or RemoteProtocol.Routes.Pair)
                await grant.VerifyOwner(ct).ConfigureAwait(false);
            request.Headers.Add(RemoteTunnelSignIn.AuthorizationHeader, $"tunnel {grant.Access.Token}");
        }
        catch (RemoteDevTunnelCliException error) when (error.RequiresSignIn)
        {
            _grant = null;
            throw new RemoteGatewaySignInException(error.Message);
        }
        finally { _gate.Release(); }

        var response = await base.SendAsync(request, ct).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and < 400 or 401 or 403
            && !response.Headers.Contains(RemoteProtocol.ServerResponseHeader))
        {
            response.Dispose();
            _grant = null;
            throw new RemoteGatewaySignInException(Loc.Get("Remote_DevTunnelSignInRequired"));
        }
        return response;
    }
}
