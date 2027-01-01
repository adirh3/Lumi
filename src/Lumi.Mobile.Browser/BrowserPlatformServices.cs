using System.Net;
using System.Runtime.InteropServices.JavaScript;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;

using Avalonia.Styling;
using Avalonia.Threading;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Browser;

internal sealed class BrowserHostEnvironment(string origin) : IMobileHostEnvironment
{
    public bool HasFixedEndpoint => true;

    public string? FixedBaseUrl { get; } = origin.TrimEnd('/');

    public string FixedEndpointName => Strings.Get("ThisLumiPc");

    public Action? ReloadWebApp => BrowserInterop.ReloadWebApp;

    public Func<string, bool> OpenComputerWebApp => BrowserInterop.OpenComputerWebApp;

    public Action? SignInToGateway => BrowserInterop.SignInToGateway;

    public Action? ApplyWebAppUpdate => BrowserInterop.RequestAppUpdate;

    public Action? CheckWebAppUpdate => BrowserInterop.CheckAppUpdate;

    public WebAppInstallMode WebAppInstallMode => BrowserInterop.GetWebAppInstallMode() switch
    {
        "prompt" => WebAppInstallMode.NativePrompt,
        "apple" => WebAppInstallMode.Apple,
        "android" => WebAppInstallMode.Android,
        "browser" => WebAppInstallMode.Browser,
        _ => WebAppInstallMode.Unavailable
    };

    public async Task<WebAppInstallResult> InstallWebAppAsync() =>
        await BrowserInterop.InstallWebApp() switch
        {
            "accepted" => WebAppInstallResult.Accepted,
            "dismissed" => WebAppInstallResult.Dismissed,
            _ => WebAppInstallResult.Unavailable
        };
}

internal sealed class BrowserDiscoveryClient : ILumiDiscoveryClient
{
    public Task<IReadOnlyList<RemoteBeacon>> DiscoverAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RemoteBeacon>>([]);
}

internal sealed class BrowserSameOriginRouteVerifier : IRemoteRouteVerifier
{
    // Browsers cannot inspect the host OS route table. The PWA is fixed to its own origin, while
    // Lumi Desktop performs the authoritative loopback/Tailscale/LAN socket verification.
    public bool IsTrustedTailscaleRoute(IPAddress targetAddress) => true;
}

internal sealed class BrowserMobileSettingsStore(string origin) : IMobileSettingsStore, IMobileResumeStore
{
    private const string StorageKey = "lumi.mobile.connection.v1";

    public IPhoneCopyStore? PhoneCopyStore { get; } = new BrowserPhoneCopyStore();

    public MobileConnectionSettings Load()
    {
        MobileConnectionSettings? settings = null;
        var json = BrowserInterop.GetStorageItem(StorageKey);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                settings = JsonSerializer.Deserialize(
                    json,
                    MobileSettingsJsonContext.Default.MobileConnectionSettings);
            }
            catch (JsonException)
            {
            }
        }

        settings ??= new MobileConnectionSettings();
        if (settings.Language.Length == 0)
            settings.Language = BrowserInterop.GetLanguage();
        Strings.Load(settings.Language);
        settings.BaseUrl = origin;
        if (settings.DeviceId.Length == 0)
            settings.DeviceId = Guid.NewGuid().ToString("n");
        // The PC lists each browser by what it is; the generic name only stands in where the browser
        // can't be recognized. It reaches the PC when this browser pairs.
        if (settings.DeviceName.Length == 0 || settings.DeviceName == Strings.Get("LumiWebApp"))
        {
            settings.DeviceName = BrowserInterop.GetDeviceName() is { Length: > 0 } browserName
                ? browserName
                : Strings.Get("LumiWebApp");
        }
        return settings;
    }

    public void Save(MobileConnectionSettings settings)
    {
        settings.BaseUrl = origin;
        BrowserInterop.SaveMobileConnection(
            JsonSerializer.Serialize(
                settings,
                MobileSettingsJsonContext.Default.MobileConnectionSettings));
    }

    public async Task SavePairingAsync(MobileConnectionSettings settings)
    {
        Save(settings);
        await BrowserInterop.RememberTunnelPairing();
    }

    public MobileResumeState? LoadResume(string pairingToken)
    {
        if (BrowserInterop.LoadMobileResume(pairingToken, Fingerprint(pairingToken)) is not { Length: > 0 } json)
            return null;
        try
        {
            return JsonSerializer.Deserialize(json, MobileSettingsJsonContext.Default.MobileResumeState);
        }
        catch (JsonException)
        {
            System.Diagnostics.Trace.TraceWarning("[Mobile] Could not read the saved browser screen and draft.");
            return null;
        }
    }

    public bool SaveResume(string pairingToken, MobileResumeState state) =>
        BrowserInterop.SaveMobileResume(pairingToken, Fingerprint(pairingToken),
            JsonSerializer.Serialize(state, MobileSettingsJsonContext.Default.MobileResumeState));

    private static string Fingerprint(string pairingToken) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pairingToken)));
}

