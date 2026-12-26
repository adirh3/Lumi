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
    /// <summary>A source returns a whole page of a list. A job's own script returns a short message and its state.</summary>
    private const int MaxSourceChars = 1024 * 1024;
    private readonly SemaphoreSlim _queue = new(1, 1);
    private HiddenView? _view;
    private IDisposable? _idleClose;
    private bool _active;
    private int _disposed;

    internal nint HostWindow => _view?.Host ?? 0; // Read on the UI thread.

    internal async Task<BrowserScriptResult> RunAsync(BrowserScriptProbe probe, string stateJson, Func<bool> stillRunnable, CancellationToken ct)
    {
        var (json, redirect) = await RunPageAsync(probe, stateJson, stillRunnable, isSource: false, ct);
        return redirect is null ? BrowserScriptResult.Parse(json!)
            : IsSignInPage(redirect) ? new(BrowserScriptOutcome.AuthRequired, redirect.Host)
            : throw new InvalidOperationException(Loc.Get("Jobs_BrowserRedirectBlocked"));
    }

    /// <summary>Runs a source's program in its page. Returns its JSON, or the address the page left for before it finished.</summary>
    internal Task<(string? Json, Uri? Redirect)> RunSourceAsync(BrowserScriptProbe probe, CancellationToken ct)
        => RunPageAsync(probe, "null", static () => true, isSource: true, ct);

    internal static bool IsSignInPage(Uri page) =>
        page.Host is "accounts.google.com" or "login.microsoftonline.com" or "login.live.com" or "login.microsoft.com";

    private async Task<(string? Json, Uri? Redirect)> RunPageAsync(
        BrowserScriptProbe probe, string stateJson, Func<bool> stillRunnable, bool isSource, CancellationToken ct)
    {
        await _queue.WaitAsync(ct);
        try
        {
            return await Dispatcher.UIThread.InvokeAsync(() => RunOnUiAsync(probe, stateJson, stillRunnable, isSource, ct));
        }
        finally
        {
            _queue.Release();
        }
    }

    private async Task<(string? Json, Uri? Redirect)> RunOnUiAsync(
        BrowserScriptProbe probe, string stateJson, Func<bool> stillRunnable, bool isSource, CancellationToken ct)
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
            var result = await view.ProbeAsync(target, probe, stateJson, stillRunnable, isSource, token);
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

        internal async Task<(string? Json, Uri? Redirect)> ProbeAsync(
            Uri target, BrowserScriptProbe probe, string stateJson, Func<bool> stillRunnable, bool isSource, CancellationToken ct)
        {
            // A source waits for the elements it reads, not for the page's images and ads. Its page also counts as
            // visible, in a window that stays hidden, because many lists only fill in while they are painted.
            _controller!.IsVisible = isSource;
            var web = _controller.CoreWebView2;
            var navigated = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var navigation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bool IsTarget(Uri page) => Uri.Compare(target, page, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0;
            ulong? navigationId = null;
            Uri? redirect = null;
            web.NavigationStarting += OnStarting;
            web.NavigationCompleted += OnCompleted;
            if (isSource) web.DOMContentLoaded += OnReady;
            try
            {
                web.Navigate(target.AbsoluteUri);
                var result = await navigated.Task.WaitAsync(navigation.Token);
                if (result is { IsSuccess: false })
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
                        return typeof json !== "string" ? null : json.length > {{(isSource ? MaxSourceChars : BrowserScriptResult.MaxResultChars)}} ? false : wellFormed(json);
                    })()
                    """, probe.TimeoutSeconds, navigation.Token);

                if (response.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException(Loc.Get(response.ValueKind == JsonValueKind.False
                        ? "Jobs_BrowserResultTooLarge" : "Jobs_BrowserInvalidResult"));
                return (response.GetString(), null);
            }
            catch (OperationCanceledException) when (redirect is not null && !ct.IsCancellationRequested)
            {
                return (null, redirect);
            }
            finally
            {
                web.NavigationStarting -= OnStarting;
                web.NavigationCompleted -= OnCompleted;
                web.DOMContentLoaded -= OnReady;
                if (_controller is not null) _controller.IsVisible = false;
            }

            void OnStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
            {
                // Ignore the blank navigation that cleared the last completed probe.
                if (navigationId is null && args.Uri == "about:blank")
                    return;
                // A site may send a source on to its real start page, by way of its login page when a session is renewed.
                // Once the script runs, it stays in the page whose account was checked.
                if (BrowserScriptProbe.TryGetUrl(args.Uri, out var uri) && (isSource ? !navigated.Task.IsCompleted : IsTarget(uri)))
                {
                    if (isSource || navigationId is null) navigationId = args.NavigationId;
                    if (isSource)
                    {
                        redirect = null;
                        navigation.CancelAfter(Timeout.Infinite);
                    }
                    return;
                }

                args.Cancel = true;
                if (redirect is not null)
                    return;
                redirect = Uri.TryCreate(args.Uri, UriKind.Absolute, out var page) ? page : target;
                navigation.Cancel();
            }

            void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
            {
                if (args.NavigationId == navigationId && !IsElsewhere())
                    navigated.TrySetResult(args);
            }

            void OnReady(object? sender, CoreWebView2DOMContentLoadedEventArgs args)
            {
                if (args.NavigationId == navigationId && !IsElsewhere())
                    navigated.TrySetResult(null);
            }

            // Only someone who has to sign in stays on another site. Anyone else is sent back within moments.
            bool IsElsewhere()
            {
                if (!isSource || !Uri.TryCreate(web.Source, UriKind.Absolute, out var page) || IsTarget(page))
                    return false;
                redirect = page;
                navigation.CancelAfter(TimeSpan.FromSeconds(5));
                return true;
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

    internal Task<(string? Json, Uri? Redirect)> RunSourceAsync(BrowserScriptProbe probe, CancellationToken ct) =>
        Task.FromException<(string?, Uri?)>(new PlatformNotSupportedException(Loc.Get("Jobs_BrowserUnavailable")));

    internal static bool IsSignInPage(Uri page) => false;

    public void Dispose() { }
#endif
}
