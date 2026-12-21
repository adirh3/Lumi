using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia.Threading;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.ViewModels;

namespace Lumi.Services.Remote;

/// <summary>One short-lived socket per open browser pane, completely separate from the chat SSE queue.</summary>
internal sealed class RemoteBrowserSession
{
    internal static async Task RunAsync(MainViewModel main, Guid chatId, RemotePairedDevice device,
        WebSocket socket, CancellationToken token)
    {
#if WINDOWS
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var session = new RemoteBrowserSession();
        var owner = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            lifetime.Token.ThrowIfCancellationRequested();
            var surface = RemoteProjector.ResolveChatOwner(main, chatId);
            if (surface?.CurrentChat is not { } chat || chat.Id != chatId ||
                surface.GetBrowserServiceForChat(chatId) is not { } browser ||
                !browser.TryStartLiveView(chat, device, session.Publish, lifetime.Cancel, lifetime.Token, out session._view))
                return null;
            main.RetainBrowserOwner(surface);
            return surface;
        });
        if (owner is null)
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "unavailable", token);
            return;
        }
        try
        {
            var send = session.WriteAsync(socket, lifetime.Token);
            var receive = session.ReadAsync(socket, lifetime.Token);
            await Task.WhenAny(send, receive).ConfigureAwait(false);
            lifetime.Cancel();
            await Task.WhenAll(send, receive).ConfigureAwait(false);
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                session._view?.Dispose();
                main.ReleaseBrowserOwner(owner);
            });
        }
#else
        await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "unavailable", token);
#endif
    }

#if WINDOWS
    private BrowserService.LiveView? _view;
    private readonly Channel<bool> _changed = Channel.CreateBounded<bool>(1);
    private RemoteBrowserState? _state;
    private sealed record Picture(int Epoch, byte[] Jpeg);
    private Picture? _picture;
    private int _sent;
    private int _displayed;
    private int _ping;

    private void Publish(RemoteBrowserState state, byte[]? jpeg)
    {
        Volatile.Write(ref _state, state);
        if (jpeg is not null)
            Interlocked.Exchange(ref _picture, new Picture(state.Epoch, jpeg));
        _changed.Writer.TryWrite(true);
    }

    private async Task WriteAsync(WebSocket socket, CancellationToken token)
    {
        var header = new byte[RemoteBrowser.FrameHeader];
        RemoteBrowserState? sentState = null;
        long sentAt = 0;
        while (await _changed.Reader.ReadAsync(token).ConfigureAwait(false))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(RemoteBrowser.TimeoutSeconds));
            var state = Volatile.Read(ref _state);
            if (state is not null && !ReferenceEquals(state, sentState))
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(state, RemoteJsonContext.Default.RemoteBrowserState);
                // Escaping and the rest of the tab metadata also count against the wire budget.
                if (json.Length > RemoteBrowser.MaxStateBytes && state.Options is not null)
                    json = JsonSerializer.SerializeToUtf8Bytes(state with { Options = null, Editor = null, Error = "desktop" },
                        RemoteJsonContext.Default.RemoteBrowserState);
                if (json.Length > RemoteBrowser.MaxStateBytes)
                    throw new InvalidDataException("Live browser status exceeds its limit.");
                await socket.SendAsync(json.AsMemory(), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);
                sentState = state;
            }
            if (Interlocked.Exchange(ref _ping, 0) != 0)
                await socket.SendAsync("{}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);

            // Only one picture on the wire and the newest waiting. Control still flows during a slow decode.
            if (Volatile.Read(ref _displayed) != _sent)
            {
                if (Environment.TickCount64 - sentAt > RemoteBrowser.TimeoutSeconds * 1000)
                    throw new InvalidDataException("Live browser stopped presenting frames.");
                continue;
            }
            // The page can change while the old tab's status is being written. Never consume the
            // new tab's first (possibly only) frame before sending its status.
            if (Volatile.Read(ref _picture) is not { } picture || picture.Epoch != state?.Epoch ||
                !ReferenceEquals(Interlocked.CompareExchange(ref _picture, null, picture), picture))
                continue;

            sentAt = Environment.TickCount64;
            RemoteBrowser.WriteFrameHeader(header, picture.Epoch, Interlocked.Increment(ref _sent));
            await socket.SendAsync(header.AsMemory(), WebSocketMessageType.Binary, false, timeout.Token).ConfigureAwait(false);
            await socket.SendAsync(picture.Jpeg.AsMemory(), WebSocketMessageType.Binary, true, timeout.Token).ConfigureAwait(false);
        }
    }

    private async Task ReadAsync(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[RemoteBrowser.MaxInputBytes];
        while (!token.IsCancellationRequested)
        {
            var (type, length) = await RemoteBrowser.ReceiveAsync(socket, buffer, token).ConfigureAwait(false);
            if (type == WebSocketMessageType.Close)
                return;
            if (type != WebSocketMessageType.Text ||
                JsonSerializer.Deserialize(buffer.AsSpan(0, length), RemoteJsonContext.Default.RemoteBrowserInput) is not { } input)
                throw new InvalidDataException("Expected a browser input.");

            if (input.Action == "ping")
            {
                Interlocked.Exchange(ref _ping, 1);
                _changed.Writer.TryWrite(true);
            }
            else if (input.Action == "ack")
            {
                if (input.Frame == Volatile.Read(ref _sent))
                {
                    Volatile.Write(ref _displayed, input.Frame);
                    _changed.Writer.TryWrite(true);
                }
            }
            else
            {
                if (input.Action is "tap" or "scroll" or "text" or "comment" or "down" or "move" or "up" or "key"
                    or "select" or "date")
                {
                    if (input.Frame <= 0 || input.Frame > Volatile.Read(ref _sent))
                        throw new InvalidDataException("Input has no displayed browser frame.");
                    if (input.Frame < _displayed)
                        continue;
                }
                await Dispatcher.UIThread.InvokeAsync(() => _view!.HandleAsync(input), DispatcherPriority.Input, token);
            }
        }
    }
#endif
}
