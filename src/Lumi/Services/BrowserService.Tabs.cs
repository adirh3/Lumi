using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
#if WINDOWS
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Lumi.Localization;
using Microsoft.Web.WebView2.Core;
#endif

namespace Lumi.Services;

public sealed record BrowserTabInfo(string Id, string Title, string Url, bool IsActive);

public sealed record BrowserScreenshot(string TabId, string Url, int Width, int Height, byte[] PngBytes);

#if WINDOWS
public sealed partial class BrowserService
{
    internal const int MaxScreenshotDimension = 2048;
    internal const int MaxScreenshotPngBytes = 3 * 1024 * 1024; // At most 4 MiB after base64 encoding.
    private const int MinScreenshotDimension = 1024;

    // The per-chat service coordinates tabs. Each leaf reuses the existing controller and automation code.
    private readonly BrowserService? _tabOwner;
    private readonly List<BrowserService> _tabs = [];
    private readonly object _tabsSync = new();
    private BrowserService? _activeTab;
    private readonly string? _userDataFolderOverride;
    private bool _panelVisible;
    private System.Drawing.Rectangle _tabBounds;
    private int _tabCornerRadius;
    private double? _panelScale;
    // Tab: the controller this service last scaled. A new controller's getter can report 1 while its page renders
    // at the monitor's scale, so only a scaled controller's getter is a reliable reference.
    private CoreWebView2Controller? _scaledController;
    // Hidden WebView2 pages report visibilityState 'hidden' and pause requestAnimationFrame, so
    // single-page apps stop rendering. While a chat's browser tools run, its hidden active tab keeps
    // rendering outside the parent's client area: visible to Chromium, but never drawn over the app.
    // Rendering lasts while any call is in flight and for a grace period after the last one. An animated page
    // costs as much offscreen as in the panel, and resuming after a gap only waits for a frame, so the period only
    // bridges the model's think time between the calls of a turn; the end of the turn ends it sooner.
    internal static readonly TimeSpan DefaultBackgroundRenderingGrace = TimeSpan.FromSeconds(30);
    private static readonly System.Drawing.Size DefaultBackgroundViewport = new(1280, 800);
    private static readonly System.Drawing.Size MinBackgroundViewport = new(320, 240);
    private const int ResumedFrameTimeoutMs = 1000;
    // Two animation frames: the second callback runs only once the frame after the first one was produced.
    private const string ResumedFrameProbe =
        "{\"expression\":\"new Promise(r => requestAnimationFrame(() => requestAnimationFrame(() => r(true))))\"," +
        "\"awaitPromise\":true,\"returnByValue\":true}";
    private int _backgroundRenderingCalls;
    private Avalonia.Threading.DispatcherTimer? _backgroundRenderingTimer;
    private List<(CoreWebView2Deferral Deferral, CoreWebView2PermissionRequestedEventArgs Request, long Document)>? _heldPermissionRequests;
    // Tab: kinds of default permission prompts the panel showed that may still be unanswered.
    private HashSet<CoreWebView2PermissionKind>? _panelPromptKinds;
    // Tab: the panel released a request held for a page since replaced, which can't tell whether it was answered.
    private bool _replacedPagePrompt;
    // Tab: unlike _documentVersion, changes only once a new document replaces the page.
    private long _loadedDocuments;
    // Tab: the controller last made visible, to tell a resumed page from one that kept rendering.
    private CoreWebView2Controller? _shownController;
    private Task? _resumedFrame = Task.CompletedTask;
    private string _tabUrl = "about:blank";
    private string _tabTitle = "";
    private bool _isNavigating;
    private long _documentVersion;
    private ulong _navigationId;

    public BrowserService() : this((string?)null) { }

    internal BrowserService(string? userDataFolder)
    {
        _userDataFolderOverride = userDataFolder;
        _activeTab = new BrowserService(this);
        _tabs.Add(_activeTab);
    }

    private BrowserService(BrowserService owner)
    {
        _tabOwner = owner;
    }

    public string TabId { get; } = "tab-" + Guid.NewGuid().ToString("N");
    public string ActiveTabId => CaptureActiveTab().TabId;
    public event Action? TabsChanged;
    internal event Action<string>? CommentMessage;

