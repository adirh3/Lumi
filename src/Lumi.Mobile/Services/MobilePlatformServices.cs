using System.Globalization;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Services;

public interface IProducedFileOpener
{
    Task<bool> TryOpenAsync(
        string downloadedPath,
        string displayName,
        CancellationToken cancellationToken);

    /// <summary>The platform can hand a downloaded file to another app through its share sheet.</summary>
    bool CanShare => false;

    bool CanShareFile(string fileName) => CanShare;

    Task<bool> TryShareAsync(
        string downloadedPath,
        string displayName,
        CancellationToken cancellationToken) =>
        Task.FromResult(false);

    /// <summary>
    /// Opening a file already saves it, as a browser download does, so offering Save beside Open would
    /// only repeat it.
    /// </summary>
    bool OpensBySaving => false;
    /// <summary>The platform has a photo library a picture can be saved straight into, without a dialog.</summary>
    bool CanSaveToPhotos => false;

    /// <summary>Saves a picture with the phone's photos. False when it could not.</summary>
    Task<bool> TrySaveToPhotosAsync(
        string downloadedPath,
        string displayName,
        CancellationToken cancellationToken) =>
        Task.FromResult(false);
}

/// <summary>Renders the pages of a PDF on this device, where the platform has a renderer.</summary>
public interface IPdfPreviewRenderer
{
    bool IsAvailable { get; }

    Task<IPdfPreviewDocument> OpenAsync(string path, CancellationToken cancellationToken);
}

/// <summary>Plays audio and video in the preview, where the host has a player.</summary>
public interface IMediaPreviewPlayer
{
    /// <summary>The player knows this file's format, so the preview downloads it to play.</summary>
    bool CanPlay(string fileName);

    /// <summary>
    /// A player for the downloaded file. It calls <paramref name="failed"/> at most once, on any thread,
    /// when the file can't be played after all.
    /// </summary>
    Control Create(string path, string fileName, Action failed);
}

/// <summary>An open PDF. Rendering runs one page at a time, off the UI thread.</summary>
public interface IPdfPreviewDocument : IDisposable
{
    /// <summary>The pages this preview shows, at most <see cref="PdfPreviewLimits.MaxPages"/>.</summary>
    int PageCount { get; }

    /// <summary>All the pages the document has, which can be more than it shows.</summary>
    int TotalPageCount { get; }

    /// <summary>The page's size in points.</summary>
    Size GetPageSize(int pageIndex);

    /// <summary>Renders the page on white, <paramref name="pixelWidth"/> pixels wide.</summary>
    Task<Bitmap> RenderPageAsync(int pageIndex, int pixelWidth, CancellationToken cancellationToken);
}

public static class PdfPreviewLimits
{
    /// <summary>A preview, not a reader: longer documents open in another app.</summary>
    public const int MaxPages = 200;

    /// <summary>Wide enough for a sharp page on a tablet, small enough to keep a few pages in memory.</summary>
    public const int MaxPixelWidth = 2048;
}

/// <summary>Hands text to the platform's share sheet. Hosts without one leave Share hidden.</summary>
public interface ITextShareService
{
    bool IsAvailable { get; }

    bool TryShare(string text, string? subject);
}

/// <summary>
/// A photo the camera just took, held by the platform until it is uploaded: the Android app keeps it in its
/// cache, the web app in the page. Disposing it lets it go.
/// </summary>
public sealed class CapturedPhoto(string fileName, long size, Func<Task<Stream>> openRead, Action? release = null)
    : IDisposable
{
    private Action? _release = release;

    public string FileName { get; } = fileName;

    /// <summary>The photo's size in bytes, or 0 when the platform cannot tell before it is read.</summary>
    public long Size { get; } = size;

    public Task<Stream> OpenReadAsync() => openRead();

    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();

    /// <summary>
    /// Names a photo taken now as a phone's own camera does (<c>IMG_yyyyMMdd_HHmmss</c>), keeping the extension
    /// of the name the camera gave it, or <c>.jpg</c>.
    /// </summary>
    public static string NameTakenNow(string? cameraName = null)
    {
        var extension = Path.GetExtension(cameraName);
        return $"IMG_{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}"
            + (string.IsNullOrEmpty(extension) ? ".jpg" : extension.ToLowerInvariant());
    }
}