internal sealed class BrowserProducedFileOpener : IProducedFileOpener
{
    /// <summary>A browser opens a file by downloading it, which already keeps a copy.</summary>
    public bool OpensBySaving => true;

    public Task<bool> TryOpenAsync(
        string downloadedPath,
        string displayName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // This is the browser's in-memory file system. Keep the handoff within the user's tap.
        if (downloadedPath.StartsWith("blob:", StringComparison.Ordinal))
            BrowserInterop.DownloadUrl(downloadedPath, displayName);
        else
            BrowserInterop.DownloadFile(File.ReadAllBytes(downloadedPath), displayName);
        return Task.FromResult(true);
    }

    /// <summary>Browsers with the Web Share API hand files to the phone's share sheet.</summary>
    public bool CanShare => BrowserInterop.CanShareFiles();

    public bool CanShareFile(string fileName) => BrowserInterop.CanShareFile(fileName);

    public async Task<bool> TryShareAsync(
        string downloadedPath,
        string displayName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sharing = downloadedPath.StartsWith("blob:", StringComparison.Ordinal)
            ? BrowserInterop.ShareFile(downloadedPath, displayName)
            : BrowserInterop.ShareBytes(File.ReadAllBytes(downloadedPath), displayName);
        // A share sheet the user closes is not a failure.
        return await sharing is "shared" or "cancelled";
    }
}

internal sealed class BrowserNativeTextInputOverlayPresenter : INativeTextInputOverlayPresenter
{
    private readonly Dictionary<int, Session> _sessions = [];
    private int _nextId;

    public bool IsAvailable => true;

    public INativeTextInputOverlaySession Create(
        Action<string, int> textChanged,
        Func<Key, KeyModifiers, bool> keyPressed,
        Action<bool> focusChanged)
    {
        var id = Interlocked.Increment(ref _nextId);
        var session = new Session(
            this,
            id,
            textChanged,
            keyPressed,
            focusChanged);
        _sessions.Add(id, session);
        return session;
    }

    internal void SetTextFromBrowser(int id, string value, int caretIndex, int revision)
    {
        if (_sessions.TryGetValue(id, out var session) && revision > session.BrowserRevision)
        {
            session.BrowserRevision = revision;
            session.TextChanged(value, caretIndex);
        }
    }

    internal bool HandleKeyFromBrowser(
        int id,
        string key,
        bool control,
        bool alt,
        bool shift,
        bool meta)
    {
        if (!_sessions.TryGetValue(id, out var session))
            return false;

        var parsedKey = key switch
        {
            "Enter" => Key.Enter,
            "Escape" => Key.Escape,
            _ => Key.None
        };
        if (parsedKey == Key.None)
            return false;

        var modifiers = KeyModifiers.None;
        if (control)
            modifiers |= KeyModifiers.Control;
        if (alt)
            modifiers |= KeyModifiers.Alt;
        if (shift)
            modifiers |= KeyModifiers.Shift;
        if (meta)
            modifiers |= KeyModifiers.Meta;
        return session.KeyPressed(parsedKey, modifiers);
    }

