using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Services;

namespace Lumi.Views;

public partial class BrowserView : UserControl
{
    public static readonly StyledProperty<bool> ShowBrowserChromeProperty =
        AvaloniaProperty.Register<BrowserView, bool>(nameof(ShowBrowserChrome), true);

    public bool ShowBrowserChrome
    {
        get => GetValue(ShowBrowserChromeProperty);
        set => SetValue(ShowBrowserChromeProperty, value);
    }

    internal readonly record struct NativeWebViewLayout(
        int X,
        int Y,
        int Width,
        int Height,
        int CornerRadiusPx,
        double RasterizationScale);

    private Border? _loadingOverlay;
    private Border? _cookieOnboardingOverlay;
    private StackPanel? _profilePicker;
    private StackPanel? _importProgressPanel;
    private TextBlock? _importStatusText;
    private StackPanel? _onboardingActions;
    private TextBlock? _urlText;
    private Button? _copyUrlButton;
    private string? _shownUrl;
    private DispatcherTimer? _urlCopiedTimer;
    private Run? _urlHostRun;
    private Run? _urlRestRun;
    private PathIcon? _urlIcon;
    private Border? _urlBar;
    private StackPanel? _tabsPanel;
    private ScrollViewer? _tabsScroller;
    private Grid? _tabStripRow;
    private Button? _newTabButton;
    private TextBlock? _browserErrorText;
    private BrowserService? _browserService;
    private DataStore? _dataStore;
    private bool _isInitialized;
    private bool _isImportInProgress;
    private BrowserCookieService.BrowserProfile? _selectedProfile;
    private Action? _urlChangedHandler;

    public BrowserView()
    {
        InitializeComponent();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
        _loadingOverlay = this.FindControl<Border>("LoadingOverlay");
        _cookieOnboardingOverlay = this.FindControl<Border>("CookieOnboardingOverlay");
        _profilePicker = this.FindControl<StackPanel>("ProfilePicker");
        _importProgressPanel = this.FindControl<StackPanel>("ImportProgressPanel");
        _importStatusText = this.FindControl<TextBlock>("ImportStatusText");
        _onboardingActions = this.FindControl<StackPanel>("OnboardingActions");
        _urlText = this.FindControl<TextBlock>("UrlText");
        _copyUrlButton = this.FindControl<Button>("CopyUrlButton");
        _urlHostRun = _urlText?.Inlines?.ElementAtOrDefault(0) as Run;
        _urlRestRun = _urlText?.Inlines?.ElementAtOrDefault(1) as Run;
        _urlIcon = this.FindControl<PathIcon>("UrlIcon");
        _urlBar = this.FindControl<Border>("UrlBar");
        _tabsPanel = this.FindControl<StackPanel>("BrowserTabs");
        _tabsScroller = this.FindControl<ScrollViewer>("BrowserTabsScroller");
        _tabStripRow = this.FindControl<Grid>("TabStripRow");
        _newTabButton = this.FindControl<Button>("NewBrowserTab");
        _browserErrorText = this.FindControl<TextBlock>("BrowserErrorText");
        _tabHitTheme = this.TryFindResource("BrowserTabHitTheme", out var theme) ? theme as Avalonia.Styling.ControlTheme : null;

        if (_tabStripRow is not null)
            _tabStripRow.SizeChanged += (_, e) =>
            {
                if (e.WidthChanged)
                    UpdateTabWidths();
            };
        _tabsScroller?.AddHandler(PointerWheelChangedEvent, OnTabStripWheel, RoutingStrategies.Tunnel);
        if (_tabsScroller is not null)
            _tabsScroller.ScrollChanged += (_, _) => UpdateTabStripFades();

#if !WINDOWS
        if (OperatingSystem.IsLinux() && this.FindControl<TextBlock>("CookieCopiedHint") is { } hint)
            hint.Text = Loc.Browser_LinuxTabSessionHint;
#endif
    }

