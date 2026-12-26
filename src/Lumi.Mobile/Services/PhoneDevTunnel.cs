using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Services;

/// <summary>Only the OS can open the user's browser and protect a credential at rest.</summary>
public interface IPhoneTunnelPlatform
{
    Task<string?> SignInAsync(string origin, string proof, CancellationToken cancellationToken);
    RemoteTunnelAccess? Read(string key);
    void Write(string key, RemoteTunnelAccess? access);
}

/// <summary>The app, the notification stream and notification replies share one grant per pairing.</summary>
public sealed class PhoneTunnelStore(IPhoneTunnelPlatform platform, TimeProvider? clock = null)
{
    private readonly Dictionary<string, Pairing> _pairings = [];
    internal DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    public HttpMessageHandler CreateHandler(HttpMessageHandler? transport = null) =>
        new PhoneDevTunnel(this, transport ?? LumiRemoteClient.CreateDefaultHandler());

    internal sealed class Pairing(string origin, string token, Task<RemoteTunnelAccess?> access)
    {
        public string Origin => origin;
        public string Token => token;
        public volatile Task<RemoteTunnelAccess?> Access = access;
        public DateTimeOffset RetryAfter;
    }

    private static string Key(string origin, string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(origin + "\n" + token)));

    internal Pairing Get(string origin, string token)
    {
        var key = Key(origin, token);
        lock (_pairings)
        {
            if (!_pairings.TryGetValue(key, out var pairing))
                _pairings[key] = pairing = new(origin, token, Task.Run(() => platform.Read(key)));
            return pairing;
        }
    }

    public void Forget(string origin, string token)
    {
        var key = Key(origin, token);
        lock (_pairings)
        {
            if (_pairings.Remove(key, out var pairing))
                pairing.Access = Task.FromResult<RemoteTunnelAccess?>(null);
            platform.Write(key, null);
        }
    }

    internal async Task<RemoteTunnelAccess> SignInAsync(string origin, string secret, CancellationToken ct)
    {
        if (!RemoteProtocol.IsPairingTicket(secret))
            throw new InvalidOperationException(Strings.Get("PairInvitationExpired"));
        var proof = RemoteTunnelSignIn.CreateProof(origin, secret, Now);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RemoteProtocol.PairingCodeLifetime);
        var reply = await platform.SignInAsync(origin, proof, deadline.Token).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        try
        {
            if (reply is not null && RemoteTunnelSignIn.Matches(origin, secret, proof, Now))
            {
                var access = RemoteTunnelSignIn.Open(reply, secret, proof);
                if (IsValid(access))
                    return access;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or InvalidDataException)
        {
            Trace.TraceWarning($"[Devices] Invalid Dev Tunnel sign-in reply ({ex.GetType().Name}).");
        }
        throw new RemoteGatewaySignInException(Strings.Get("TunnelFailed"));
    }

    internal bool IsValid(RemoteTunnelAccess? access) => access is { Token.Length: > 0 and <= 8192 }
        && access.ExpiresAt > Now && access.Token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal static RemoteGatewaySignInException SignInRequired() => new(Strings.Get("BrowserGatewaySignIn"));

    // A request that outlived a sign-in, another renewal or Forget must not replace its result.
    internal void Save(Pairing pairing, RemoteTunnelAccess? access, RemoteTunnelAccess? expected = null)
    {
        var key = Key(pairing.Origin, pairing.Token);
        lock (_pairings)
        {
            if (_pairings.GetValueOrDefault(key) != pairing
                || expected is not null && pairing.Access.Result != expected)
                return;
            pairing.Access = Task.FromResult(access);
            pairing.RetryAfter = default;
            platform.Write(key, access);
        }
    }

    internal bool TryBeginRenewal(Pairing pairing, RemoteTunnelAccess access)
    {
        var now = Now;
        if (access.ExpiresAt > now.AddHours(8) || access.ExpiresAt <= now)
            return false;
        lock (_pairings)
        {
            if (pairing.RetryAfter > now || pairing.Access.Result != access
                || _pairings.GetValueOrDefault(Key(pairing.Origin, pairing.Token)) != pairing)
                return false;
            pairing.RetryAfter = now.AddMinutes(5);
            return true;
        }
    }
}