    internal void SetFocusFromBrowser(int id, bool focused)
    {
        if (_sessions.TryGetValue(id, out var session))
            session.FocusChanged(focused);
    }

    internal void SetCompletionEligibilityFromBrowser(int id, bool ready)
    {
        if (_sessions.TryGetValue(id, out var session))
            session.CompletionEligibilityChanged?.Invoke(ready);
    }

    internal MobileChatViewModel.AttachmentTarget? ImagePasteTarget(int id) =>
        _sessions.TryGetValue(id, out var session) ? session.ImagePasteTarget?.Invoke() : null;

    private void Remove(int id)
    {
        _sessions.Remove(id);
        BrowserInterop.DestroyNativeTextInput(id);
    }

    private sealed class Session(
        BrowserNativeTextInputOverlayPresenter owner,
        int id,
        Action<string, int> textChanged,
        Func<Key, KeyModifiers, bool> keyPressed,
        Action<bool> focusChanged)
        : INativeTextInputOverlaySession
    {
        private bool _disposed;

        public Action<string, int> TextChanged { get; } = textChanged;

        public Func<Key, KeyModifiers, bool> KeyPressed { get; } = keyPressed;

        public Action<bool> FocusChanged { get; } = focusChanged;

        public int BrowserRevision { get; set; }

        public (int Start, int End) Selection
        {
            get
            {
                if (_disposed)
                    return default;
                var range = BrowserInterop.GetNativeTextInputSelection(id);
                return (range[0], range[1]);
            }
        }

        public Action<bool>? CompletionEligibilityChanged { get; private set; }
        public Func<MobileChatViewModel.AttachmentTarget?>? ImagePasteTarget { get; private set; }

        public bool CanCompletePrompt(string draft) => !_disposed && BrowserInterop.CanCompleteNativePrompt(id, draft);

        public void ObserveCompletionEligibility(Action<bool> changed) => CompletionEligibilityChanged = changed;

        public void Show(
            Rect bounds,
            Rect clipBounds,
            string value,
            NativeTextInputOverlayOptions options)
        {
            if (_disposed)
                return;

            ImagePasteTarget = options.ImagePasteTarget;
            BrowserInterop.ShowNativeTextInput(
                id,
                bounds.X,
                bounds.Y,
                bounds.Width,
                bounds.Height,
                clipBounds.X,
                clipBounds.Y,
                clipBounds.Width,
                clipBounds.Height,
                value,
                options.Placeholder,
                options.IsMultiline,
                options.MaxLength,
                options.InputMode,
                options.EnterKeyHint,
                options.IsSensitive,
                options.AutoCapitalization,
                options.ShowSuggestions,
                options.IsEnabled,
                options.FontFamily,
                options.FontSize,
                options.FontWeight,
                options.FontStyle,
                options.LineHeight,
                options.LetterSpacing,
                options.Padding.Top,
                options.Padding.Right,
                options.Padding.Bottom,
                options.Padding.Left,
                options.TextAlignment,
                options.Direction,
                options.IsDark,
                BrowserRevision,
                options.ForwardEnterKey,
                options.DrawUnfocusedText,
                options.AccessibleName,
                ImagePasteTarget is not null);
        }

        public void Hide()
        {
            ImagePasteTarget = null;
            if (!_disposed)
                BrowserInterop.HideNativeTextInput(id);
        }

        public void FocusAt(int caretIndex)
        {
            if (!_disposed)
                BrowserInterop.FocusNativeTextInput(id, caretIndex);
        }

        public void Select(int start, int end)
        {
            if (!_disposed)
                BrowserInterop.SelectNativeTextInput(id, start, end);
        }

        public void Blur()
        {
            if (!_disposed)
                BrowserInterop.BlurNativeTextInput(id);
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            owner.Remove(id);
        }
    }
}

