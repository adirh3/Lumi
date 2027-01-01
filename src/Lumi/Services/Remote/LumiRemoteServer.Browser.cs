using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;

namespace Lumi.Services.Remote;

public sealed partial class LumiRemoteServer
{
    private sealed record BrowserGrant(RemotePairedDevice Device, Guid ChatId, string? Origin, string Ticket, long Issued);

    // Both collections are protected by the same gate as pairing and revocation.
    private readonly Dictionary<string, BrowserGrant> _browserGrants = [];
    private readonly Dictionary<string, CancellationTokenSource> _liveBrowsers = [];

    internal async Task<bool> SetBrowserAccessAsync(string deviceId, DateTimeOffset pairedAt, bool allowed)
    {
        lock (_deviceAuthorizationGate)
        {
            if (!CanManageSecurityState || !_securityStateReady || allowed && !RemoteProjector.OffersLiveBrowser(_dataStore) ||
                !_dataStore.SetLiveBrowserAccess(deviceId, pairedAt, allowed))
                return false;
            if (!allowed)
                EndBrowserSessions(deviceId);
        }
        try
        {
            await _dataStore.SaveAsync().ConfigureAwait(false);
            StateChanged?.Invoke();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_deviceAuthorizationGate)
            {
                _dataStore.SetLiveBrowserAccess(deviceId, pairedAt, false);
                EndBrowserSessions(deviceId);
            }
            Trace.TraceWarning($"[Remote] Could not save live browser permission: {ex.Message}");
            return false;
        }
    }

    private void EndBrowserSessions(string? deviceId = null)
    {
        lock (_deviceAuthorizationGate)
        {
            if (deviceId is not null)
            {
                _browserGrants.Remove(deviceId);
                if (_liveBrowsers.Remove(deviceId, out var live))
                    live.Cancel();
                return;
            }
            _browserGrants.Clear();
            foreach (var session in _liveBrowsers.Values)
                session.Cancel();
            _liveBrowsers.Clear();
        }
    }

    private bool BrowserRouteAllowed(RemoteHttpRequest request, RemotePairedDevice device)
    {
        if (!IsRunning || !RemoteProjector.OffersLiveBrowser(_dataStore))
            return false;
        var origin = request.Header("Origin");
        if (_dataStore.Data.Settings.RemoteUseDevTunnel)
        {
            // A desktop connects natively through the tunnel's management alias, not its web origin.
            // Its upgrade must have the same absent Origin as its authenticated ticket request.
            return DevTunnelOrigin is { } tunnel && (origin is null
                ? device.IsComputer || request.Path == RemoteProtocol.Routes.BrowserDownload
                : string.Equals(origin, tunnel, StringComparison.OrdinalIgnoreCase));
        }
        if (origin is null)
            return true; // Native client on a verified route, not a browser.
        var host = request.Header("Host");
        return string.Equals(origin, "https://" + host, StringComparison.OrdinalIgnoreCase)
            || string.Equals(origin, "http://" + host, StringComparison.OrdinalIgnoreCase)
            || string.Equals(origin, _tailscaleServe.State.Origin, StringComparison.OrdinalIgnoreCase);
    }

    private bool DeviceCanBrowse(RemotePairedDevice device) =>
        IsDeviceAuthorizedLocked(device) &&
        _dataStore.SnapshotRemotePairedDevices().Any(d => d.DeviceId == device.DeviceId && d.AllowLiveBrowser);

#if WINDOWS
    private BrowserService.LiveView? ResolveBrowser(RemoteHttpRequest request, RemotePairedDevice device)
    {
        if (!BrowserRouteAllowed(request, device) || !Guid.TryParse(request.QueryValue("chatId"), out var chatId))
            return null;
        lock (_deviceAuthorizationGate)
            if (!DeviceCanBrowse(device))
                return null;
        return RemoteProjector.ResolveChatOwner(_main, chatId)?.GetBrowserServiceForChat(chatId)?.GetLiveView(device);
    }
#endif

    private async Task<CancellationToken?> BrowserUploadLifetimeAsync(
        RemoteHttpRequest request, RemotePairedDevice device, string field)
    {
#if WINDOWS
        if (Guid.TryParse(field, out var id))
            return await Dispatcher.UIThread.InvokeAsync(() => ResolveBrowser(request, device)?.UploadLifetime(id));
#else
        await Task.CompletedTask;
#endif
        return null;
    }

    private Task<bool> AttachBrowserFileAsync(RemoteHttpRequest request, RemotePairedDevice device, string field, string path)
    {
#if WINDOWS
        if (Guid.TryParse(field, out var id))
            return Dispatcher.UIThread.InvokeAsync(() => ResolveBrowser(request, device)?.AttachFileAsync(id, path)
                ?? Task.FromResult(false));
#endif
        return Task.FromResult(false);
    }

    private async Task HandleBrowserDownloadAsync(RemoteHttpContext context, RemotePairedDevice device, CancellationToken token)
    {
#if WINDOWS
        if (context.Request.Method == "GET" && Guid.TryParse(context.Request.QueryValue("id"), out var id) &&
            await Dispatcher.UIThread.InvokeAsync(() => ResolveBrowser(context.Request, device)?.GetDownload(id)) is { } file)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, file.Token);
            if (File.Exists(file.Path) && !File.GetAttributes(file.Path).HasFlag(FileAttributes.ReparsePoint))
            {
                await using var source = File.OpenRead(file.Path);
                if (source.Length == file.Length && source.Length <= RemoteProtocol.MaxDownloadBytes)
                {
                    // This is an API read. The phone starts the actual download with the verified bytes.
                    await context.WriteStreamAsync(source, file.Length, "application/octet-stream",
                        new Dictionary<string, string>
                        {
                            ["Cache-Control"] = "no-store",
                            ["X-Content-Type-Options"] = "nosniff",
                            [RemoteProtocol.ServerResponseHeader] = RemoteProtocol.ServerResponseValue
                        }, linked.Token).ConfigureAwait(false);
                    return;
                }
            }
        }