/// <summary>
/// A native phone uses ordinary HTTP and SSE. Only requests to the selected private origin need
/// this extra header. Microsoft sign-in and Lumi pairing have independent lifetimes.
/// </summary>
internal sealed class PhoneDevTunnel(PhoneTunnelStore store, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private PhoneTunnelStore.Pairing? _pairing;
    private (string Origin, RemoteTunnelAccess Access)? _invited;

    internal bool IsPaired => _pairing is not null;

    internal void Configure(string origin, string? token)
    {
        _invited = null;
        _pairing = token is { Length: > 0 } && RemoteTunnelSignIn.IsOrigin(origin)
            ? store.Get(origin, token) : null;
    }

    internal async Task SignInAsync(string origin, string? invitation, CancellationToken ct)
    {
        if (!RemoteTunnelSignIn.IsOrigin(origin))
            throw new InvalidOperationException(Strings.Get("InvalidPcAddress"));
        if (_pairing is { } pairing && pairing.Origin == origin)
        {
            var access = await store.SignInAsync(origin, pairing.Token, ct).ConfigureAwait(false);
            if (_pairing == pairing)
                store.Save(pairing, access);
            return;
        }
        if (invitation is null || _pairing is not null)
            throw new InvalidOperationException(Strings.Get("PairInvitationExpired"));
        _invited = (origin, await store.SignInAsync(origin, invitation, ct).ConfigureAwait(false));
    }

    internal void Paired(string origin, string token)
    {
        if (_invited is not { } invited || invited.Origin != origin)
            return;
        _pairing = store.Get(origin, token);
        _invited = null;
        store.Save(_pairing, invited.Access);
    }

    internal void Forget()
    {
        if (_pairing is { } pairing)
            store.Forget(pairing.Origin, pairing.Token);
        _pairing = null;
        _invited = null;
    }

    internal async Task<RemoteTunnelAccess> AccessAsync(string origin, CancellationToken ct)
    {
        var access = _pairing is { } paired && paired.Origin == origin
            ? await paired.Access.WaitAsync(ct).ConfigureAwait(false)
            : _invited is { } invited && invited.Origin == origin ? invited.Access : null;
        return store.IsValid(access) ? access! : throw PhoneTunnelStore.SignInRequired();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        if (_pairing is null && !uri.IdnHost.EndsWith(".devtunnels.ms", StringComparison.Ordinal))
            return await base.SendAsync(request, ct).ConfigureAwait(false);

        var origin = uri.GetLeftPart(UriPartial.Authority);
        var pairing = _pairing;
        var access = await AccessAsync(origin, ct).ConfigureAwait(false);
        request.Headers.Add(RemoteTunnelSignIn.AuthorizationHeader, $"tunnel {access.Token}");
        request.Headers.Add("Origin", origin);
        var response = await base.SendAsync(request, ct).ConfigureAwait(false);
        if (!IsLumiResponse(response))
        {
            if ((int)response.StatusCode is >= 300 and < 400 or 401 or 403
                || response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType == "text/html")
            {
                response.Dispose();
                if (pairing is not null)
                    store.Save(pairing, null, access);
                throw PhoneTunnelStore.SignInRequired();
            }
            // A private gateway's 404 means no reachable host, not a missing chat or an old
            // desktop without /notifications. Keep both clients on their normal retry schedule.
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                response.Dispose();
                throw new HttpRequestException(Strings.Get("AddressNoAnswer"), null, HttpStatusCode.NotFound);
            }
        }
        if (response.IsSuccessStatusCode)
            MaintainAccess();
        return response;
    }

    private static bool IsLumiResponse(HttpResponseMessage response) =>
        response.Headers.TryGetValues(RemoteProtocol.ServerResponseHeader, out var values)
        && values.Contains(RemoteProtocol.ServerResponseValue, StringComparer.Ordinal);

    // Even a quiet phone receives pings. Use them instead of waking Android on a separate timer.
    internal void MaintainAccess()
    {
        if (_pairing is { Access: { IsCompletedSuccessfully: true, Result: { } access } } pairing
            && store.TryBeginRenewal(pairing, access))
            _ = RenewAsync(pairing, access);
    }

    private async Task RenewAsync(PhoneTunnelStore.Pairing pairing, RemoteTunnelAccess access)
    {
        try
        {
            using var timeout = new CancellationTokenSource(LumiRemoteClient.DefaultRequestDeadline);
            using var request = new HttpRequestMessage(HttpMethod.Post, pairing.Origin + RemoteProtocol.Routes.TunnelAccess);
            request.Headers.Add("Origin", pairing.Origin);
            request.Headers.Add(RemoteTunnelSignIn.AuthorizationHeader, $"tunnel {access.Token}");
            request.Headers.Add(RemoteProtocol.DeviceTokenHeader, pairing.Token);
            using var response = await base.SendAsync(request, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (!IsLumiResponse(response))
                throw new InvalidDataException();
            var json = await LumiRemoteClient.ReadLimitedStringAsync(response.Content,
                RemoteProtocol.MaxHandshakeJsonBytes, timeout.Token).ConfigureAwait(false);
            var next = JsonSerializer.Deserialize(json, RemoteJsonContext.Default.RemoteTunnelAccess);
            if (!store.IsValid(next) || next!.ExpiresAt <= access.ExpiresAt)
                throw new InvalidDataException();
            store.Save(pairing, next, access);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException
            or OperationCanceledException or ObjectDisposedException)
        {
            Trace.TraceWarning($"[Devices] Could not renew Dev Tunnel access ({ex.GetType().Name}); keeping the current grant.");
        }
    }
}