/// <summary>
/// Takes a photo with the device's camera for the next message: the Android app hands it to the phone's camera
/// app, the web app to a mobile browser's camera. Hosts without one leave the composer's Take photo row hidden.
/// </summary>
public interface IPhotoCapture
{
    /// <summary>The device has a camera that can take a photo for Lumi now.</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Opens the camera and waits for the user: the photo, or null when they backed out without one.
    /// The caller disposes the photo once it has read it.
    /// </summary>
    Task<CapturedPhoto?> TakePhotoAsync();
}

/// <summary>Whether Lumi may record from the microphone, once the platform was asked.</summary>
public enum MicrophoneAccess
{
    Allowed,

    /// <summary>Allowed just now, in the platform's prompt: the user's attention was on the prompt, not on talking.</summary>
    AllowedNow,

    /// <summary>Refused; only the platform's settings can allow it now.</summary>
    Denied
}

/// <summary>
/// The microphone, for dictation the PC turns into text: 16 kHz mono 16-bit PCM (<see cref="Remote.Protocol.RemoteVoice"/>),
/// what the PC's speech model hears. The Android app records with Android's speech source, the web app with the
/// browser's microphone. Hosts without one leave the composer's microphone hidden.
/// </summary>
public interface IVoiceRecorder
{
    /// <summary>The device has a microphone Lumi can record from here.</summary>
    bool IsAvailable { get; }

    /// <summary>Asks for the microphone where the platform asks first.</summary>
    Task<MicrophoneAccess> RequestAccessAsync();

    /// <summary>Lumi can open the platform's settings where the microphone is allowed.</summary>
    bool CanOpenSettings => false;

    void OpenSettings()
    {
    }

    /// <summary>
    /// Opens the microphone. Audio arrives on any thread, in pieces of a few dozen milliseconds (each valid only during
    /// the call, so a recorder can reuse its buffer), until the recording is disposed; disposing it closes the
    /// microphone once everything it heard has arrived. Throws when the microphone can't be opened:
    /// <see cref="UnauthorizedAccessException"/> when the platform refuses it, <see cref="NoMicrophoneException"/>
    /// when there's none to record from.
    /// </summary>
    Task<IAsyncDisposable> StartAsync(Action<ReadOnlyMemory<byte>> onAudio, CancellationToken cancellationToken);

    /// <summary>A short tap felt in the hand as recording starts, or as a held recording is slid away.</summary>
    void Tap()
    {
    }
}

/// <summary>The device has no microphone to record from, as a computer without one, or over Remote Desktop.</summary>
public sealed class NoMicrophoneException(string message) : Exception(message);

/// <summary>A kind of notification the user can turn off on its own in the platform's settings.</summary>
public enum PhoneNotificationChannel
{
    Questions,
    Replies,
    Connection
}

/// <summary>Whether notifications can work on this host now, and what stands in the way when they cannot.</summary>
public enum PhoneNotificationSupport
{
    Supported,

    /// <summary>Browsers allow notifications only on a secure (https) address.</summary>
    NeedsSecureAddress,

    /// <summary>iPhone and iPad allow them only for a web app opened from the Home Screen.</summary>
    NeedsHomeScreen,

    /// <summary>This browser cannot receive pushes at all.</summary>
    Unsupported
}

/// <summary>A browser's Web Push subscription, as it hands it to the PC.</summary>
public sealed record WebPushSubscriptionKeys(string Endpoint, string P256dh, string Auth);

/// <summary>
/// The phone's side of notifications: whether the platform may show them, and how they arrive — a
/// background connection to the PC in the app, a push subscription in a browser. Hosts without
/// notifications leave the feature hidden.
/// </summary>
public interface IPhoneNotificationPlatform
{
    bool IsAvailable { get; }

    /// <summary>The platform lets Lumi show notifications now.</summary>
    bool AreNotificationsAllowed { get; }

    /// <summary>
    /// Asking would show the platform's prompt: notifications are not allowed yet, but nothing has
    /// refused them. A browser grants this per site, and an installed web app may start out asking
    /// again. Where false and not allowed, only the platform's settings can allow them.
    /// </summary>
    bool CanRequestPermission => false;

