using Android.Animation;
using Android.App;
using Android.OS;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Avalonia.Media;
using Lumi.Mobile;
using Lumi.Mobile.Services;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Android;

/// <summary>The name under the launcher icon. A preview build (-p:LumiPreview=true) says so.</summary>
internal static class LumiAppLabel
{
#if LUMI_PREVIEW
    public const string Text = "Lumi Preview";
#elif LUMI_MOBILE_SMOOTHNESS
    public const string Text = "Lumi Smoothness";
#else
    public const string Text = "Lumi";
#endif
}

/// <summary>
/// The Android application object. Avalonia 12 builds the app here rather than in the activity, so
/// this is where the shared <see cref="App"/> is configured.
/// </summary>
[Application(
    Label = LumiAppLabel.Text,
    Icon = "@mipmap/ic_launcher",
    RoundIcon = "@mipmap/ic_launcher_round",
    AllowBackup = false,
    SupportsRtl = true,
    UsesCleartextTraffic = true)]
public class MainApplication : AvaloniaAndroidApplication<App>
{
    public MainApplication(IntPtr handle, JniHandleOwnership ownership)
        : base(handle, ownership)
    {
        // Before anything else: a crash during Avalonia startup is exactly the one we cannot see.
        RemotePlatformServices.RouteVerifier = new AndroidRemoteRouteVerifier(this);
        MobilePlatformServices.NetworkMonitor = new AndroidNetworkMonitor(this);
        MobilePlatformServices.ProducedFileOpener = new AndroidProducedFileOpener(this);
        MobilePlatformServices.PdfPreviewRenderer = new AndroidPdfPreviewRenderer();
        MobilePlatformServices.HtmlPreviewFactory = (path, name) => new AndroidHtmlPreview(path, name);
        MobilePlatformServices.DocumentPreviewFactory = file => new AndroidDocumentPreview(file);
        MobilePlatformServices.MediaPreviewPlayer = new AndroidMediaPlayer();
        MobilePlatformServices.TextShare = new AndroidTextShareService(this);
        MobilePlatformServices.PhotoCapture = new AndroidPhotoCapture(this);
        MobilePlatformServices.VoiceRecorder = new AndroidVoiceRecorder(this);
        MobilePlatformServices.Notifications = new Notifications.AndroidPhoneNotificationPlatform(this);
        MobilePlatformServices.IsMotionReduced = static () => !ValueAnimator.AreAnimatorsEnabled();
        MobilePlatformServices.PhoneTunnels = new PhoneTunnelStore(new AndroidTunnelPlatform(this));
        // Strata/theme defaults read the culture when their types and XAML are first loaded.
#if LUMI_MOBILE_SMOOTHNESS
        Strings.Load("en");
        App.ShellFactory = Lumi.Mobile.Smoothness.MobileSmoothnessFixture.CreateShell;
#else
        Strings.Load(new MobileSettingsStore().Load().Language);
#endif
        MobilePlatformServices.DeviceNameOverride = ResolveDeviceName();
        System.Diagnostics.Trace.Listeners.Add(new LogcatTraceListener());
        CrashReporter.Install();
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder) =>
        base.CustomizeAppBuilder(builder)
            .WithInterFont()
            // Keep glass intermediates reusable in large, high-DPI chats.
            .With(new SkiaOptions { MaxGpuResourceSizeBytes = 128 * 1024 * 1024 });

    private static string ResolveDeviceName()
    {
        var model = Build.Model?.Trim();
        return string.IsNullOrWhiteSpace(model)
            || model.StartsWith("sdk_", StringComparison.OrdinalIgnoreCase)
            ? Strings.Get("AndroidPhone")
            : model;
    }
}
