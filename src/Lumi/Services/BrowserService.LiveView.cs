#if WINDOWS
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Threading;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Microsoft.Web.WebView2.Core;
using Size = System.Drawing.Size;

namespace Lumi.Services;

public sealed partial class BrowserService
{
    private LiveView? _liveView;
    private Task _liveCapture = Task.CompletedTask;
    internal bool HasLiveView => _liveView is not null;

    internal bool TryStartLiveView(Chat chat, RemotePairedDevice device, Action<RemoteBrowserState, byte[]?> publish, Action end,
        CancellationToken token, out LiveView? view)
    {
        Dispatcher.UIThread.VerifyAccess();
        view = null;
        if (_isDisposed || token.IsCancellationRequested || _tabOwner is not null ||
            _activeTab is null || _liveView is { IsEnding: false })
            return false;
        _liveView?.Dispose();
        view = _liveView = new LiveView(this, chat, device, publish, end, token);
        ApplyTabPresentation();
        NotifyTabChanged();
        return true;
    }

    internal void EndLiveView() => _liveView?.End();

    /// <summary>UI-thread lease on the chat's tab owner. A host transfer or tab switch never creates a second page.</summary>
    internal sealed partial class LiveView : IDisposable
    {
        private readonly BrowserService _owner;
        private readonly Chat _chat;
        private readonly RemotePairedDevice _device;
        private readonly Action<RemoteBrowserState, byte[]?> _publish;
        private readonly Action _end;
        private readonly CancellationToken _lifetime;
        private CancellationTokenSource? _capture;
        private TaskCompletionSource? _control;
        private RemoteBrowserState _state = new();
        private Size _deviceSize;
        private bool _desktopSize;
        private bool _disposed;
        private int _ready;
        private Target? _target;
        private sealed record Target(BrowserService Tab, CoreWebView2? Page, long Document, string Source,
            Size Size, double Scale, bool Loading, bool Visible, bool Watching, bool NeedsDesktop);

        internal LiveView(BrowserService owner, Chat chat, RemotePairedDevice device, Action<RemoteBrowserState, byte[]?> publish,
            Action end, CancellationToken lifetime)
        {
            (_owner, _chat, _publish, _end, _lifetime) = (owner, chat, publish, end, lifetime);
            _device = device;
            owner.TabsChanged += Sync;
            chat.PropertyChanged += ChatChanged;
        }

        internal bool IsEnding => _disposed || _lifetime.IsCancellationRequested;
        internal Task? ControlReleased => _control?.Task;
        private bool Watching => _owner._backgroundRenderingCalls != 0 || _control is null && _chat.IsRunning;

        internal (Size Size, double Scale)? DeviceViewport
        {
            get
            {
                if (_owner._panelVisible || _desktopSize || _deviceSize.IsEmpty || Watching)
                    return null;
                var scale = Math.Min(1.75, 1600d / Math.Max(_deviceSize.Width, _deviceSize.Height));
                return (new Size((int)Math.Round(_deviceSize.Width * scale), (int)Math.Round(_deviceSize.Height * scale)), scale);
            }
        }