internal sealed class BrowserRemoteDownloadStore : IRemoteDownloadStore
{
    private const long MarkdownImageCacheByteLimit = 64L * 1024 * 1024;
    private readonly object _sync = new();
    private readonly Dictionary<string, CachedObjectUrl> _locations = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _usage = [];
    private long _cachedBytes;

    public string? TryGet(string category, string key)
    {
        lock (_sync)
        {
            if (!_locations.TryGetValue($"{category}:{key}", out var cached))
                return null;

            cached.References++;
            Touch(cached);
            return cached.Location;
        }
    }

    public async Task<string> StoreAsync(
        string category,
        string key,
        string fileName,
        string contentType,
        Stream source,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        long total = 0;
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(rented.AsMemory(0, rented.Length), cancellationToken);
                if (read == 0)
                    break;
                total += read;
                if (total > maxBytes)
                    throw new InvalidDataException(Strings.Get("BrowserDownloadLimit"));
                await buffer.WriteAsync(rented.AsMemory(0, read), cancellationToken);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }

        var location = BrowserInterop.CreateObjectUrl(buffer.ToArray(), contentType);
        if (!string.Equals(category, "markdown-images", StringComparison.Ordinal))
            return location;

        var cacheKey = $"{category}:{key}";
        var locationsToRevoke = new List<string>();
        string result;
        lock (_sync)
        {
            if (_locations.TryGetValue(cacheKey, out var cached))
            {
                cached.References++;
                Touch(cached);
                locationsToRevoke.Add(location);
                result = cached.Location;
            }
            else
            {
                var usageNode = _usage.AddLast(cacheKey);
                _locations.Add(cacheKey, new CachedObjectUrl(location, total, usageNode)
                {
                    References = 1
                });
                _cachedBytes += total;
                result = location;
                CollectEvictions(locationsToRevoke);
            }
        }

        foreach (var expired in locationsToRevoke)
            BrowserInterop.RevokeObjectUrl(expired);

        return result;
    }

    public void Release(string category, string key)
    {
        var locationsToRevoke = new List<string>();
        lock (_sync)
        {
            if (!_locations.TryGetValue($"{category}:{key}", out var cached))
                return;

            if (cached.References > 0)
                cached.References--;
            CollectEvictions(locationsToRevoke);
        }

        foreach (var expired in locationsToRevoke)
            BrowserInterop.RevokeObjectUrl(expired);
    }

    private void Touch(CachedObjectUrl cached)
    {
        _usage.Remove(cached.UsageNode);
        _usage.AddLast(cached.UsageNode);
    }

    private void CollectEvictions(List<string> locationsToRevoke)
    {
        while (_cachedBytes > MarkdownImageCacheByteLimit)
        {
            var candidateNode = _usage.First;
            while (candidateNode is not null
                   && _locations[candidateNode.Value].References > 0)
            {
                candidateNode = candidateNode.Next;
            }

            if (candidateNode is null)
                return;

            var expired = _locations[candidateNode.Value];
            _usage.Remove(candidateNode);
            _locations.Remove(candidateNode.Value);
            _cachedBytes -= expired.Size;
            locationsToRevoke.Add(expired.Location);
        }
    }

    private sealed class CachedObjectUrl(
        string location,
        long size,
        LinkedListNode<string> usageNode)
    {
        public string Location { get; } = location;

        public long Size { get; } = size;

        public LinkedListNode<string> UsageNode { get; } = usageNode;

        public int References { get; set; }
    }
}

internal static partial class BrowserInterop
{
    internal static BrowserNativeTextInputOverlayPresenter? NativeTextInputOverlayPresenter { get; set; }