    /// <summary>A web app opened from the Home Screen rather than in a browser tab.</summary>
    bool IsInstalledApp => false;

    /// <summary>Asks for permission where the platform needs it. True when notifications are allowed after.</summary>
    Task<bool> RequestPermissionAsync();

    /// <summary>Starts or stops the background connection for the paired PC in the saved settings.</summary>
    void Apply(bool enabled);

    /// <summary>The background connection's state now.</summary>
    PhoneNotificationLinkState LinkState { get; }

    /// <summary>Raised when <see cref="LinkState"/> changes, off the UI thread.</summary>
    event Action? LinkStateChanged;

    /// <summary>The user can turn single kinds of notifications off in the platform's settings.</summary>
    bool HasChannelSettings { get; }

    bool IsChannelEnabled(PhoneNotificationChannel channel);

    /// <summary>Lumi can open the platform's notification settings for the user.</summary>
    bool CanOpenSettings => true;

    /// <summary>Opens the platform's settings for one kind of notification, or for all of Lumi's when null.</summary>
    void OpenSettings(PhoneNotificationChannel? channel);

    /// <summary>Takes down what is shown for a chat the user just opened.</summary>
    void ClearChat(Guid chatId);

    /// <summary>Whether notifications can work here now. The app always can.</summary>
    PhoneNotificationSupport Support => PhoneNotificationSupport.Supported;

    /// <summary>
    /// A browser: instead of a background connection, the PC pushes notifications through the
    /// browser's own push service to a subscription made here (<see cref="SubscribeAsync"/>).
    /// </summary>
    bool UsesWebPush => false;

    /// <summary>
    /// Subscribes to pushes signed with the PC's key, keeping an existing subscription made with the
    /// same key. Throws when the browser refuses.
    /// </summary>
    Task<WebPushSubscriptionKeys> SubscribeAsync(string serverKey) =>
        throw new NotSupportedException("This host has no push subscriptions.");

    /// <summary>Ends this browser's push subscription, if it has one.</summary>
    Task UnsubscribeAsync() => Task.CompletedTask;

    /// <summary>
    /// Starts watching for the next test notification to reach this phone, before it is sent. True
    /// once it arrives, false when nothing arrived within <paramref name="timeout"/>, null where the
    /// platform cannot tell.
    /// </summary>
    Task<bool?> ExpectTestNotificationAsync(TimeSpan timeout) => Task.FromResult<bool?>(null);
}

internal readonly record struct NativeTextInputOverlayOptions(
    bool IsMultiline,
    int MaxLength,
    string Placeholder,
    string InputMode,
    string EnterKeyHint,
    bool IsSensitive,
    bool AutoCapitalization,
    bool ShowSuggestions,
    bool IsEnabled,
    string FontFamily,
    double FontSize,
    int FontWeight,
    string FontStyle,
    double LineHeight,
    double LetterSpacing,
    Thickness Padding,
    string TextAlignment,
    string Direction,
    bool IsDark,
    bool ForwardEnterKey,
    bool DrawUnfocusedText,
    string AccessibleName)
{
    public Func<MobileChatViewModel.AttachmentTarget?>? ImagePasteTarget { get; init; }
}

internal interface INativeTextInputOverlaySession : IDisposable
{
    (int Start, int End) Selection { get; }

    bool CanCompletePrompt(string draft) => false;

    void ObserveCompletionEligibility(Action<bool> changed) { }

    void Show(
        Rect bounds,
        Rect clipBounds,
        string value,
        NativeTextInputOverlayOptions options);

    void Hide();

    void FocusAt(int caretIndex);

    /// <summary>Focuses the input with the characters from <paramref name="start"/> to <paramref name="end"/> selected.</summary>
    void Select(int start, int end) => FocusAt(end);

    void Blur();
}

internal interface INativeTextInputOverlayPresenter
{
    bool IsAvailable { get; }

    INativeTextInputOverlaySession Create(
        Action<string, int> textChanged,
        Func<Key, KeyModifiers, bool> keyPressed,
        Action<bool> focusChanged);
}

