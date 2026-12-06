using System;
using System.Threading;
using System.Threading.Tasks;
using Lumi.Localization;
#if WINDOWS
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Threading;
using Lumi.Models;
using Microsoft.Web.WebView2.Core;
#endif

namespace Lumi.Services;

internal sealed class BrowserTriggerRunner : IDisposable
{
#if WINDOWS
    internal static readonly TimeSpan IdleGrace = TimeSpan.FromSeconds(15);
    private readonly SemaphoreSlim _queue = new(1, 1);
    private HiddenView? _view;
    private IDisposable? _idleClose;
    private bool _active;
    private int _disposed;

    internal nint HostWindow => _view?.Host ?? 0; // Read on the UI thread.

    internal async Task<BrowserScriptResult> RunAsync(BrowserScriptProbe probe, string stateJson, Func<bool> stillRunnable, CancellationToken ct)
    {
        await _queue.WaitAsync(ct);
        try
        {
            return await Dispatcher.UIThread.InvokeAsync(() => RunOnUiAsync(probe, stateJson, stillRunnable, ct));
        }
        finally
        {
            _queue.Release();
        }
    }

    private async Task<BrowserScriptResult> RunOnUiAsync(BrowserScriptProbe probe, string stateJson, Func<bool> stillRunnable, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();
        if (!stillRunnable())
            throw new BackgroundJobDeliveryInvalidatedException();
        if (!BrowserScriptProbe.TryGetUrl(probe.Url, out var target))
            throw new InvalidOperationException(Loc.Get("Jobs_BrowserInvalidUrl"));

        _idleClose?.Dispose();
        _idleClose = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(probe.TimeoutSeconds));
        var token = timeout.Token;
        _active = true;
        try
        {
            var view = _view;
            if (view is null)
            {
                _view = view = new HiddenView();
                await view.InitializeAsync(token).WaitAsync(token);
            }

            token.ThrowIfCancellationRequested();
            if (!stillRunnable())
                throw new BackgroundJobDeliveryInvalidatedException();
            var result = await view.ProbeAsync(target, probe, stateJson, stillRunnable, token);
            token.ThrowIfCancellationRequested();
            view.Reset();
            _idleClose = DispatcherTimer.RunOnce(CloseView, IdleGrace, DispatcherPriority.Background);
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && token.IsCancellationRequested)
        {
            CloseView();
            throw new TimeoutException(Loc.Get("Jobs_BrowserTimedOut", probe.TimeoutSeconds));
        }
        catch
        {
            CloseView();
            throw;
        }
        finally
        {
            _active = false;
            if (Volatile.Read(ref _disposed) != 0)
                CloseView();
        }
    }

    private void CloseView()
    {
        _idleClose?.Dispose();
        _idleClose = null;
        var view = _view;
        _view = null;
        view?.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (Dispatcher.UIThread.CheckAccess())
            CloseIfIdle();
        else
            Dispatcher.UIThread.Post(CloseIfIdle);
    }

    private void CloseIfIdle()
    {
        if (!_active)
            CloseView();
    }

    private sealed class HiddenView : IDisposable
    {
        private const int Width = 1280;
        private const int Height = 800;
        private CoreWebView2Controller? _controller;

        internal nint Host { get; private set; } = CreateHost();

        internal async Task InitializeAsync(CancellationToken ct)
        {
            try
            {
                var controller = await BrowserService.CreateHiddenJobControllerAsync(Host, ct);
                if (Host == 0 || ct.IsCancellationRequested)
                {
                    controller.Close();
                    ct.ThrowIfCancellationRequested();
                    throw new ObjectDisposedException(nameof(HiddenView));
                }

                _controller = controller;
                controller.IsVisible = false;
                controller.ShouldDetectMonitorScaleChanges = false;
                controller.RasterizationScale = 1;
                controller.ZoomFactor = 1;
                controller.Bounds = new System.Drawing.Rectangle(0, 0, Width, Height);

                var web = controller.CoreWebView2;
                web.Settings.AreDefaultScriptDialogsEnabled = false;
                web.Settings.AreDevToolsEnabled = false;
                web.Settings.IsWebMessageEnabled = false;
                web.Settings.IsGeneralAutofillEnabled = false;
                web.Settings.IsPasswordAutosaveEnabled = false;
                web.ScriptDialogOpening += BrowserService.OnScriptDialogOpening;
                web.NewWindowRequested += (_, args) => args.Handled = true;
                web.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
                web.DownloadStarting += (_, args) => { args.Handled = true; args.Cancel = true; };
                web.BasicAuthenticationRequested += (_, args) => args.Cancel = true;
                web.PermissionRequested += (_, args) =>
                {
                    args.SavesInProfile = false;
                    args.State = CoreWebView2PermissionState.Deny;
                    args.Handled = true;
                };
            }
            catch (Exception ex) when (ct.IsCancellationRequested)
            {
                // Native controller creation has no cancellation API and may finish after the caller times out.
                Trace.TraceInformation($"[BackgroundJobs] Hidden browser initialization ended after cancellation: {ex.Message}");
            }
        }

        internal async Task<BrowserScriptResult> ProbeAsync(
            Uri target, BrowserScriptProbe probe, string stateJson, Func<bool> stillRunnable, CancellationToken ct)
        {
            var web = _controller!.CoreWebView2;
            var navigated = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var navigation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ulong? navigationId = null;
            Uri? loginRedirect = null;
            var blocked = false;
            web.NavigationStarting += OnStarting;
            web.NavigationCompleted += OnCompleted;
            try
            {
                web.Navigate(target.AbsoluteUri);
                var result = await navigated.Task.WaitAsync(navigation.Token);
                if (!result.IsSuccess)
                    throw new InvalidOperationException(Loc.Get("Jobs_BrowserNavigationFailed", result.WebErrorStatus));

                if (probe.ReadySelector.Length > 0)
                {
                    await EvaluateAsync(web, $$"""
                        (async () => {
                            while (!document.querySelector({{Quote(probe.ReadySelector)}}))
                                await new Promise(resolve => setTimeout(resolve, 100));
                            return true;
                        })()
                        """, probe.TimeoutSeconds, navigation.Token);
                }

                if (!stillRunnable())
                    throw new BackgroundJobDeliveryInvalidatedException();
                var response = await EvaluateAsync(web, $$"""
                    (async () => {
                        {{BrowserDomScript.WellFormedFunction}}
                        const source = {{Quote(probe.Script)}};
                        const AsyncFunction = (async function () {}).constructor;
                        let run;
                        if (/^(?:[\s(]|\/\/[^\r\n]*|\/\*[\s\S]*?\*\/)*async\b/.test(source)) {
                            const compileExpression = text => {
                                try {
                                    return new AsyncFunction("state", "return (\n" + text + "\n)(state);");
                                } catch (error) {
                                    if (!(error instanceof SyntaxError)) throw error;
                                }
                            };
                            run = compileExpression(source);
                            if (!run) {
                                const expression = source.replace(/;+(?=(?:\s|\/\/[^\r\n]*|\/\*(?:[^*]|\*(?!\/))*\*\/)*$)/, "");
                                if (expression !== source) run = compileExpression(expression);
                            }
                        }
                        // Only compilation can fall back to body syntax. Never execute the probe twice.
                        run ??= new AsyncFunction("state", source);
                        const value = await run(JSON.parse({{Quote(stateJson)}}));
                        const json = JSON.stringify(value);
                        return typeof json !== "string" ? null : json.length > {{BrowserScriptResult.MaxResultChars}} ? false : wellFormed(json);
                    })()
                    """, probe.TimeoutSeconds, navigation.Token);

                if (response.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException(Loc.Get(response.ValueKind == JsonValueKind.False
                        ? "Jobs_BrowserResultTooLarge" : "Jobs_BrowserInvalidResult"));
                return BrowserScriptResult.Parse(response.GetString()!);
            }
            catch (OperationCanceledException) when (blocked && !ct.IsCancellationRequested)
            {
                return loginRedirect is not null
                    ? new BrowserScriptResult(BrowserScriptOutcome.AuthRequired, loginRedirect.Host)
                    : throw new InvalidOperationException(Loc.Get("Jobs_BrowserRedirectBlocked"));
            }
            finally
            {
                web.NavigationStarting -= OnStarting;
                web.NavigationCompleted -= OnCompleted;
            }

            void OnStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
            {
                // Ignore the blank navigation that cleared the last completed probe.
                if (navigationId is null && args.Uri == "about:blank")
                    return;
                if (BrowserScriptProbe.TryGetUrl(args.Uri, out var uri)
                    && Uri.Compare(target, uri, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    navigationId ??= args.NavigationId;
                    return;
                }

                args.Cancel = true;
                if (blocked)
                    return;
                blocked = true;
                if (uri?.Host is "accounts.google.com" or "login.microsoftonline.com" or "login.live.com" or "login.microsoft.com")
                    loginRedirect = uri;
                navigation.Cancel();
            }

            void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
            {
                if (args.NavigationId == navigationId)
                    navigated.TrySetResult(args);
            }
        }

        private static string Quote(string text) => JsonSerializer.Serialize(text, AppDataJsonContext.Default.String);

        private static async Task<JsonElement> EvaluateAsync(CoreWebView2 web, string script, int timeout, CancellationToken ct)
        {
            // ExecuteScriptAsync cannot await a Promise; Runtime.evaluate is the browser tool's async JS path.
            var parameters = $$"""{"expression":{{Quote(script)}},"awaitPromise":true,"returnByValue":true,"allowUnsafeEvalBlockedByCSP":true,"timeout":{{timeout * 1000}}}""";
            var raw = await web.CallDevToolsProtocolMethodAsync("Runtime.evaluate", parameters).WaitAsync(ct);
            using var result = JsonDocument.Parse(raw);
            var root = result.RootElement;
            if (root.TryGetProperty("exceptionDetails", out var details))
            {
                var error = details.TryGetProperty("exception", out var exception)
                            && exception.TryGetProperty("description", out var description)
                    ? description.GetString()
                    : details.GetProperty("text").GetString();
                throw new InvalidOperationException(Loc.Get("Jobs_BrowserJavaScriptFailed", error ?? details.GetRawText()));
            }
            return root.GetProperty("result").TryGetProperty("value", out var value) ? value.Clone() : default;
        }

        internal void Reset() => _controller!.CoreWebView2.Navigate("about:blank");

        public void Dispose()
        {
            try { _controller?.Close(); }
            catch (COMException ex)
            {
                Trace.TraceWarning($"[BackgroundJobs] Hidden WebView2 controller closed with an error: {ex.Message}");
            }
            finally
            {
                _controller = null;
                if (Host != 0 && !DestroyWindow(Host))
                    Trace.TraceWarning($"[BackgroundJobs] Could not destroy hidden browser window: {Marshal.GetLastWin32Error()}");
                Host = 0;
            }
        }

        private static nint CreateHost()
        {
            const uint toolWindowNoActivate = 0x08000080;
            const uint popup = 0x80000000;
            var host = CreateWindowEx(toolWindowNoActivate, "STATIC", null, popup,
                -32000, -32000, Width, Height, 0, 0, 0, 0);
            if (host == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return host;
        }

        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateWindowEx(uint exStyle, string className, string? windowName, uint style,
            int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(nint hwnd);
    }
#else
    internal Task<BrowserScriptResult> RunAsync(BrowserScriptProbe probe, string stateJson, Func<bool> stillRunnable, CancellationToken ct) =>
        Task.FromException<BrowserScriptResult>(new PlatformNotSupportedException(Loc.Get("Jobs_BrowserUnavailable")));

    public void Dispose() { }
#endif
}