    /// <summary>Fed by the page's online/offline events so reconnects follow the network.</summary>
    internal static PushedNetworkMonitor NetworkMonitor { get; } = new();

    [JSExport]
    internal static Task SetNetworkAvailable(bool available)
    {
        NetworkMonitor.Report(available);
        return Task.CompletedTask;
    }

    [JSImport("setTheme", "./pwaHost.js")]
    internal static partial void SetTheme(string preference, bool elevated);

    [JSImport("reloadWebApp", "./pwaHost.js")]
    internal static partial void ReloadWebApp();

    [JSImport("openComputerWebApp", "./browserHost.js")]
    internal static partial bool OpenComputerWebApp(string origin);

    [JSImport("signInToGateway", "./pwaHost.js")]
    internal static partial void SignInToGateway();

    [JSImport("requestAppUpdate", "./pwaHost.js")]
    internal static partial void RequestAppUpdate();

    [JSImport("tryApplyAppUpdate", "./pwaHost.js")]
    internal static partial void TryApplyAppUpdate();

    [JSImport("checkAppUpdate", "./pwaHost.js")]
    internal static partial void CheckAppUpdate();

    [JSImport("getNotificationSupport", "./pwaHost.js")]
    internal static partial string GetNotificationSupport();

    [JSImport("getNotificationPermission", "./pwaHost.js")]
    internal static partial string GetNotificationPermission();

    [JSImport("isInstalledApp", "./pwaHost.js")]
    internal static partial bool IsInstalledApp();

    [JSImport("isMotionReduced", "./pwaHost.js")]
    internal static partial bool IsMotionReduced();

    [JSImport("getWebAppInstallMode", "./pwaHost.js")]
    internal static partial string GetWebAppInstallMode();