    internal long? CommentDocument => _activeTab is { _initialized: true, _isNavigating: false } tab
        ? tab._documentVersion : null;

    internal Task<string> RunCommentScriptAsync(string tabId, string script)
    {
        var tab = ResolveTab(tabId);
        return tab._webView is { } view
            ? view.ExecuteScriptAsync(script).WaitAsync(TimeSpan.FromSeconds(5))
            : throw new InvalidOperationException("The browser tab is not ready.");
    }

    private void OnCommentMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_tabOwner?.CommentMessage is not { } receive || !ReferenceEquals(this, _tabOwner._activeTab)
            || !ReferenceEquals(sender, _webView) || _isNavigating)
            return;
        // Other pages may post JSON objects instead of strings.
        if (NativeBrowserLogic.TryReadString(e.WebMessageAsJson, out var text)
            && text?.StartsWith(BrowserCommentScript.Prefix, StringComparison.Ordinal) == true)
            receive(text);
    }

    /// <summary>Owner: how long the active tab keeps rendering after the last browser call of a hidden chat.</summary>
    internal TimeSpan BackgroundRenderingGrace { get; set; } = DefaultBackgroundRenderingGrace;

    /// <summary>Owner, tests only: replaces the scale of the window hosting the browser.</summary>
    internal double? HostScaleOverride { get; set; }

    public IReadOnlyList<BrowserTabInfo> Tabs
    {
        get
        {
            var owner = _tabOwner ?? this;
            lock (owner._tabsSync)
                return owner._tabs.Select(t => new BrowserTabInfo(
                    t.TabId, t._tabTitle, t._tabUrl, ReferenceEquals(t, owner._activeTab))).ToArray();
        }
    }

    private BrowserService CaptureActiveTab()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (_tabOwner is not null)
            return this;
        lock (_tabsSync)
            return _activeTab ?? throw new InvalidOperationException("No browser tab is available.");
    }

    private BrowserService ResolveTab(string? tabId)
    {
        var owner = _tabOwner ?? this;
        ObjectDisposedException.ThrowIf(owner._isDisposed, owner);
        lock (owner._tabsSync)
            return string.IsNullOrWhiteSpace(tabId)
                ? owner._activeTab ?? throw new InvalidOperationException("No browser tab is available.")
                : owner._tabs.FirstOrDefault(t => t.TabId == tabId)
                    ?? throw new InvalidOperationException($"Browser tab '{tabId}' is closed or does not exist.");
    }

    private void NotifyTabChanged()
    {
        var owner = _tabOwner ?? this;
        if (owner._isDisposed)
            return;
        owner.TabsChanged?.Invoke();
        owner.UrlChanged?.Invoke();
    }

    private void ApplyTabPresentation()
    {
        BrowserService[] tabs;
        lock (_tabsSync)
            tabs = _tabs.ToArray();
        var scale = TabScale;
        foreach (var tab in tabs)
        {
            var isActive = ReferenceEquals(tab, _activeTab);
            var offscreen = tab.IsRenderingOffscreen;
            var shown = _panelVisible && isActive;
            var visible = offscreen || shown;
            var viewport = offscreen ? _liveView?.DeviceViewport : null;
            tab.SetParentHwnd(_pendingParentHwnd);
            tab.SyncRasterizationScale(viewport?.Scale ?? scale);
            // Hide before moving back to the panel area, so an offscreen-rendering tab never flashes over the app.
            if (!visible)
                tab.SetControllerVisible(false);
            if (offscreen)
            {
                // Child windows are clipped to their parent's client area, so the page renders without being drawn.
                tab.CloseDefaultDownloadDialog();
                var size = viewport?.Size ?? GetBackgroundViewport(_tabBounds.Size, scale);
                tab.SetBounds(-size.Width - 64, 0, size.Width, size.Height);
            }
            else if (_tabBounds.Width > 0 && _tabBounds.Height > 0)
                tab.SetBounds(_tabBounds.X, _tabBounds.Y, _tabBounds.Width, _tabBounds.Height, _tabCornerRadius);
            if (visible)
                tab.SetControllerVisible(true);
            var controller = visible ? tab._controller : null;
            // A page that resumes rendering offscreen has drawn no frame since it was hidden.
            if (offscreen && controller is not null && !ReferenceEquals(tab._shownController, controller))
                tab._resumedFrame = null;
            tab._shownController = controller;
            if (shown)
                tab.ReleaseHeldPermissionRequests();
        }
        _liveView?.Sync();
    }

    // Owner: the panel is hidden, but a browser call in flight or a recent one keeps the active tab rendering offscreen.
    private bool IsBackgroundRendering =>
        !_panelVisible && (_liveView is not null || _backgroundRenderingCalls > 0 || _backgroundRenderingTimer is { IsEnabled: true });

    // Tab: the active tab of a hidden panel renders offscreen while the browser is in use, unless a prompt the panel
    // showed may still be unanswered: the prompt would show beside another chat. WebView2's default download dialog
    // is also a top-level popup, placed next to the page rather than clipped to the parent, so it must not open then.
    private bool IsRenderingOffscreen =>
        _tabOwner is { IsBackgroundRendering: true } owner && ReferenceEquals(owner._activeTab, this) &&
        !MayHavePanelPrompt;

    // Tab: a prompt the panel showed may still be open.
    private bool MayHavePanelPrompt => _panelPromptKinds is not null || _replacedPagePrompt;

    // Tab: the active tab of a visible browser panel.
    private bool IsShownInPanel =>
        _tabOwner is { _panelVisible: true } owner && ReferenceEquals(owner._activeTab, this);

    // Owner: the panel's scale once it was laid out; before that, the scale of the window hosting the browser.
    private double TabScale => _panelScale is { } scale && scale > 0 ? scale : HostScale;

    private double HostScale
    {
        get
        {
            if (HostScaleOverride is { } scale && scale > 0)
                return scale;
            // A chat that was never shown has no panel parent; its tab falls back to the main window.
            var parent = _pendingParentHwnd != IntPtr.Zero ? _pendingParentHwnd : _activeTab?._pendingParentHwnd ?? IntPtr.Zero;
            var window = parent == IntPtr.Zero ? IntPtr.Zero : GetAncestor(parent, GetAncestorRoot);
            var dpi = window == IntPtr.Zero ? 0 : GetDpiForWindow(window);
            return dpi > 0 ? dpi / 96.0 : 1;
        }
    }

    private void CloseDefaultDownloadDialog()
    {
        var webView = _webView;
        if (webView is not null)
            InvokeOnLiveController("download dialog close", () =>
            {
                if (webView.IsDefaultDownloadDialogOpen)
                    webView.CloseDefaultDownloadDialog();
            });
    }

    // WebView2's permission prompt is also a top-level popup, and a hidden page's pending request prompts as soon
    // as the page becomes visible, offscreen included. Requests are therefore held until the tab is shown in the
    // panel; to the page, a held request looks like the pending request of a hidden page. A prompt the panel
    // showed stays open, only hidden, when the panel hides, so the tab doesn't render offscreen until it's answered.
    private void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
    {
        if (IsShownInPanel)
            NotePanelPrompt(e, pageReplaced: false);
        else
            (_heldPermissionRequests ??= []).Add((e.GetDeferral(), e, _loadedDocuments));
        _tabOwner?._liveView?.Sync();
    }

    // WebView2 shows no prompt for notifications or autoplay. A replaced page can't be asked whether its request was
    // answered, so only a prompt window keeps the tab hidden for it.
    private void NotePanelPrompt(CoreWebView2PermissionRequestedEventArgs request, bool pageReplaced)
    {
        if (request.State != CoreWebView2PermissionState.Default ||
            request.PermissionKind is CoreWebView2PermissionKind.Notifications or CoreWebView2PermissionKind.Autoplay)
            return;
        if (pageReplaced)
            _replacedPagePrompt = true;
        else
            (_panelPromptKinds ??= []).Add(request.PermissionKind);
    }

    private void ReleaseHeldPermissionRequests()
    {
        if (_heldPermissionRequests is not { } requests)
            return;
        _heldPermissionRequests = null;
        foreach (var (deferral, request, document) in requests)
        {
            var pageReplaced = document != _loadedDocuments;
            InvokeOnLiveController("permission request release", () =>
            {
                NotePanelPrompt(request, pageReplaced);
                deferral.Complete();
            });
        }
    }

    // Tab: a new document has none of the previous one's prompts, and held requests are now the previous one's.
    private void OnContentLoading(object? sender, CoreWebView2ContentLoadingEventArgs e)
    {
        _loadedDocuments++;
        if (!MayHavePanelPrompt)
            return;
        _panelPromptKinds = null;
        _replacedPagePrompt = false;
        if (_tabOwner is { _isDisposed: false } owner)
            owner.ApplyTabPresentation();
    }

    // navigator.permissions.query descriptors for the prompted kinds; other kinds stay unanswered until navigation.
    private static readonly Dictionary<CoreWebView2PermissionKind, string> PermissionQueries = new()
    {
        [CoreWebView2PermissionKind.Microphone] = "{name:'microphone'}",
        [CoreWebView2PermissionKind.Camera] = "{name:'camera'}",
        [CoreWebView2PermissionKind.Geolocation] = "{name:'geolocation'}",
        [CoreWebView2PermissionKind.ClipboardRead] = "{name:'clipboard-read'}",
        [CoreWebView2PermissionKind.LocalFonts] = "{name:'local-fonts'}",
        [CoreWebView2PermissionKind.MidiSystemExclusiveMessages] = "{name:'midi',sysex:true}",
        [CoreWebView2PermissionKind.WindowManagement] = "{name:'window-management'}",
    };

    // Tab, UI thread: forgets the panel's prompts once none can still be open. WebView2 reports no answer, so a
    // prompt counts as answered only when no prompt window is left and the page reads granted or denied for every
    // prompted kind. A dismissed prompt leaves 'prompt', which keeps the tab hidden until the page navigates.
    private async Task ForgetAnsweredPanelPromptsAsync()
    {
        if (!MayHavePanelPrompt || _tabOwner is not { } owner || _webView is not { } webView)
            return;
        var panelVisible = owner._panelVisible;
        var kinds = _panelPromptKinds;
        var version = _documentVersion;
        uint browserProcessId;
        try { browserProcessId = webView.BrowserProcessId; }
        catch (Exception ex) when (IsWebViewInvalidState(ex)) { return; }
        if (HasPermissionPromptWindow(browserProcessId, owner._pendingParentHwnd))
            return;
        _replacedPagePrompt = false;
        if (kinds is null)
            return;
        var prompted = kinds.ToArray();
        foreach (var kind in prompted)
        {
            if (!PermissionQueries.TryGetValue(kind, out var descriptor) || !await IsPermissionDecidedAsync(descriptor))
                return;
        }
        System.Diagnostics.Debug.Assert(Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
        if (owner._panelVisible == panelVisible && _documentVersion == version && ReferenceEquals(_panelPromptKinds, kinds) &&
            kinds.SetEquals(prompted) && !HasPermissionPromptWindow(browserProcessId, owner._pendingParentHwnd))
            _panelPromptKinds = null;
    }

    private async Task<bool> IsPermissionDecidedAsync(string descriptor)
    {
        var parameters = "{\"expression\":" + JsonQuote($"navigator.permissions.query({descriptor}).then(s => s.state)") +
            ",\"awaitPromise\":true,\"returnByValue\":true}";
        try
        {
            var json = await CallPageAsync(view => view.CallDevToolsProtocolMethodAsync("Runtime.evaluate", parameters),
                ResumedFrameTimeoutMs);
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("result", out var result) &&
                result.TryGetProperty("value", out var value) &&
                value.ValueKind == System.Text.Json.JsonValueKind.String &&
                value.GetString() is "granted" or "denied";
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Browser tab {TabId} permission state is unknown: {ex.Message}");
            return false;
        }
    }

    // A default permission prompt is a top-level browser-process window owned by the window hosting the page, and
    // it survives hiding the page. Tabs share the browser process, so any such window counts for every tab.
    private static bool HasPermissionPromptWindow(uint browserProcessId, IntPtr parentHwnd)
    {
        var root = parentHwnd == IntPtr.Zero ? IntPtr.Zero : GetAncestor(parentHwnd, GetAncestorRoot);
        if (root == IntPtr.Zero)
            return true;
        var found = false;
        var className = new System.Text.StringBuilder(32);
        EnumWindows((window, _) =>
        {
            if (GetWindow(window, GetWindowOwner) != root ||
                GetWindowThreadProcessId(window, out var processId) == 0 || processId != browserProcessId)
                return true;
            className.Clear();
            found = GetClassName(window, className, className.Capacity) > 0 &&
                className.ToString() == "Chrome_WidgetWin_1";
            return !found;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// Runs a browser call of this chat. While the browser panel is hidden, for example when the chat isn't
    /// displayed, the active tab keeps rendering offscreen during every call in flight and for
    /// <see cref="BackgroundRenderingGrace"/> after the last one, unless <see cref="EndBackgroundRenderingTail"/>
    /// ends it sooner. With <paramref name="waitForFrame"/>, a call on a page that has just resumed rendering first
    /// waits for it to draw a frame. Safe to call from any thread.
    /// </summary>
    internal async Task<T> KeepRenderingDuringAsync<T>(Func<Task<T>> call, bool waitForFrame = true)
    {
        var owner = _tabOwner ?? this;
        var acquired = false;
        try
        {
            var resumedFrame = await RunOnUiThreadAsync(() =>
            {
                if (owner._isDisposed)
                    return Task.FromResult<Task?>(null);
                if (owner._liveView?.ControlReleased is { } handoff)
                    return Task.FromResult<Task?>(handoff);
                owner._backgroundRenderingCalls++;
                acquired = true;
                owner._liveView?.Sync();
                return owner.ResumeBackgroundRenderingAsync();
            }).ConfigureAwait(false);
            if (!acquired && resumedFrame is not null)
            {
                await resumedFrame.WaitAsync(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
                throw new InvalidOperationException("The user took control of the browser. No action ran. Observe the current page before continuing.");
            }
            if (waitForFrame && resumedFrame is not null)
                await resumedFrame.ConfigureAwait(false);
            return await call().ConfigureAwait(false);
        }
        finally
        {
            if (acquired)
                owner.ReleaseBackgroundRendering();
        }
    }

    // Owner, UI thread, with a call in flight: returns the first frame of an active tab that renders offscreen.
    // Waiting for it starts as soon as the page resumes, so calls that don't wait find it drawn later.
    private async Task<Task?> ResumeBackgroundRenderingAsync()
    {
        _backgroundRenderingTimer?.Stop();
        if (_panelVisible)
            return null;
        if (_activeTab is { MayHavePanelPrompt: true } prompted)
            await prompted.ForgetAnsweredPanelPromptsAsync();
        if (_isDisposed || _panelVisible)
            return null;
        ApplyTabPresentation();
        return _activeTab is { IsRenderingOffscreen: true } tab ? tab.WaitForResumedFrameAsync() : null;
    }

    // Owner, any thread: the last call to end starts the grace period.
    private void ReleaseBackgroundRendering()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(ReleaseBackgroundRendering);
            return;
        }
        if (_isDisposed || _backgroundRenderingCalls == 0 || --_backgroundRenderingCalls > 0)
            return;
        if (_liveView is not null)
            ApplyTabPresentation();
        if (BackgroundRenderingGrace > TimeSpan.Zero)
        {
            var timer = _backgroundRenderingTimer ??= CreateBackgroundRenderingTimer();
            timer.Interval = BackgroundRenderingGrace;
            timer.Start();
        }
        else if (!_panelVisible)
            ApplyTabPresentation();
    }

    private Avalonia.Threading.DispatcherTimer CreateBackgroundRenderingTimer()
    {
        var timer = new Avalonia.Threading.DispatcherTimer();
        timer.Tick += (_, _) => StopBackgroundRenderingTail();
        return timer;
    }

    /// <summary>
    /// Ends the grace period after this chat's last browser call, for example when its turn is over; calls still
    /// in flight keep the page rendering. Safe to call from any thread.
    /// </summary>
    internal void EndBackgroundRenderingTail()
    {
        var owner = _tabOwner ?? this;
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            owner.StopBackgroundRenderingTail();
        else
            Avalonia.Threading.Dispatcher.UIThread.Post(owner.StopBackgroundRenderingTail);
    }

    private void StopBackgroundRenderingTail()
    {
        if (_backgroundRenderingTimer is not { IsEnabled: true } timer)
            return;
        timer.Stop();
        if (!_isDisposed && !_panelVisible)
            ApplyTabPresentation();
    }

    // The timer's tick references this service, so a running timer would keep a disposed browser alive.
    private void StopBackgroundRendering()
    {
        _backgroundRenderingCalls = 0;
        _backgroundRenderingTimer?.Stop();
        _backgroundRenderingTimer = null;
    }

    // Tab, UI thread: completes once the page that resumed rendering offscreen drew a frame, or after a second.
    private Task WaitForResumedFrameAsync() => _resumedFrame ??= WaitForRenderedFrameAsync();

    private async Task WaitForRenderedFrameAsync()
    {
        if (_webView is null)
            return;
        try
        {
            await CallPageAsync(view => view.CallDevToolsProtocolMethodAsync("Runtime.evaluate", ResumedFrameProbe),
                ResumedFrameTimeoutMs).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Best effort: a page that draws no frame in time is used as it is.
            System.Diagnostics.Debug.WriteLine($"Browser tab {TabId} drew no frame after resuming: {ex.Message}");
        }
    }

    // Like InvokeOnUiThreadAsync, but an awaiting caller doesn't continue on the UI thread.
    private static Task<T> RunOnUiThreadAsync<T>(Func<Task<T>> func)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            return func();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            try { completion.TrySetResult(await func()); }
            catch (Exception ex) { completion.TrySetException(ex); }
        });
        return completion.Task;
    }

    // The last panel size keeps the page layout (and the model's element numbers) stable across chat
    // switches; a desktop-sized viewport is used when the panel was never laid out at a usable size.
    internal static System.Drawing.Size GetBackgroundViewport(System.Drawing.Size panelSize, double scale)
    {
        if (panelSize.Width >= MinBackgroundViewport.Width * scale && panelSize.Height >= MinBackgroundViewport.Height * scale)
            return panelSize;
        return new System.Drawing.Size(
            (int)Math.Round(DefaultBackgroundViewport.Width * scale),
            (int)Math.Round(DefaultBackgroundViewport.Height * scale));
    }

    private async Task<BrowserService> CreateTabAsync(bool activate, bool initialize)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        var tab = new BrowserService(this) { _isDark = _isDark };
        tab.SetParentHwnd(_pendingParentHwnd);
        lock (_tabsSync)
        {
            _tabs.Add(tab);
            if (activate)
                _activeTab = tab;
        }
        ApplyTabPresentation();
        NotifyTabChanged();
        if (initialize)
        {
            try
            {
                await tab.EnsureInitializedAsync();
            }
            catch
            {
                bool stillOpen;
                lock (_tabsSync)
                    stillOpen = _tabs.Contains(tab);
                if (stillOpen)
                    await CloseTabAsync(tab);
                throw;
            }
        }
        return tab;
    }

    /// <summary>Opens a new tab and shows it. The service returned is that tab alone, whichever one is active later.</summary>
    internal Task<BrowserService> OpenTabAsync() =>
        InvokeOnUiThreadAsync(() => (_tabOwner ?? this).CreateTabAsync(activate: true, initialize: true));

    private async Task CloseTabAsync(BrowserService tab)
    {
        lock (_tabsSync)
        {
            if (!_tabs.Remove(tab))
                throw new InvalidOperationException($"Browser tab '{tab.TabId}' is already closed.");
            if (_tabs.Count == 0 && !_isDisposed)
            {
                var replacement = new BrowserService(this) { _isDark = _isDark };
                replacement.SetParentHwnd(_pendingParentHwnd);
                _tabs.Add(replacement);
            }
            if (ReferenceEquals(_activeTab, tab))
                _activeTab = _tabs.LastOrDefault();
        }
        _liveView?.ForgetDownload(tab.TabId);
        tab.SetControllerVisible(false);
        ApplyTabPresentation();
        NotifyTabChanged();
        await tab.DisposeAsync();
    }

    public async Task<string> ManageTabsAsync(string action, string? tabId = null, string? url = null)
    {
        var owner = _tabOwner ?? this;
        var requestedTab = action.Trim().ToLowerInvariant() is "close" or "switch"
            ? owner.ResolveTab(tabId) : null;
        return await InvokeOnUiThreadAsync(async () =>
        {
            ObjectDisposedException.ThrowIf(owner._isDisposed, owner);
            switch (action.Trim().ToLowerInvariant())
            {
                case "list":
                    break;
                case "new":
                    var tab = await owner.CreateTabAsync(activate: true, initialize: true);
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        var result = await tab.OpenAndSnapshotAsync(url);
                        return owner.FormatTabs() + "\n\n" + result;
                    }
                    break;
                case "switch":
                    lock (owner._tabsSync)
                    {
                        if (!owner._tabs.Contains(requestedTab!))
                            throw new InvalidOperationException("The requested browser tab was closed.");
                        owner._activeTab = requestedTab;
                    }
                    owner.ApplyTabPresentation();
                    owner.NotifyTabChanged();
                    await requestedTab!.EnsureInitializedAsync();
                    break;
                case "close":
                    await owner.CloseTabAsync(requestedTab!);
                    _ = owner.InitializeActiveTabAfterCloseAsync();
                    break;
                default:
                    return "Error: Unsupported tab action. Use list, new, switch, or close.";
            }
            return owner.FormatTabs();
        });
    }

    private string FormatTabs() => string.Join("\n", Tabs.Select(t =>
        $"{(t.IsActive ? "*" : " ")} {t.Id} | {(string.IsNullOrWhiteSpace(t.Title) ? "New tab" : t.Title)} | {t.Url}"));

    private async Task InitializeActiveTabAfterCloseAsync()
    {
        var next = _activeTab;
        if (next is null || next._initialized)
            return;
        try { await next.EnsureInitializedAsync(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            System.Diagnostics.Debug.WriteLine($"Browser tab initialization after close failed: {ex}");
            if (!_isDisposed && ReferenceEquals(next, _activeTab))
                BrowserError?.Invoke(Loc.Get("Browser_InitializationFailed", ex.Message));
        }
    }

    public async Task<BrowserScreenshot> CaptureScreenshotAsync(string? tabId = null)
    {
        var tab = ResolveTab(tabId);
        if (!tab._initialized)
            throw new InvalidOperationException($"Tab {tab.TabId} is not initialized. Open a page and show the browser before capturing.");
        if (!await tab._actionLock.WaitAsync(TimeSpan.FromSeconds(10)))
            throw new InvalidOperationException($"Tab {tab.TabId} is busy. Wait for its current browser action to finish before capturing.");
        try
        {
            var screenshot = await InvokeOnUiThreadAsync(async () =>
            {
                ObjectDisposedException.ThrowIf(tab._isDisposed, tab);
                var controller = tab._controller
                    ?? throw new InvalidOperationException($"Tab {tab.TabId} has no initialized controller.");
                var webView = tab._webView
                    ?? throw new InvalidOperationException($"Tab {tab.TabId} has no initialized document.");
                if (!controller.IsVisible)
                    throw new InvalidOperationException($"Tab {tab.TabId} is hidden. Switch to this tab and show the browser panel before capturing.");
                if (controller.Bounds.Width < 1 || controller.Bounds.Height < 1)
                    throw new InvalidOperationException($"Tab {tab.TabId} has no usable viewport. Show and resize the browser panel.");
                if (tab._isNavigating)
                    throw new InvalidOperationException($"Tab {tab.TabId} is navigating. Wait for the page to load before capturing.");
                var version = tab._documentVersion;
                var url = webView.Source;
                var bytes = await CapturePngAsync(webView).WaitAsync(TimeSpan.FromSeconds(10));
                if (tab._isDisposed || tab._documentVersion != version || !controller.IsVisible)
                    throw new InvalidOperationException($"Tab {tab.TabId} closed, navigated, or became hidden during capture. Show and observe the tab before capturing again.");
                if (bytes.Length < 24 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                    throw new InvalidOperationException("WebView2 did not return a valid PNG screenshot.");
                var width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
                var height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
                if (width < 1 || height < 1)
                    throw new InvalidOperationException("WebView2 returned an empty screenshot.");
                return new BrowserScreenshot(tab.TabId, url, width, height, bytes);
            });
            return await Task.Run(() => PrepareScreenshotForModel(screenshot));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or TimeoutException)
        {
            throw new InvalidOperationException(
                $"Could not capture tab {tab.TabId}: {ex.Message} Show the tab and wait for loading to finish before trying again.", ex);
        }
        finally
        {
            tab._actionLock.Release();
        }
    }

    internal static BrowserScreenshot PrepareScreenshotForModel(BrowserScreenshot screenshot)
    {
        var originalLongestEdge = Math.Max(screenshot.Width, screenshot.Height);
        if (originalLongestEdge <= MaxScreenshotDimension && screenshot.PngBytes.Length <= MaxScreenshotPngBytes)
            return screenshot;

        using var input = new MemoryStream(screenshot.PngBytes);
        using var original = Image.FromStream(input);
        var longestEdge = Math.Min(originalLongestEdge, MaxScreenshotDimension);
        var minimumEdge = Math.Min(originalLongestEdge, MinScreenshotDimension);
        while (true)
        {
            var scale = (double)longestEdge / originalLongestEdge;
            var width = Math.Max(1, (int)Math.Round(screenshot.Width * scale));
            var height = Math.Max(1, (int)Math.Round(screenshot.Height * scale));
            using var resized = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(resized))
            using (var attributes = new ImageAttributes())
            {
                graphics.CompositingMode = CompositingMode.SourceCopy;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                attributes.SetWrapMode(WrapMode.TileFlipXY);
                graphics.DrawImage(original, new Rectangle(0, 0, width, height),
                    0, 0, original.Width, original.Height, GraphicsUnit.Pixel, attributes);
            }

            using var output = new MemoryStream();
            resized.Save(output, ImageFormat.Png);
            if (output.Length <= MaxScreenshotPngBytes)
                return screenshot with { Width = width, Height = height, PngBytes = output.ToArray() };
            if (longestEdge <= minimumEdge)
                throw new InvalidOperationException(
                    "Screenshot exceeds the 3 MiB PNG budget at a readable size. Narrow the browser panel or use look/find to inspect text.");

            // Render each attempt from the original, not from a previously downscaled image.
            var reduction = Math.Min(0.9, Math.Sqrt((double)MaxScreenshotPngBytes / output.Length) * 0.95);
            longestEdge = Math.Max(minimumEdge, (int)(longestEdge * reduction));
        }
    }

    private static async Task<byte[]> CapturePngAsync(CoreWebView2 webView)
    {
        using var stream = new MemoryStream();
        await webView.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
        return stream.ToArray();
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        _isNavigating = true;
        _navigationId = e.NavigationId;
        _documentVersion++;
        _tabOwner?._liveView?.Sync();
    }

    private void OnDocumentTitleChanged(object? sender, object e)
    {
        _tabTitle = _webView?.DocumentTitle ?? "";
        NotifyTabChanged();
    }

    private async void OnWindowCloseRequested(object? sender, object e)
    {
        if (_isDisposed || _tabOwner is null || _tabOwner._isDisposed)
            return;
        try
        {
            await _tabOwner.CloseTabAsync(this);
            _ = _tabOwner.InitializeActiveTabAfterCloseAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            System.Diagnostics.Debug.WriteLine($"Browser popup close failed: {ex}");
            _tabOwner.BrowserError?.Invoke($"Could not close popup: {ex.Message}");
        }
    }

    public event Action<string>? BrowserError;
}
#endif
