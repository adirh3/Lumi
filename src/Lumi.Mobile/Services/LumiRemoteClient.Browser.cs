using System.Buffers;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Services;

public sealed partial class LumiRemoteClient
{
    internal bool SupportsLiveBrowser => _capabilities.Contains(RemoteProtocol.Capabilities.LiveBrowserV1)
        && (!IsDesktop || _capabilities.Contains(RemoteProtocol.Capabilities.DesktopLiveBrowserV1));

    internal async Task RunBrowserAsync(Guid chatId, BrowserConnection connection, CancellationToken token)
    {
        try
        {
            await RunBrowserCoreAsync(chatId, connection, token).ConfigureAwait(false);
        }
        catch (RemoteGatewaySignInException ex) when (!token.IsCancellationRequested)
        {
            SetExceptionFailure(ex);
            throw;
        }
    }

    private async Task RunBrowserCoreAsync(Guid chatId, BrowserConnection connection, CancellationToken token)
    {
        var host = BaseUrl;
        if (!SupportsLiveBrowser || chatId == Guid.Empty || string.IsNullOrEmpty(Token) ||
            !Uri.TryCreate(host, UriKind.Absolute, out var origin) || !IsProtectedBrowserRoute(origin))
            throw new BrowserConnectionException("LiveBrowserUnavailable");

        using var deadline = CreateDeadline(token, _requestDeadline);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{host}{RemoteProtocol.Routes.BrowserTicket}?chatId={chatId:D}");
        ApplyAuth(request);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        var body = await ReadLimitedStringAsync(response.Content, RemoteProtocol.MaxHandshakeJsonBytes, deadline.Token)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new BrowserConnectionException("LiveBrowserPermission");
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new BrowserConnectionException("LiveBrowserUnavailable");
        response.EnsureSuccessStatusCode();
        var grant = JsonSerializer.Deserialize(body, RemoteJsonContext.Default.RemoteBrowserTicket);
        if (grant?.Ticket is not { Length: 64 } ticket || !ticket.All(char.IsAsciiHexDigit) || BaseUrl != host)
            throw new BrowserConnectionException("LiveBrowserDisconnected");

        // The one-use grant, never the pairing token, is offered alongside the public subprotocol.
        // The HTTP request above also enforces same-origin in the PWA, including gateway challenges.
        var uri = new UriBuilder(origin)
        {
            Scheme = origin.Scheme == "https" ? "wss" : "ws", Port = origin.Port,
            Path = RemoteProtocol.Routes.BrowserLive
        }.Uri;
        using var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol(RemoteBrowser.Protocol);
        socket.Options.AddSubProtocol(RemoteBrowser.TicketPrefix + ticket);
        deadline.Token.ThrowIfCancellationRequested();
        RemoteRouteSecurity.EnsureTrusted(origin, _routeVerifier);
        if (OperatingSystem.IsBrowser())
            await socket.ConnectAsync(uri, deadline.Token).ConfigureAwait(false);
        else
        {
            if (PhoneTunnel is { IsPaired: true } tunnel)
            {
                var access = await tunnel.AccessAsync(host, deadline.Token).ConfigureAwait(false);
                socket.Options.SetRequestHeader("Origin", host);
                socket.Options.SetRequestHeader(RemoteTunnelSignIn.AuthorizationHeader, $"tunnel {access.Token}");
            }
            // Keep the desktop's origin-bound tunnel handler for the upgrade, but not the HTTP
            // client's default headers. A phone's platform HTTP handler may not support upgrades.
            using var invoker = IsDesktop
                ? new HttpMessageInvoker(_transport, disposeHandler: false)
                : new HttpMessageInvoker(new SocketsHttpHandler
                {
                    UseCookies = false, AllowAutoRedirect = false, UseProxy = false
                });
            await socket.ConnectAsync(uri, invoker, deadline.Token).ConfigureAwait(false);
        }
        if (socket.SubProtocol != RemoteBrowser.Protocol)
            throw new BrowserConnectionException("LiveBrowserUnavailable");
        Stats.RecordRequest(RemoteProtocol.Routes.BrowserLive);
        await connection.PumpAsync(socket, Stats, token).ConfigureAwait(false);
    }