    [JSImport("installWebApp", "./pwaHost.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.String>>]
    internal static partial Task<string> InstallWebApp();

    [JSExport]
    internal static Task WebAppInstallationChanged() =>
        BrowserUiThread.InvokeAsync(() => (Application.Current as App)?.Shell?.NotifyWebAppInstallationChanged());

    [JSImport("expectTestPush", "./pwaHost.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.Boolean>>]
    internal static partial Task<bool> ExpectTestPush(int timeoutMs);

    [JSImport("requestNotificationPermission", "./pwaHost.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.String>>]
    internal static partial Task<string> RequestNotificationPermission();

    [JSImport("subscribeToPush", "./pwaHost.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.String>>]
    internal static partial Task<string> SubscribeToPush(string serverKey, string notificationText);

    [JSImport("unsubscribeFromPush", "./pwaHost.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.Void>>]
    internal static partial Task UnsubscribeFromPush();

    [JSImport("clearChatNotifications", "./pwaHost.js")]
    internal static partial void ClearChatNotifications(string tag);

    /// <summary>A notification was tapped: open the chat it was about.</summary>
    [JSExport]
    internal static Task OpenChatFromNotification(string chatId, string title) =>
        BrowserUiThread.InvokeAsync(() =>
        {
            if (Guid.TryParse(chatId, out var id) && (Application.Current as App)?.Shell is { } shell)
                shell.OpenChatFromNotification(id, title.Length > 0 ? title : null);
        });

    /// <summary>A suggestion was picked in a notification: send it in its chat.</summary>
    [JSExport]
    internal static Task SendFromNotification(string chatId, string text) =>
        BrowserUiThread.InvokeAsync(() =>
        {
            if (Guid.TryParse(chatId, out var id) && (Application.Current as App)?.Shell is { } shell)
                shell.SendFromNotification(id, text);
        });

    [JSImport("getOrigin", "./browserHost.js")]
    internal static partial string GetOrigin();

    [JSImport("takeWebInvitation", "./browserHost.js")]
    internal static partial string? TakeWebInvitation();

    [JSImport("getLanguage", "./browserHost.js")]
    internal static partial string GetLanguage();

    [JSImport("getDeviceName", "./browserHost.js")]
    internal static partial string GetDeviceName();

    [JSImport("getStorageItem", "./browserHost.js")]
    internal static partial string? GetStorageItem(string key);

    [JSImport("saveMobileConnection", "./browserHost.js")]
    internal static partial void SaveMobileConnection(string value);

    [JSImport("rememberTunnelPairing", "./browserHost.js")]
    internal static partial Task RememberTunnelPairing();

    [JSImport("restoreTunnelSessionState", "./browserHost.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.String>>]
    private static partial Task<string> RestoreTunnelSessionState();

    internal static async Task<TunnelRestoration> RestoreTunnelSessionAsync() =>
        (await RestoreTunnelSessionState()) switch
        {
            "connected" => TunnelRestoration.Connected,
            "sign-in" => TunnelRestoration.SignInRequired,
            "unavailable" => TunnelRestoration.Unavailable,
            _ => throw new InvalidDataException(Strings.Get("UnreadableResponse"))
        };

    [JSImport("loadMobileResume", "./browserHost.js")]
    internal static partial string? LoadMobileResume(string pairingToken, string fingerprint);

    [JSImport("saveMobileResume", "./browserHost.js")]
    internal static partial bool SaveMobileResume(string pairingToken, string fingerprint, string value);

    [JSImport("downloadUrl", "./browserHost.js")]
    internal static partial void DownloadUrl(string url, string fileName);

    [JSImport("downloadFile", "./browserHost.js")]
    internal static partial void DownloadFile(byte[] bytes, string fileName);

    [JSImport("createHtmlPreview", "./browserHost.js")]
    internal static partial JSObject CreateHtmlPreview(byte[] bytes, string fileName);

    [JSImport("destroyHtmlPreview", "./browserHost.js")]
    internal static partial void DestroyHtmlPreview(JSObject frame);

    [JSImport("canPlayMedia", "./browserHost.js")]
    internal static partial bool CanPlayMedia(string fileName);

    [JSImport("createMediaPreview", "./browserHost.js")]
    internal static partial JSObject CreateMediaPreview(int id, byte[] bytes, string fileName);

    [JSImport("destroyMediaPreview", "./browserHost.js")]
    internal static partial void DestroyMediaPreview(JSObject player);

    [JSImport("createObjectUrl", "./browserHost.js")]
    internal static partial string CreateObjectUrl(byte[] bytes, string contentType);

    [JSImport("revokeObjectUrl", "./browserHost.js")]
    internal static partial void RevokeObjectUrl(string url);

    [JSImport("canShareFiles", "./browserHost.js")]
    internal static partial bool CanShareFiles();

    [JSImport("canShareFile", "./browserHost.js")]
    internal static partial bool CanShareFile(string fileName);

    [JSImport("shareBytes", "./browserHost.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.String>>]
    internal static partial Task<string> ShareBytes(byte[] bytes, string fileName);

    [JSImport("shareFile", "./browserHost.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.String>>]
    internal static partial Task<string> ShareFile(string url, string fileName);

    [JSImport("canTakePhoto", "./browserHost.js")]
    internal static partial bool CanTakePhoto();

    [JSImport("setPickWithCamera", "./browserHost.js")]
    internal static partial void SetPickWithCamera(bool value);

    [JSImport("showNativeTextInput", "./browserHost.js")]
    internal static partial void ShowNativeTextInput(
        int id,
        double x,
        double y,
        double width,
        double height,
        double clipX,
        double clipY,
        double clipWidth,
        double clipHeight,
        string value,
        string placeholder,
        bool multiline,
        int maxLength,
        string inputMode,
        string enterKeyHint,
        bool sensitive,
        bool autoCapitalization,
        bool showSuggestions,
        bool enabled,
        string fontFamily,
        double fontSize,
        int fontWeight,
        string fontStyle,
        double lineHeight,
        double letterSpacing,
        double paddingTop,
        double paddingRight,
        double paddingBottom,
        double paddingLeft,
        string textAlignment,
        string direction,
        bool dark,
        int browserRevision,
        bool forwardEnterKey,
        bool drawUnfocusedText,
        string accessibleName,
        bool acceptsImages);

    [JSImport("readPastedImage", "./browserHost.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.Object>>]
    private static partial Task<JSObject> ReadPastedImage(JSObject file);

    private static AttachmentSource PastedImage(JSObject file) => new(
        AttachmentSource.PastedImageName(file.GetPropertyAsString("name"), file.GetPropertyAsString("type")),
        () => Task.FromResult(checked((long)file.GetPropertyAsDouble("size"))),
        () => OpenPastedImageAsync(file));

    private static async Task<Stream> OpenPastedImageAsync(JSObject file)
    {
        using var image = await ReadPastedImage(file);
        var bytes = image.GetPropertyAsByteArray("bytes") ?? throw new IOException("Missing pasted image data.");
        return new MemoryStream(bytes, writable: false);
    }

    [JSExport]
    internal static async Task PasteNativeImages(int id, JSObject[] files)
    {
        try
        {
            await BrowserUiThread.InvokeAsync(() =>
                NativeTextInputOverlayPresenter?.ImagePasteTarget(id)?.AddAsync(files.Select(PastedImage))
                ?? Task.CompletedTask).Unwrap();
        }
        finally
        {
            foreach (var file in files)
                file.Dispose();
        }
    }

    [JSImport("hideNativeTextInput", "./browserHost.js")]
    internal static partial void HideNativeTextInput(int id);

    [JSImport("destroyNativeTextInput", "./browserHost.js")]
    internal static partial void DestroyNativeTextInput(int id);

    [JSImport("getNativeTextInputSelection", "./browserHost.js")]
    [return: JSMarshalAs<JSType.Array<JSType.Number>>]
    internal static partial int[] GetNativeTextInputSelection(int id);

    [JSImport("canCompleteNativePrompt", "./browserHost.js")]
    internal static partial bool CanCompleteNativePrompt(int id, string draft);

    [JSImport("focusNativeTextInput", "./browserHost.js")]
    internal static partial void FocusNativeTextInput(int id, int caretIndex);

    [JSImport("selectNativeTextInput", "./browserHost.js")]
    internal static partial void SelectNativeTextInput(int id, int start, int end);

    [JSImport("blurNativeTextInput", "./browserHost.js")]
    internal static partial void BlurNativeTextInput(int id);

    [JSExport]
    internal static Task WaitForFirstFrame() => Dispatcher.UIThread.InvokeAsync(
        () => Application.Current?.ApplicationLifetime is ISingleViewApplicationLifetime { MainView: MobileShellView view }
            ? view.WaitForFirstFrameAsync()
            : Task.CompletedTask,
        DispatcherPriority.Background);

    [JSExport]
    internal static Task SetApplicationActive(bool active) =>
        BrowserUiThread.InvokeAsync(() =>
        {
            if (Application.Current?.ApplicationLifetime
                is not ISingleViewApplicationLifetime { MainView: MobileShellView shell })
                return;
            if (active)
                shell.NotifyApplicationActivated();
            else
                shell.NotifyApplicationDeactivated();
        });

    [JSImport("showRuntimeRecovery", "./browserHost.js")]
    internal static partial void ShowRuntimeRecovery();

    [JSImport("setAppCanGoBack", "./pwaHost.js")]
    internal static partial void SetAppCanGoBack(bool value);

    [JSExport]
    internal static Task RequestAppBack() =>
        BrowserUiThread.InvokeAsync(() =>
        {
            if (Application.Current?.ApplicationLifetime
                is ISingleViewApplicationLifetime { MainView: MobileShellView shell })
                TopLevel.GetTopLevel(shell)?.RaiseEvent(new RoutedEventArgs(TopLevel.BackRequestedEvent));
        });

    [JSExport]
    internal static Task<bool> CanApplyAppUpdate() =>
        BrowserUiThread.InvokeAsync(() => (Application.Current as App)?.Shell?.PrepareWebAppRestart() == true);

    [JSExport]
    internal static Task SetAppUpdateState(string state) =>
        BrowserUiThread.InvokeAsync(() =>
        {
            if ((Application.Current as App)?.Shell is not { } shell)
                return;
            if (Enum.TryParse<WebAppUpdateState>(state, ignoreCase: true, out var value))
                shell.WebAppUpdateState = value;
            else
                System.Diagnostics.Trace.TraceWarning($"[Mobile] Unknown browser update state: {state}");
        });

    [JSExport]
    internal static Task SetViewportInsets(
        double top,
        double right,
        double bottom,
        double left,
        double keyboardInset,
        double viewportHeight) =>
        BrowserUiThread.InvokeAsync(() =>
        {
            if (Application.Current?.ApplicationLifetime
                is ISingleViewApplicationLifetime { MainView: MobileShellView shell })
            {
                shell.ApplyPlatformInsets(new Thickness(left, top, right, bottom), keyboardInset, viewportHeight);
            }
        });

    [JSExport]
    internal static Task SetNativeTextInputText(int id, string text, int caretIndex, int revision) =>
        BrowserUiThread.InvokeAsync(() => NativeTextInputOverlayPresenter?.SetTextFromBrowser(id, text, caretIndex, revision));

    [JSExport]
    internal static bool HandleNativeTextInputKey(
        int id,
        string key,
        bool control,
        bool alt,
        bool shift,
        bool meta) =>
        NativeTextInputOverlayPresenter?.HandleKeyFromBrowser(
            id,
            key,
            control,
            alt,
            shift,
            meta) == true;

    [JSExport]
    internal static Task<bool> HandleNativeTextInputKeyAsync(
        int id, string key, bool control, bool alt, bool shift, bool meta) =>
        BrowserUiThread.InvokeAsync(() => HandleNativeTextInputKey(id, key, control, alt, shift, meta));

    [JSExport]
    internal static Task SetNativeTextInputFocus(int id, bool focused) =>
        BrowserUiThread.InvokeAsync(() => NativeTextInputOverlayPresenter?.SetFocusFromBrowser(id, focused));

    [JSExport]
    internal static Task SetNativeCompletionEligibility(int id, bool ready) =>
        BrowserUiThread.InvokeAsync(() => NativeTextInputOverlayPresenter?.SetCompletionEligibilityFromBrowser(id, ready));

    [JSExport]
    internal static Task MediaPreviewFailed(int id) =>
        BrowserUiThread.InvokeAsync(() => BrowserMediaPreview.Fail(id));

    [JSImport("getMicrophoneSupport", "./browserHost.js")]
    internal static partial string GetMicrophoneSupport();

    [JSImport("getMicrophonePermission", "./browserHost.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.String>>]
    internal static partial Task<string> GetMicrophonePermission();

    [JSImport("requestMicrophone", "./browserHost.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.String>>]
    internal static partial Task<string> RequestMicrophone();

    [JSImport("startMicrophone", "./browserHost.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.String>>]
    internal static partial Task<string> StartMicrophone(int id);

    [JSImport("stopMicrophone", "./browserHost.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.Void>>]
    internal static partial Task StopMicrophone(int id);

    [JSImport("vibrate", "./browserHost.js")]
    internal static partial void Vibrate(int milliseconds);

    /// <summary>What a recording heard, as 16 kHz mono 16-bit PCM; any thread can take it.</summary>
    [JSExport]
    internal static void MicrophoneAudio(int id, byte[] pcm) => BrowserVoiceRecorder.Deliver(id, pcm);
}
