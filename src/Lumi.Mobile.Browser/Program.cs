using Avalonia;
using Avalonia.Browser;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using System.Runtime.InteropServices.JavaScript;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Browser;

internal static class Program
{
    private static async Task Main(string[] args)
    {
#if DEBUG || LUMI_MOBILE_SMOOTHNESS
        var smoothness = args.Any(argument => Uri.TryCreate(argument, UriKind.Absolute, out var url)
            && url.Query.Split('&', '?').Contains("smoothness=1", StringComparer.Ordinal));
#endif
        var entry = new Uri(args[0], UriKind.Absolute);
        var invitation = entry.Fragment.StartsWith(RemoteProtocol.InvitationFragment, StringComparison.Ordinal)
            ? entry.Fragment[RemoteProtocol.InvitationFragment.Length..] : null;
        var hostAssets = new Uri(entry, ".").AbsolutePath;
#if LUMI_PWA_RENDER_WORKER
        BrowserRenderWorker.ConfigureSkia();
        MobilePlatformServices.HasRenderWorker = true;
        var assets = args.Length > 1 ? new Uri(entry, args[1]).AbsoluteUri : hostAssets;
#endif
        await Task.WhenAll(
            JSHost.ImportAsync("./browserHost.js", hostAssets + "browserHost.js"),
            JSHost.ImportAsync("./pwaHost.js", hostAssets + "pwaHost.js"),
            JSHost.ImportAsync(BrowserPhoneCopyStore.Module, hostAssets + "phoneCopyStore.js"));
        // The pre-runtime page and Strata/theme XAML must use the same startup language.
        Strings.Load(BrowserInterop.GetLanguage());
        var host = new BrowserHostEnvironment(BrowserInterop.GetOrigin());
        var nativeTextInputOverlayPresenter = new BrowserNativeTextInputOverlayPresenter();
        MobilePlatformServices.HostEnvironment = host;
        MobilePlatformServices.NetworkMonitor = BrowserInterop.NetworkMonitor;
        MobilePlatformServices.ProducedFileOpener = new BrowserProducedFileOpener();
        MobilePlatformServices.HtmlPreviewFactory = (path, name) => new BrowserHtmlPreview(path, name);
        MobilePlatformServices.MediaPreviewPlayer = new BrowserMediaPlayer();
        MobilePlatformServices.PdfPreviewRenderer = new BrowserPdfPreviewRenderer();
        MobilePlatformServices.DocumentPreviewFactory = file => new BrowserDocumentPreview(file);
        // A long press that selects words ticks where the browser can (Android's, not iOS's).
        MobilePlatformServices.LongPressFeedback = () => BrowserInterop.Vibrate(12);
        MobilePlatformServices.IsMotionReduced = BrowserInterop.IsMotionReduced;
        MobilePlatformServices.TextInputOverlayPresenter = nativeTextInputOverlayPresenter;
        MobilePlatformServices.Notifications = new BrowserPhoneNotificationPlatform();
        MobilePlatformServices.PhotoCapture = new BrowserPhotoCapture();
        MobilePlatformServices.VoiceRecorder = new BrowserVoiceRecorder();
        BrowserInterop.NativeTextInputOverlayPresenter = nativeTextInputOverlayPresenter;
        RemotePlatformServices.RouteVerifier = new BrowserSameOriginRouteVerifier();
        var fontBaseUri = new Uri(host.FixedBaseUrl!.TrimEnd('/') + "/app/");
        var fontClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = fontBaseUri };
        var fontFetchOptionsKey = new HttpRequestOptionsKey<IDictionary<string, object>>("WebAssemblyFetchOptions");
        BrowserScriptFontCollection? scriptFonts = null;
        BrowserInterop.NetworkMonitor.NetworkChanged += () =>
        {
            if (BrowserInterop.NetworkMonitor.IsNetworkAvailable)
                scriptFonts?.ResetRetryCooldowns();
        };
        // Browser storage answers only later, so the phone's copy is opened before the app starts and is there for its
        // first frame, as it is in the Android app.
        var store = new BrowserMobileSettingsStore(host.FixedBaseUrl!);
        var settings = store.Load();
        var phoneCopy = await PhoneCopy.OpenAsync(store, settings);
        App.ShellFactory = () =>
        {
            Dispatcher.UIThread.UnhandledException += (_, error) =>
            {
                if (!error.Handled)
                    BrowserInterop.ShowRuntimeRecovery();
            };
            var downloads = new BrowserRemoteDownloadStore();
            var client = new LumiRemoteClient(
                settings.DeviceId,
                settings.DeviceName,
                new BrowserSameOriginHandler(
                    new Uri(host.FixedBaseUrl!),
                    new HttpClientHandler { AllowAutoRedirect = false },
                    BrowserInterop.RestoreTunnelSessionAsync),
                downloads);
            var shell = new MobileShellViewModel(
                client,
                new BrowserDiscoveryClient(),
                store,
                post: null,
                connection: null,
                phoneCopy)
            {
                RecoverToChatList = entry.Query.Split('?', '&').Contains("lumi-home=1", StringComparer.Ordinal)
            };
            if (!shell.IsPaired && invitation is not null)
                shell.Connect.SetWebInvitation(invitation);
            invitation = null;
            scriptFonts?.EnsureLoadedForLanguage(shell.Language);
            var lastTheme = (Theme: shell.Theme, Elevated: shell.UsesElevatedTopChrome);
            BrowserInterop.SetTheme(lastTheme.Theme.ToString(), lastTheme.Elevated);
            BrowserInterop.SetAppCanGoBack(shell.CanGoBack);
            void SyncThemeChrome()
            {
                var next = (Theme: shell.Theme, Elevated: shell.UsesElevatedTopChrome);
                if (next == lastTheme)
                    return;
                lastTheme = next;
                BrowserInterop.SetTheme(next.Theme.ToString(), next.Elevated);
            }
            shell.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(MobileShellViewModel.Theme)
                    or nameof(MobileShellViewModel.IsPaired)
                    or nameof(MobileShellViewModel.Page)
                    or nameof(MobileShellViewModel.IsDrawerOpen)
                    or nameof(MobileShellViewModel.IsDrawerPresented)
                    or nameof(MobileShellViewModel.CanDockDrawer)
                    or nameof(MobileShellViewModel.ChatIslandFrame)
                    or nameof(MobileShellViewModel.PageIslandFrame)
                    or nameof(MobileShellViewModel.SettingsSection))
                {
                    SyncThemeChrome();
                }
                else if (e.PropertyName == nameof(MobileShellViewModel.Language))
                    scriptFonts?.EnsureLoadedForLanguage(shell.Language);
                else if (e.PropertyName == nameof(MobileShellViewModel.CanGoBack))
                    BrowserInterop.SetAppCanGoBack(shell.CanGoBack);
                else if (e.PropertyName == nameof(MobileShellViewModel.IsConnected) && shell.IsConnected)
                    _ = BrowserInterop.RememberTunnelPairing();
                else if (e.PropertyName == nameof(MobileShellViewModel.CanApplyWebAppUpdate))
                {
                    BrowserInterop.TryApplyAppUpdate();
                }
            };
            shell.Library.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(LibraryViewModel.HasOpenSurface))
                    SyncThemeChrome();
            };
            return shell;
        };