public enum WebAppInstallMode
{
    Unavailable,
    NativePrompt,
    Apple,
    Android,
    Browser
}

public enum WebAppInstallResult
{
    Unavailable,
    Accepted,
    Dismissed
}

public interface IMobileHostEnvironment
{
    bool HasFixedEndpoint { get; }

    string? FixedBaseUrl { get; }

    string FixedEndpointName { get; }

    Action? ReloadWebApp => null;

    Func<string, bool>? OpenComputerWebApp => null;

    Action? SignInToGateway => null;

    Action? ApplyWebAppUpdate => null;

    Action? CheckWebAppUpdate => null;

    WebAppInstallMode WebAppInstallMode => WebAppInstallMode.Unavailable;

    Task<WebAppInstallResult> InstallWebAppAsync() => Task.FromResult(WebAppInstallResult.Unavailable);
}

public interface IRemoteDownloadStore
{
    string? TryGet(string category, string key);

    Task<string> StoreAsync(
        string category,
        string key,
        string fileName,
        string contentType,
        Stream source,
        long maxBytes,
        CancellationToken cancellationToken);

    void Release(string category, string key);
}

internal interface INativeComposerEditorFactory
{
    bool IsAvailable { get; }

    IPlatformHandle Create(
        NativeComposerEditorHost host,
        IPlatformHandle parent);

    void Destroy(
        NativeComposerEditorHost host,
        IPlatformHandle control);

    void ApplyText(NativeComposerEditorHost host, string text);

    void ApplyPlaceholder(
        NativeComposerEditorHost host,
        string placeholder);

    int GetCaretIndex(NativeComposerEditorHost host);

    bool CanCompletePrompt(NativeComposerEditorHost host) => false;

    bool PromptCompletionFits(NativeComposerEditorHost host) => false;

    void ShowPromptCompletion(NativeComposerEditorHost host, string? suffix) { }

    void FocusAt(NativeComposerEditorHost host, int caretIndex);

    /// <summary>Focuses the editor with <paramref name="length"/> characters from <paramref name="start"/> selected.</summary>
    void FocusSelect(NativeComposerEditorHost host, int start, int length) =>
        FocusAt(host, start + length);

    void FocusAtEnd(NativeComposerEditorHost host);

    void Blur(NativeComposerEditorHost host);
}

public static class MobilePlatformServices
{
    private static readonly object MessageLongPressSync = new();
    private static Action? _armedMessageLongPress;
    private static bool _isMessageLongPressActive;

    public static IProducedFileOpener ProducedFileOpener { get; set; } =
        new DefaultProducedFileOpener();

    public static IPdfPreviewRenderer PdfPreviewRenderer { get; set; } =
        new DefaultPdfPreviewRenderer();

    /// <summary>A host that can render HTML supplies a sandboxed view of the downloaded file.</summary>
    public static Func<string, string, Control>? HtmlPreviewFactory { get; set; }

    internal static Func<ViewModels.FilePreviewViewModel, DocumentPreview>? DocumentPreviewFactory { get; set; }

    /// <summary>A host that can play audio and video in the preview; elsewhere they open in another app.</summary>
    public static IMediaPreviewPlayer? MediaPreviewPlayer { get; set; }

    /// <summary>
    /// This computer's icon for a kind of file, by the file's name, where it has one. Null elsewhere: files then show
    /// Lumi's own line icons.
    /// </summary>
    public static Func<string, IImage?>? FileIcon { get; set; }

    public static ITextShareService TextShare { get; set; } = new DefaultTextShareService();

    /// <summary>
    /// The platform's tick for a long press that did something: a message's menu, or words selected in place. Null
    /// where there is none.
    /// </summary>
    public static Action? LongPressFeedback { get; set; }

    /// <summary>
    /// Whether the phone asks its apps not to animate: Android's Remove animations or battery saver, or a browser's
    /// reduced motion. Asked when the app starts and each time the user returns to it. Null where nothing says so.
    /// </summary>
    public static Func<bool>? IsMotionReduced { get; set; }

    /// <summary>The web app can keep drawing a committed animation while its UI thread opens a chat.</summary>
    internal static bool HasRenderWorker { get; set; }