        private void ChatChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Chat.IsRunning) && !IsEnding)
                _owner.ApplyTabPresentation();
        }

        internal void End()
        {
            _end();
            Dispose();
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _owner.TabsChanged -= Sync;
            _chat.PropertyChanged -= ChatChanged;
            _capture?.Cancel();
            ReleaseControl();
            _owner._liveView = null;
            if (!_owner._isDisposed)
            {
                _owner.ApplyTabPresentation();
                _owner.NotifyTabChanged();
            }
        }

        private void ReleaseControl()
        {
            _control?.TrySetResult();
            _control = null;
        }

        private static bool IsWebPage(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0;

        private static bool CanDisplay(string url) => url == "about:blank" || IsWebPage(url);

        private static bool IsPageError(Exception ex) =>
            ex is InvalidOperationException or COMException or TimeoutException or ArgumentException
                or JsonException or FormatException or IOException;

        internal void Sync() => Sync(resumeCapture: false);

        private void Sync(bool resumeCapture)
        {
            if (IsEnding || _owner._activeTab is not { } tab || tab._isDisposed)
                return;
            try
            {
                var page = tab._webView;
                var controller = tab._controller;
                var source = page?.Source ?? "about:blank";
                var target = new Target(tab, page, tab._documentVersion, source,
                    controller?.Bounds.Size ?? Size.Empty,
                    controller is null ? 1 : controller.RasterizationScale * controller.ZoomFactor,
                    tab._isNavigating || page is null, controller?.IsVisible == true, Watching,
                    tab.MayHavePanelPrompt || tab._heldPermissionRequests?.Count > 0);
                var changed = target != _target;
                var restart = changed || resumeCapture;
                var allowed = CanDisplay(source);
                var error = !allowed ? "protected" : target.NeedsDesktop ? "desktop" : null;
                var state = new RemoteBrowserState
                {
                    Epoch = restart ? _state.Epoch + 1 : _state.Epoch,
                    TabId = tab.TabId,
                    Tabs = [.. _owner.Tabs.Take(RemoteBrowser.MaxTabCount).Select(t => new RemoteBrowserTab(
                        t.Id, CanDisplay(t.Url) ? ToolDisplayHelper.TruncateInlineLabel(t.Title, 120) : ""))],
                    Address = allowed && source != "about:blank" && source.Length <= 4096 ? source : "",
                    CanGoBack = page?.CanGoBack == true,
                    CanGoForward = page?.CanGoForward == true,
                    IsLoading = target.Loading,
                    Watching = target.Watching,
                    TakingControl = _control is not null && target.Watching,
                    InControl = _control is not null && !target.Watching,
                    FitsDevice = DeviceViewport is not null,
                    CanFitDevice = !_owner._panelVisible && !target.Watching,
                    Editor = _target is { } previous && previous.Tab == tab && previous.Document == target.Document &&
                        !target.Loading && !target.Watching && error is null ? _state.Editor : null,
                    Options = changed ? null : _state.Options,
                    Date = changed ? null : _state.Date,
                    FileField = changed ? null : _state.FileField,
                    Download = _downloads.GetValueOrDefault(tab.TabId).Offer,
                    Error = error
                };
                if (!restart && state with { Tabs = _state.Tabs } == _state && _state.Tabs.SequenceEqual(state.Tabs))
                    return;
                _target = target;
                Publish(state);
                if (!restart)
                    return;
                _dragging = false;
                _capture?.Cancel();
                _capture = null;
                if (tab.MayHavePanelPrompt)
                    _ = RecheckPromptAsync(tab);
                else if (!_pickingFile && error is null && !target.Loading && target.Visible && !target.Size.IsEmpty && page is not null)
                {
                    _capture = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
                    // Stop the old cast before starting another on the same WebView2.
                    _owner._liveCapture = CaptureAsync(_owner._liveCapture, target, state.Epoch, _capture);
                }
            }
            catch (Exception ex) when (IsPageError(ex))
            {
                Trace.TraceWarning($"[Browser] View detached: {ex.GetType().Name}");
                End();
            }
        }

        private async Task RecheckPromptAsync(BrowserService tab)
        {
            await tab.ForgetAnsweredPanelPromptsAsync();
            if (!IsEnding && _owner._activeTab == tab && !tab.MayHavePanelPrompt)
                _owner.ApplyTabPresentation();
        }

        private void Publish(RemoteBrowserState state)
        {
            _state = state;
            if (!IsEnding)
                _publish(state, null);
        }

        private async Task CaptureAsync(Task previous, Target target, int epoch, CancellationTokenSource source)
        {
            var token = source.Token;
            try
            {
                await previous;
                token.ThrowIfCancellationRequested();
                await target.Tab.WaitForRenderedFrameAsync().WaitAsync(token);
                token.ThrowIfCancellationRequested();
                await CastAsync(target.Page!, target.Size, epoch, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (IsPageError(ex))
            {
                Trace.TraceWarning($"[Browser] Cannot stream this viewport: {ex.GetType().Name}");
                if (!token.IsCancellationRequested)
                    Publish(_state with { Error = "capture" });
            }
            finally
            {
                if (_capture == source)
                    _capture = null;
                source.Dispose();
            }
        }

        private async Task CastAsync(CoreWebView2 page, Size viewport, int epoch, CancellationToken token)
        {
            var receiver = page.GetDevToolsProtocolEventReceiver("Page.screencastFrame");
            var chooser = page.GetDevToolsProtocolEventReceiver("Page.fileChooserOpened");
            var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            long lastSent = 0;
            byte[]? last = null;
            byte[]? pending = null;
            bool flushing = false;
            bool casting = false;
            bool castRequested = false;

            void Send(byte[] bytes)
            {
                if (token.IsCancellationRequested || epoch != _state.Epoch || bytes.AsSpan().SequenceEqual(last))
                    return;
                if (bytes.Length is < 4 or > RemoteBrowser.MaxFrameBytes)
                    throw new InvalidOperationException("Bad live frame size.");
                // Chromium may deliver the previous landscape surface just after a portrait resize.
                // A mismatched frame would make the next tap hit a different control.
                var pixels = SkiaSharp.SKBitmap.DecodeBounds(bytes);
                if (pixels.IsEmpty || Math.Abs((double)pixels.Width * viewport.Height - (double)pixels.Height * viewport.Width)
                    > 3 * Math.Max(viewport.Width, viewport.Height))
                    return;
                last = bytes;
                lastSent = Environment.TickCount64;
                _ready = epoch;
                _publish(_state, bytes);
                firstFrame.TrySetResult();
            }

            async void Frame(object? sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs e)
            {
                if (token.IsCancellationRequested)
                    return;
                try
                {
                    using var message = JsonDocument.Parse(e.ParameterObjectAsJson);
                    var root = message.RootElement;
                    var id = root.GetProperty("sessionId").GetInt32();
                    var ack = page.CallDevToolsProtocolMethodAsync("Page.screencastFrameAck", $"{{\"sessionId\":{id}}}");
                    pending = root.GetProperty("data").GetBytesFromBase64();
                    await ack;
                    if (flushing || token.IsCancellationRequested)
                        return;
                    flushing = true;
                    try
                    {
                        var delay = lastSent + (_state.Watching ? 125 : 66) - Environment.TickCount64;
                        if (delay > 0)
                            await Task.Delay((int)delay, token);
                        if (pending is { } current)
                        {
                            pending = null;
                            Send(current);
                        }
                    }
                    finally { flushing = false; }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex) when (IsPageError(ex) || ex is KeyNotFoundException)
                {
                    if (!token.IsCancellationRequested)
                    {
                        Trace.TraceWarning($"[Browser] Failed to read a live frame: {ex.GetType().Name}");
                        Publish(_state with { Error = "capture" });
                    }
                }
            }

            void FileRequested(object? sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs e)
            {
                if (token.IsCancellationRequested || epoch != _state.Epoch || Watching)
                    return;
                using var message = JsonDocument.Parse(e.ParameterObjectAsJson);
                if (message.RootElement.TryGetProperty("backendNodeId", out var node) && node.TryGetInt32(out _fileNode))
                    Publish(_state with { FileField = Guid.NewGuid(), Editor = null });
                else
                    Publish(_state with { Error = "desktop" });
            }

            receiver.DevToolsProtocolEventReceived += Frame;
            chooser.DevToolsProtocolEventReceived += FileRequested;
            try
            {
                // Cancelling a wait cannot cancel a command already dispatched to Chromium. Serialize
                // each setup with its inverse even when the pane closes during the first frame.
                await page.CallDevToolsProtocolMethodAsync("Page.enable", "{}").WaitAsync(TimeSpan.FromSeconds(3));
                try
                {
                    token.ThrowIfCancellationRequested();
                    var edge = _state.Watching ? 960 : 1440;
                    var quality = _state.Watching ? 55 : 70;
                    castRequested = true;
                    await page.CallDevToolsProtocolMethodAsync("Page.startScreencast",
                        $$"""{"format":"jpeg","quality":{{quality}},"maxWidth":{{edge}},"maxHeight":{{edge}}}""")
                        .WaitAsync(TimeSpan.FromSeconds(3));
                    casting = true;
                }
                catch (Exception ex) when (IsPageError(ex))
                {
                    Trace.TraceInformation($"[Browser] Using preview capture: {ex.GetType().Name}");
                }
                if (casting)
                {
                    // Attaching to a completely static tab may not produce a frame until the next paint.
                    await Task.WhenAny(firstFrame.Task, Task.Delay(180, token));
                    if (firstFrame.Task.IsCompleted)
                        await Task.Delay(Timeout.Infinite, token);
                }
                while (!token.IsCancellationRequested)
                {
                    using var stream = new MemoryStream();
                    await page.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, stream)
                        .WaitAsync(TimeSpan.FromSeconds(5), token);
                    if (!casting || !firstFrame.Task.IsCompleted)
                        Send(stream.ToArray());
                    await Task.Delay(casting && firstFrame.Task.IsCompleted ? Timeout.Infinite : 300, token);
                }
            }
            finally
            {
                receiver.DevToolsProtocolEventReceived -= Frame;
                chooser.DevToolsProtocolEventReceived -= FileRequested;
                if (castRequested)
                    await CleanupAsync(page, "Page.stopScreencast", "{}");
                await CleanupAsync(page, "Page.disable", "{}");
            }
        }

        private static async Task CleanupAsync(CoreWebView2 page, string method, string parameters)
        {
            try { await page.CallDevToolsProtocolMethodAsync(method, parameters).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception ex) when (IsPageError(ex))
            {
                Trace.TraceInformation($"[Browser] {method} during cleanup: {ex.GetType().Name}");
            }
        }
    }
}
#endif