#if DEBUG || LUMI_MOBILE_SMOOTHNESS
        if (smoothness)
            App.ShellFactory = () => Mobile.Smoothness.MobileSmoothnessFixture.CreateShell(entry.Query);
#endif

        await AppBuilder.Configure<App>()
            .WithInterFont()
            .ConfigureFonts(fonts =>
            {
                scriptFonts = new BrowserScriptFontCollection(async relativePath =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, relativePath);
                    request.Options.Set(fontFetchOptionsKey, new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["credentials"] = "same-origin",
                        ["redirect"] = "manual"
                    });
                    using var response = await fontClient.SendAsync(request).ConfigureAwait(false);
                    if (response.StatusCode != System.Net.HttpStatusCode.OK
                        || response.Content.Headers.ContentType?.MediaType is { } mediaType
                        && mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }
                    return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                });
                fonts.AddFontCollection(scriptFonts);
                scriptFonts.EnsureLoadedForLanguage(Strings.Language);
            })
            .With(new SkiaOptions
            {
                // Keep high-DPI glass intermediates reusable instead of recreating GPU textures each frame.
                MaxGpuResourceSizeBytes = 128 * 1024 * 1024
            })
            .With(new FontManagerOptions
            {
                FontFallbacks = BrowserScriptFontCollection.CreateFontFallbacks(Strings.Language)
            })
            .StartBrowserAppAsync(
                "out",
                new BrowserPlatformOptions
                {
#if LUMI_PWA_RENDER_WORKER
                    FrameworkAssetPathResolver = name => name == "avalonia.js"
                        ? assets + "renderWorkerPlatform.js"
                        : assets + "_content/Avalonia.Browser/" + name,
                    // The worker is used only with WebGL 2; the ordinary build keeps Avalonia's defaults.
                    RenderingMode = [BrowserRenderingMode.WebGL2],
#endif
                    RegisterAvaloniaServiceWorker = false,
                    PreferFileDialogPolyfill = true
                });
#if DEBUG || LUMI_MOBILE_SMOOTHNESS
        if (smoothness)
            await Dispatcher.UIThread.InvokeAsync(BrowserSmoothness.Initialize);
#endif

        // The picker is not part of opening the conversation. Resolve its managed provider once
        // the dispatcher has had a chance to present the app, instead of holding the splash open.
        Dispatcher.UIThread.Post(async () => await PrepareAttachmentPickerAsync(), DispatcherPriority.Background);
    }

    /// <summary>The page's file picker, once the app is on screen.</summary>
    internal static IStorageProvider? StorageProvider =>
        Application.Current?.ApplicationLifetime is ISingleViewApplicationLifetime { MainView: { } view }
            ? TopLevel.GetTopLevel(view)?.StorageProvider
            : null;

    private static async Task PrepareAttachmentPickerAsync()
    {
        // Resolve Avalonia's lazy storage import before a tap; no folder is opened or permission requested.
        if (StorageProvider is { } storage)
        {
            try
            {
                using var folder = await storage.TryGetWellKnownFolderAsync(WellKnownFolder.Documents);
            }
            catch (JSException error)
            {
                Console.Error.WriteLine($"[Lumi PWA] The attachment picker could not be initialized: {error}");
            }
        }
        else
        {
            Console.Error.WriteLine("[Lumi PWA] The browser storage provider was unavailable during picker initialization.");
        }
    }
}