    /// <summary>
    /// The camera, for a photo taken straight into a message: the Android app's, or a mobile browser's in the
    /// web app.
    /// </summary>
    public static IPhotoCapture PhotoCapture { get; set; } = new DefaultPhotoCapture();

    /// <summary>The microphone, for dictation: the Android app's, or a browser's in the web app.</summary>
    public static IVoiceRecorder VoiceRecorder { get; set; } = new DefaultVoiceRecorder();

    public static IPhoneNotificationPlatform Notifications { get; set; } = new DefaultPhoneNotificationPlatform();

    internal static PhoneTunnelStore? PhoneTunnels { get; set; }

    internal static INativeTextInputOverlayPresenter TextInputOverlayPresenter { get; set; } =
        new DefaultNativeTextInputOverlayPresenter();

    public static IMobileHostEnvironment HostEnvironment { get; set; } =
        new DefaultMobileHostEnvironment();

    /// <summary>
    /// Connectivity changes for the connection supervisor. Android and the browser host install
    /// platform monitors; desktop hosts observe System.Net.NetworkInformation.NetworkChange.
    /// </summary>
    public static IRemoteNetworkMonitor NetworkMonitor
    {
        get => _networkMonitor ?? SystemNetworkMonitor.Instance;
        set => _networkMonitor = value;
    }

    private static IRemoteNetworkMonitor? _networkMonitor;

    public static string? DeviceNameOverride { get; set; }

    internal static INativeComposerEditorFactory NativeComposerEditorFactory { get; set; } =
        new DefaultNativeComposerEditorFactory();

    internal static void ResetTextInputOverlayPresenter(
        INativeTextInputOverlayPresenter? expected = null)
    {
        if (expected is null || ReferenceEquals(TextInputOverlayPresenter, expected))
            TextInputOverlayPresenter = new DefaultNativeTextInputOverlayPresenter();
    }

    internal static void ResetNativeComposerEditorFactory(
        INativeComposerEditorFactory? expected = null)
    {
        if (expected is null || ReferenceEquals(NativeComposerEditorFactory, expected))
            NativeComposerEditorFactory = new DefaultNativeComposerEditorFactory();
    }

    /// <summary>
    /// A touch went down on a message: if the platform's long-press detector fires before it lifts, the message's
    /// actions open (<paramref name="present"/>).
    /// </summary>
    internal static void ArmMessageLongPress(Action present)
    {
        lock (MessageLongPressSync)
        {
            _armedMessageLongPress = present;
            _isMessageLongPressActive = true;
        }
    }

    /// <summary>The platform detected a long press: opens the armed message's actions, if a message was pressed.</summary>
    internal static bool PresentMessageLongPress()
    {
        Action? present;
        lock (MessageLongPressSync)
        {
            present = _armedMessageLongPress;
            _armedMessageLongPress = null;
        }

        present?.Invoke();
        return present is not null;
    }

    internal static bool IsMessageLongPressActive()
    {
        lock (MessageLongPressSync)
            return _isMessageLongPressActive;
    }

    internal static void ClearMessageLongPress()
    {
        lock (MessageLongPressSync)
        {
            _armedMessageLongPress = null;
            _isMessageLongPressActive = false;
        }
    }
}

internal static class ProducedFileExport
{
    public static async Task<long> CopyAndVerifyAsync(
        string sourcePath,
        Func<Task<Stream>> openWriteAsync,
        Func<Task<Stream>> openReadAsync,
        CancellationToken cancellationToken)
    {
        var expectedLength = new FileInfo(sourcePath).Length;
        byte[] expectedHash;
        var buffer = new byte[64 * 1024];
        using var sourceHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var source = File.OpenRead(sourcePath))
        await using (var output = await openWriteAsync())
        {
            if (output.CanSeek)
                output.SetLength(0);

            while (true)
            {
                var read = await source.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                    break;

                sourceHash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            await output.FlushAsync(cancellationToken);
            expectedHash = sourceHash.GetHashAndReset();
        }

        long actualLength = 0;
        byte[] actualHash;
        using var destinationHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var verification = await openReadAsync())
        {
            while (true)
            {
                var read = await verification.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                    break;

                destinationHash.AppendData(buffer, 0, read);
                actualLength += read;
            }

            actualHash = destinationHash.GetHashAndReset();
        }