    internal static bool IsProtectedBrowserRoute(Uri uri) =>
        uri.UserInfo.Length == 0 && uri.PathAndQuery == "/" && uri.Fragment.Length == 0 &&
        (uri.Scheme == "https" || uri.Scheme == "http" && IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip)
            && (IPAddress.IsLoopback(ip) || RemoteProtocol.IsTailscaleAddress(ip)));
}

internal sealed class BrowserConnectionException(string key) : Exception(Strings.Get(key));

/// <summary>Owned by a single open or retry. No queued input survives a disconnect.</summary>
internal sealed class BrowserConnection(
    Func<RemoteBrowserState, Task> stateChanged, Func<int, int, Stream, Task> display)
{
    private readonly Channel<RemoteBrowserInput> _outgoing = Channel.CreateBounded<RemoteBrowserInput>(64);

    internal bool Send(RemoteBrowserInput input) => _outgoing.Writer.TryWrite(input);

    internal async Task PumpAsync(WebSocket socket, RemoteTransportStats stats, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var read = ReadAsync(socket, stats, lifetime.Token);
        var write = WriteAsync(socket, lifetime.Token);
        var ping = HeartbeatAsync(lifetime.Token);
        await Task.WhenAny(read, write, ping).ConfigureAwait(false);
        lifetime.Cancel();
        await Task.WhenAll(read, write, ping).ConfigureAwait(false);
    }

    private async Task HeartbeatAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(RemoteBrowser.HeartbeatSeconds));
        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            await _outgoing.Writer.WriteAsync(new RemoteBrowserInput { Action = "ping" }, token).ConfigureAwait(false);
    }

    private async Task WriteAsync(WebSocket socket, CancellationToken token)
    {
        await foreach (var input in _outgoing.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            var json = JsonSerializer.SerializeToUtf8Bytes(input, RemoteJsonContext.Default.RemoteBrowserInput);
            if (json.Length > RemoteBrowser.MaxInputBytes)
                throw new InvalidDataException();
            await socket.SendAsync(json.AsMemory(), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
        }
    }

    private async Task ReadAsync(WebSocket socket, RemoteTransportStats stats, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(RemoteBrowser.MaxFrameBytes + RemoteBrowser.FrameHeader);
        try
        {
            while (!token.IsCancellationRequested)
            {
                var (type, length) = await RemoteBrowser.ReceiveAsync(socket,
                    buffer.AsMemory(0, RemoteBrowser.MaxFrameBytes + RemoteBrowser.FrameHeader), token).ConfigureAwait(false);
                stats.RecordResponseBytes(RemoteProtocol.Routes.BrowserLive, length);
                if (type == WebSocketMessageType.Close)
                    throw new BrowserConnectionException(socket.CloseStatus == WebSocketCloseStatus.PolicyViolation
                        ? "LiveBrowserUnavailable" : "LiveBrowserDisconnected");
                if (type == WebSocketMessageType.Text)
                {
                    if (length > RemoteBrowser.MaxStateBytes)
                        throw new InvalidDataException();
                    if (buffer.AsSpan(0, length).SequenceEqual("{}"u8))
                        continue;
                    var state = JsonSerializer.Deserialize(buffer.AsSpan(0, length), RemoteJsonContext.Default.RemoteBrowserState);
                    if (state is not { Epoch: > 0, TabId.Length: > 0, Tabs.Length: <= RemoteBrowser.MaxTabCount })
                        throw new InvalidDataException();
                    await stateChanged(state).ConfigureAwait(false);
                    continue;
                }
                if (length <= RemoteBrowser.FrameHeader)
                    throw new InvalidDataException();
                var (epoch, number) = RemoteBrowser.ReadFrameHeader(buffer);
                using var stream = new MemoryStream(buffer, RemoteBrowser.FrameHeader, length - RemoteBrowser.FrameHeader, false);
                await display(epoch, number, stream).ConfigureAwait(false);
                await _outgoing.Writer.WriteAsync(new RemoteBrowserInput { Action = "ack", Frame = number }, token)
                    .ConfigureAwait(false);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