#endif
        await WriteErrorAsync(context, 404, Loc.Remote_ChatNotFound, token);
    }

    private async Task HandleBrowserTicketAsync(RemoteHttpContext context, RemotePairedDevice device, CancellationToken token)
    {
        var request = context.Request;
        if (request.Method != "POST" || !Guid.TryParse(request.QueryValue("chatId"), out var chatId) || chatId == Guid.Empty)
        {
            await WriteErrorAsync(context, 400, Loc.Remote_ExplicitChatRequired, token);
            return;
        }
        bool allowed;
        lock (_deviceAuthorizationGate)
            allowed = BrowserRouteAllowed(request, device) && DeviceCanBrowse(device);
        var available = allowed && await Dispatcher.UIThread.InvokeAsync(() =>
            RemoteProjector.ResolveChatOwner(_main, chatId)?.GetBrowserServiceForChat(chatId) is not null);
        BrowserGrant? grant = null;
        lock (_deviceAuthorizationGate)
        {
            if (available && BrowserRouteAllowed(request, device) && DeviceCanBrowse(device))
            {
                grant = new BrowserGrant(device, chatId, request.Header("Origin"),
                    Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Environment.TickCount64);
                _browserGrants[device.DeviceId] = grant;
            }
        }
        var response = new RemoteBrowserTicket
        {
            Ticket = grant?.Ticket,
            Error = grant is not null ? null : allowed && !available ? "closed" : "permission"
        };
        await context.WriteJsonAsync(JsonSerializer.Serialize(response, RemoteJsonContext.Default.RemoteBrowserTicket),
            token, grant is not null ? 200 : allowed && !available ? 404 : 403).ConfigureAwait(false);
    }

    private BrowserGrant? FindBrowserGrantLocked(RemoteHttpRequest request)
    {
        if (request.Method != "GET" || request.ContentLength != 0 || request.Query.Length != 0 ||
            !string.Equals(request.Header("Upgrade"), "websocket", StringComparison.OrdinalIgnoreCase) ||
            request.Header("Connection")?.Split(',', StringSplitOptions.TrimEntries)
                .Contains("Upgrade", StringComparer.OrdinalIgnoreCase) != true ||
            request.Header("Sec-WebSocket-Version") != "13" ||
            request.Header("Sec-WebSocket-Key") is not { Length: 24 } key ||
            !Convert.TryFromBase64String(key, stackalloc byte[16], out var count) || count != 16 ||
            request.Header("Sec-WebSocket-Protocol")?.Split(',', StringSplitOptions.TrimEntries)
                is not [RemoteBrowser.Protocol, var token] ||
            !token.StartsWith(RemoteBrowser.TicketPrefix, StringComparison.Ordinal))
            return null;

        var ticket = token[RemoteBrowser.TicketPrefix.Length..];
        return _browserGrants.Values.FirstOrDefault(g => Environment.TickCount64 - g.Issued < 15_000 &&
            g.Origin == request.Header("Origin") && g.Ticket == ticket && BrowserRouteAllowed(request, g.Device));
    }

    private bool IsPendingBrowserUpgrade(RemoteHttpRequest request)
    {
        lock (_deviceAuthorizationGate)
            return FindBrowserGrantLocked(request) is not null;
    }

    private async Task HandleLiveBrowserAsync(RemoteHttpContext context, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        BrowserGrant? grant;
        lock (_deviceAuthorizationGate)
        {
            grant = FindBrowserGrantLocked(context.Request);
            if (grant is not null && DeviceCanBrowse(grant.Device))
            {
                EndBrowserSessions(grant.Device.DeviceId);
                _liveBrowsers.Add(grant.Device.DeviceId, lifetime);
            }
            else
                grant = null;
        }
        if (grant is null)
        {
            await WriteErrorAsync(context, 403, Loc.Remote_TrustedConnectionRequired, token);
            return;
        }
        try
        {
            using var socket = await context.UpgradeBrowserAsync(context.Request.Header("Sec-WebSocket-Key")!,
                lifetime.Token).ConfigureAwait(false);
            await RemoteBrowserSession.RunAsync(_main, grant.ChatId, grant.Device, socket, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException
            or TimeoutException or System.Runtime.InteropServices.COMException
            or InvalidDataException or JsonException or InvalidOperationException)
        {
            // Never log page content, keystrokes or a connection ticket.
            Trace.TraceInformation($"[Remote] Live browser ended: {ex.GetType().Name}");
        }
        finally
        {
            lock (_deviceAuthorizationGate)
            {
                if (_liveBrowsers.GetValueOrDefault(grant.Device.DeviceId) == lifetime)
                    _liveBrowsers.Remove(grant.Device.DeviceId);
            }
        }
    }
}