        if (actualLength != expectedLength
            || !CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
        {
            throw new IOException(
                Strings.Get("SavedFileLengthMismatch", actualLength, expectedLength));
        }

        return actualLength;
    }
}

internal sealed class DefaultProducedFileOpener : IProducedFileOpener
{
    public Task<bool> TryOpenAsync(
        string downloadedPath,
        string displayName,
        CancellationToken cancellationToken) =>
        Task.FromResult(false);
}

internal sealed class DefaultPdfPreviewRenderer : IPdfPreviewRenderer
{
    public bool IsAvailable => false;

    public Task<IPdfPreviewDocument> OpenAsync(string path, CancellationToken cancellationToken) =>
        throw new PlatformNotSupportedException("This platform has no PDF renderer.");
}

internal sealed class DefaultTextShareService : ITextShareService
{
    public bool IsAvailable => false;

    public bool TryShare(string text, string? subject) => false;
}

internal sealed class DefaultPhotoCapture : IPhotoCapture
{
    public bool IsAvailable => false;

    public Task<CapturedPhoto?> TakePhotoAsync() => Task.FromResult<CapturedPhoto?>(null);
}

internal sealed class DefaultVoiceRecorder : IVoiceRecorder
{
    public bool IsAvailable => false;

    public Task<MicrophoneAccess> RequestAccessAsync() => Task.FromResult(MicrophoneAccess.Denied);

    public Task<IAsyncDisposable> StartAsync(Action<ReadOnlyMemory<byte>> onAudio, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This device has no microphone Lumi can record from.");
}

internal sealed class DefaultPhoneNotificationPlatform : IPhoneNotificationPlatform
{
    public bool IsAvailable => false;

    public bool AreNotificationsAllowed => false;

    public Task<bool> RequestPermissionAsync() => Task.FromResult(false);

    public void Apply(bool enabled)
    {
    }

    public PhoneNotificationLinkState LinkState => PhoneNotificationLinkState.Stopped;

    public event Action? LinkStateChanged
    {
        add { }
        remove { }
    }

    public bool HasChannelSettings => false;

    public bool IsChannelEnabled(PhoneNotificationChannel channel) => false;

    public void OpenSettings(PhoneNotificationChannel? channel)
    {
    }

    public void ClearChat(Guid chatId)
    {
    }
}

internal sealed class DefaultNativeTextInputOverlayPresenter : INativeTextInputOverlayPresenter
{
    public bool IsAvailable => false;

    public INativeTextInputOverlaySession Create(
        Action<string, int> textChanged,
        Func<Key, KeyModifiers, bool> keyPressed,
        Action<bool> focusChanged) =>
        throw new PlatformNotSupportedException(
            "A native text input overlay is not registered on this platform.");
}

internal sealed class DefaultMobileHostEnvironment : IMobileHostEnvironment
{
    public bool HasFixedEndpoint => false;

    public string? FixedBaseUrl => null;

    public string FixedEndpointName => "Lumi";
}

internal sealed class DefaultNativeComposerEditorFactory : INativeComposerEditorFactory
{
    public bool IsAvailable => false;

    public IPlatformHandle Create(
        NativeComposerEditorHost host,
        IPlatformHandle parent) =>
        throw new PlatformNotSupportedException(
            "A native composer editor is not registered on this platform.");

    public void Destroy(
        NativeComposerEditorHost host,
        IPlatformHandle control)
    {
    }

    public void ApplyText(NativeComposerEditorHost host, string text)
    {
    }

    public void ApplyPlaceholder(
        NativeComposerEditorHost host,
        string placeholder)
    {
    }

    public int GetCaretIndex(NativeComposerEditorHost host) => host.Text.Length;

    public void FocusAt(NativeComposerEditorHost host, int caretIndex)
    {
    }

    public void FocusAtEnd(NativeComposerEditorHost host)
    {
    }

    public void Blur(NativeComposerEditorHost host) => host.SetInputFocusFromNative(false);
}