    /// <summary>Binds a BrowserService and DataStore to this view. Can be called multiple times to switch between per-chat services.</summary>
    public void SetBrowserService(BrowserService browserService, DataStore dataStore)
    {
        // Each agent browser action shows the browser again; for the same browser the tabs then
        // update in place rather than being rebuilt under the pointer.
        ReleaseBrowserService(clearTabs: !ReferenceEquals(browserService, _browserService));
        _browserService = browserService;
        AttachComments();
#if !WINDOWS
        _browserService.UseHostLayerFor(this);
#endif
        _dataStore = dataStore;
        _isInitialized = false;
        _urlBar?.Classes.Set("motion-disabled", !AnimationsEnabled);
        _browserService.BrowserReady += OnBrowserReady;
        _browserService.TabsChanged += OnTabsChanged;
        _browserService.BrowserError += OnBrowserError;
        _urlChangedHandler = () => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_browserService, browserService))
                UpdateUrl();
        });
        _browserService.UrlChanged += _urlChangedHandler;
        UpdateTabs();
        SyncLiveBrowserButton();
        ShowBrowserError(null);

        // Pre-set the HWND so tools can trigger lazy initialization
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is not null)
        {
            var handle = topLevel.TryGetPlatformHandle();
            if (handle is not null)
                _browserService.SetParentHwnd(handle.Handle);
        }

        // If the new service is already initialized, update immediately
        if (_browserService.IsInitialized)
        {
            OnBrowserReady();
            UpdateUrl();
        }
        else
        {
            // Show loading overlay while initializing
            if (_loadingOverlay is not null)
                _loadingOverlay.IsVisible = true;
            ShowLocation("about:blank");
            TryInitialize();
        }
    }

    public void ClearBrowserService() => ReleaseBrowserService(clearTabs: true);

    private void ReleaseBrowserService(bool clearTabs)
    {
        if (clearTabs)
            DetachComments();
        if (_browserService is not null)
        {
            _browserService.BrowserReady -= OnBrowserReady;
            _browserService.TabsChanged -= OnTabsChanged;
            _browserService.BrowserError -= OnBrowserError;
            _browserService.SetControllerVisible(false);
            if (_urlChangedHandler is not null)
                _browserService.UrlChanged -= _urlChangedHandler;
        }

        _urlChangedHandler = null;
        _browserService = null;
        SyncLiveBrowserButton();
        _dataStore = null;
        _isInitialized = false;
        if (clearTabs)
            ClearTabChips();
    }

    /// <summary>Hides the current browser service's controller overlay.</summary>
    public void HideCurrentController()
    {
        ExitCommentMode();
        _browserService?.SetControllerVisible(false);
    }

    /// <summary>Shows the current browser service's controller overlay.</summary>
    public void ShowCurrentController()
    {
#if !WINDOWS
        _browserService?.UseHostLayerFor(this);
#endif
        _browserService?.SetControllerVisible(IsEffectivelyVisible && _cookieOnboardingOverlay?.IsVisible != true);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // Ensure HWND is set for lazy init
        if (_browserService is not null)
        {
#if !WINDOWS
            _browserService.UseHostLayerFor(this);
#endif
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is not null)
            {
                var handle = topLevel.TryGetPlatformHandle();
                if (handle is not null)
                    _browserService.SetParentHwnd(handle.Handle);
            }
        }

        // Keep WebView2 overlay in sync whenever Avalonia re-layouts
        LayoutUpdated += OnLayoutUpdated;

        TryInitialize();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        LayoutUpdated -= OnLayoutUpdated;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLayoutUpdated(object? sender, EventArgs e) => UpdateWebViewBounds();

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateWebViewBounds();
    }

    /// <summary>Called when visibility changes so we can update bounds or hide WebView2.</summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ShowBrowserChromeProperty)
        {
            if (_urlBar is not null)
                _urlBar.IsVisible = ShowBrowserChrome;
            UpdateWebViewBounds();
        }
        if (change.Property == IsVisibleProperty)
        {
            if (IsVisible)
            {
                TryInitialize();
                UpdateWebViewBounds();
                ShowCurrentController();
            }
            else
            {
                _browserService?.SetControllerVisible(false);
            }
        }
    }

    private async void TryInitialize()
    {
        if (_isInitialized || _browserService is null || !IsVisible) return;
        var service = _browserService;
        if (_browserService.IsInitialized)
        {
            OnBrowserReady();
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

#if WINDOWS
        var platformHandle = topLevel.TryGetPlatformHandle();
        if (platformHandle is null) return;
        var hwnd = platformHandle.Handle;
#else
        service.UseHostLayerFor(this);
        var hwnd = topLevel.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
#endif

        try
        {
            await service.InitializeAsync(hwnd);
            if (ReferenceEquals(service, _browserService))
                _isInitialized = true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"WebView2 init failed: {ex.Message}");
            if (ReferenceEquals(service, _browserService))
                ShowBrowserError(Loc.Get("Browser_InitializationFailed", ex.Message));
        }
    }

    private void OnBrowserReady()
    {
        var service = _browserService;
        Dispatcher.UIThread.Post(() =>
        {
            if (service is null || !ReferenceEquals(service, _browserService))
                return;
            if (_loadingOverlay is not null)
                _loadingOverlay.IsVisible = false;
            _isInitialized = true;

            // Show cookie onboarding if user hasn't imported yet
            if (ShowBrowserChrome && _dataStore is not null && !_dataStore.Data.Settings.HasImportedBrowserCookies)
                ShowCookieOnboarding();

            UpdateWebViewBounds();
            UpdateTabs();
            SyncLiveBrowserButton();
            UpdateUrl();
            SyncCommentPage();
        });
    }

    private void OnTabsChanged()
    {
        var service = _browserService;
        Dispatcher.UIThread.Post(() =>
        {
            if (service is null || !ReferenceEquals(service, _browserService))
                return;
            UpdateTabs();
            SyncLiveBrowserButton();
            UpdateUrl();
            SyncCommentPage();
            UpdateWebViewBounds();
        });
    }

    private void SyncLiveBrowserButton()
    {
#if WINDOWS
        this.FindControl<Button>("EndLiveBrowser")!.IsVisible = _browserService?.HasLiveView == true;
#endif
    }

    private void OnEndLiveBrowser(object? sender, RoutedEventArgs e)
    {
#if WINDOWS
        _browserService?.EndLiveView();
#endif
    }

    private async void OnNewTabClick(object? sender, RoutedEventArgs e)
        => await RunTabActionAsync("new");

    private async Task RunTabActionAsync(string action, string? tabId = null)
    {
        if (_liveBrowser is { } live)
        {
            if (action == "new")
                live.NewTabCommand.Execute(null);
            else if (live.State.Tabs.FirstOrDefault(t => t.Id == tabId) is { } tab)
                (action == "close" ? live.CloseTabCommand : live.ActivateTabCommand).Execute(tab);
            return;
        }
        var service = _browserService;
        if (service is null)
            return;
        try
        {
            var result = await service.ManageTabsAsync(action, tabId);
            if (ReferenceEquals(service, _browserService))
                ShowBrowserError(result.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ? result : null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (ReferenceEquals(service, _browserService))
                ShowBrowserError(ex.Message);
        }
    }

    private void OnBrowserError(string message)
    {
        var service = _browserService;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(service, _browserService))
                ShowBrowserError(message);
        });
    }

    private void ShowBrowserError(string? message)
    {
        if (_browserErrorText is null)
            return;
        _browserErrorText.Text = message;
        _browserErrorText.IsVisible = !string.IsNullOrEmpty(message);
    }

    private void UpdateUrl()
    {
        if (_browserService is not null)
            ShowLocation(_browserService.CurrentUrl);
    }

    private async void OnCopyUrlClick(object? sender, RoutedEventArgs e)
    {
        var url = _shownUrl;
        if (string.IsNullOrEmpty(url) || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;
        // An automation Invoke (screen readers, UI Automation) arrives inside an input-synchronous
        // call, where Windows refuses clipboard calls; write once that call has returned.
        await Task.Yield();
        try
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText(url));
            await clipboard.SetDataAsync(data);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Browser] Copying the address failed ({ex.GetType().Name}).");
            return;
        }
        if (string.Equals(url, _shownUrl, StringComparison.Ordinal))
            ShowUrlCopied(true);
    }

    private void ShowUrlCopied(bool copied)
    {
        _urlCopiedTimer?.Stop();
        _copyUrlButton?.Classes.Set("copied", copied);
        if (!copied)
            return;
        _urlCopiedTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1.6), DispatcherPriority.Normal,
            (_, _) => ShowUrlCopied(false));
        _urlCopiedTimer.Start();
    }

    /// <summary>Public method to force a bounds refresh from outside (e.g. after layout changes).</summary>
    public void RefreshBounds() => UpdateWebViewBounds();

    private void UpdateWebViewBounds()
    {
        if (_browserService is null || !_browserService.HasController) return;
        if (!IsEffectivelyVisible || Bounds.Width < 1 || Bounds.Height < 1)
        {
            // Not on screen — hide the native overlay
            _browserService.SetControllerVisible(false);
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

        var platformHandle = topLevel.TryGetPlatformHandle();
        if (platformHandle is not null)
            _browserService.SetParentHwnd(platformHandle.Handle);

        var layout = CalculateNativeWebViewLayout(topLevel);
        if (layout is null) return;

        _browserService.SyncRasterizationScale(layout.Value.RasterizationScale);
        _browserService.SetBounds(
            layout.Value.X,
            layout.Value.Y,
            layout.Value.Width,
            layout.Value.Height,
            layout.Value.CornerRadiusPx);
    }

    internal NativeWebViewLayout? CalculateNativeWebViewLayout(TopLevel topLevel)
    {
        var urlBarHeight = ShowBrowserChrome ? _urlBar?.Bounds.Height ?? 36.0 : 0;
        if (ShowBrowserChrome && urlBarHeight < 1)
            urlBarHeight = 36.0;

        var localWidth = Bounds.Width;
        var localContentHeight = Bounds.Height - urlBarHeight;
        if (localWidth < 1 || localContentHeight < 1)
            return null;

        var firstCorner = this.TranslatePoint(new Point(0, urlBarHeight), topLevel);
        var secondCorner = this.TranslatePoint(new Point(Bounds.Width, Bounds.Height), topLevel);
        if (firstCorner is null || secondCorner is null)
            return null;

        var left = Math.Min(firstCorner.Value.X, secondCorner.Value.X);
        var top = Math.Min(firstCorner.Value.Y, secondCorner.Value.Y);
        var right = Math.Max(firstCorner.Value.X, secondCorner.Value.X);
        var bottom = Math.Max(firstCorner.Value.Y, secondCorner.Value.Y);
        var transformedWidth = right - left;
        if (transformedWidth < 1)
            return null;

        var renderScaling = topLevel.RenderScaling;
        var uiScale = transformedWidth / localWidth;
        var rasterizationScale = renderScaling * uiScale;
        if (!double.IsFinite(rasterizationScale) || rasterizationScale <= 0)
            return null;

        var x = (int)Math.Floor(left * renderScaling);
        var y = (int)Math.Floor(top * renderScaling);
        var rightPx = (int)Math.Ceiling(right * renderScaling);
        var bottomPx = (int)Math.Ceiling(bottom * renderScaling);

        return new NativeWebViewLayout(
            x,
            y,
            Math.Max(1, rightPx - x),
            Math.Max(1, bottomPx - y),
            (int)Math.Round(13.0 * rasterizationScale),
            rasterizationScale);
    }

    // ── Cookie onboarding ──────────────────────────────────────────

    private void ShowCookieOnboarding()
    {
        if (_cookieOnboardingOverlay is null || _profilePicker is null) return;

        var browsers = BrowserCookieService.GetInstalledBrowsers();
        var profilesByBrowser = browsers
            .Select(b => (Browser: b, Profiles: BrowserCookieService.GetProfiles(b)))
            .Where(x => x.Profiles.Count > 0)
            .ToList();

        if (profilesByBrowser.Count == 0) return; // no browsers to import from

        // Mark as handled when shown the first time so it won't appear on every open.
        if (_dataStore is not null && !_dataStore.Data.Settings.HasImportedBrowserCookies)
        {
            _dataStore.Data.Settings.HasImportedBrowserCookies = true;
            _dataStore.Save();
        }

        // Hide WebView2 while onboarding is visible
        _browserService?.SetControllerVisible(false);

        _profilePicker.Children.Clear();
        _selectedProfile = null;
        _isImportInProgress = false;

        if (_onboardingActions is not null)
            _onboardingActions.IsVisible = true;
        if (_importProgressPanel is not null)
            _importProgressPanel.IsVisible = false;
        SetImportStatus(Loc.Browser_ImportPreparing);

        foreach (var (browser, profiles) in profilesByBrowser)
        {

            foreach (var profile in profiles)
            {
                var rb = new RadioButton
                {
                    Content = $"{browser.Name} — {profile.Name}",
                    GroupName = "BrowserProfile",
                    Padding = new Thickness(8, 8),
                    Tag = profile,
                };
                rb.IsCheckedChanged += (_, _) =>
                {
                    if (rb.IsChecked == true)
                        _selectedProfile = (BrowserCookieService.BrowserProfile)rb.Tag!;
                };

                if (_selectedProfile is null ||
                    (browser.Name.Contains("Edge", StringComparison.OrdinalIgnoreCase) && _selectedProfile.Browser.Name != browser.Name))
                {
                    rb.IsChecked = true;
                    _selectedProfile = profile;
                }

                _profilePicker.Children.Add(rb);
            }
        }

        _cookieOnboardingOverlay.IsVisible = true;
    }

    private void HideCookieOnboarding()
    {
        if (_cookieOnboardingOverlay is not null)
            _cookieOnboardingOverlay.IsVisible = false;

        // Restore WebView2 visibility
        ShowCurrentController();
        UpdateWebViewBounds();
    }

    private async void OnImportOnboardingClick(object? sender, RoutedEventArgs e)
    {
        if (_selectedProfile is null || _browserService is null || _isImportInProgress) return;

        _isImportInProgress = true;

        // Show progress, hide actions
        if (_onboardingActions is not null) _onboardingActions.IsVisible = false;
        if (_importProgressPanel is not null) _importProgressPanel.IsVisible = true;
        SetImportStatus(Loc.Browser_ImportInProgress);

        try
        {
            var count = await _browserService
                .ImportCookiesAsync(_selectedProfile)
                .WaitAsync(TimeSpan.FromSeconds(45));

            if (count <= 0)
            {
                SetImportStatus(Loc.Browser_ImportNoCookies);
                await System.Threading.Tasks.Task.Delay(2200);
                if (_onboardingActions is not null) _onboardingActions.IsVisible = true;
                if (_importProgressPanel is not null) _importProgressPanel.IsVisible = false;
                return;
            }

            SetImportStatus(Loc.Get("Browser_ImportSuccess", count));
            await System.Threading.Tasks.Task.Delay(1000);

            // Mark as imported
            if (_dataStore is not null)
            {
                _dataStore.Data.Settings.HasImportedBrowserCookies = true;
                _dataStore.Save();
            }

            if (_importProgressPanel is not null) _importProgressPanel.IsVisible = false;
            HideCookieOnboarding();
            _browserService.Reload();
        }
        catch (TimeoutException)
        {
            SetImportStatus(Loc.Browser_ImportTimedOut);
            await System.Threading.Tasks.Task.Delay(2200);

            if (_onboardingActions is not null) _onboardingActions.IsVisible = true;
            if (_importProgressPanel is not null) _importProgressPanel.IsVisible = false;
        }
        catch (Exception ex)
        {
            SetImportStatus(Loc.Get("Browser_ImportError", ex.Message));
            await System.Threading.Tasks.Task.Delay(2000);

            // Reset UI so user can try again
            if (_onboardingActions is not null) _onboardingActions.IsVisible = true;
            if (_importProgressPanel is not null) _importProgressPanel.IsVisible = false;
        }
        finally
        {
            _isImportInProgress = false;
        }
    }

    private void OnSkipOnboardingClick(object? sender, RoutedEventArgs e)
    {
        // Mark as imported so we don't show again
        if (_dataStore is not null)
        {
            _dataStore.Data.Settings.HasImportedBrowserCookies = true;
            _dataStore.Save();
        }

        HideCookieOnboarding();
    }

    private void SetImportStatus(string text)
    {
        if (_importStatusText is not null)
            _importStatusText.Text = text;
    }

    // ── Navigation ─────────────────────────────────────────────────

    private async void OnBackClick(object? sender, RoutedEventArgs e)
    {
        if (_browserService is not null)
            await _browserService.GoBackAsync();
    }

    private void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        _browserService?.Reload();
    }
}
