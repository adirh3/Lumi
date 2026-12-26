using Avalonia;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Velopack;
#if DEBUG
using AvaloniaMcp.Diagnostics;
#endif

namespace Lumi;

class Program
{
    internal const string RestartAfterCurrentInstanceExitArgument =
        "--restart-after-current-instance-exit";
    private static int _fatalExceptionStarted;

    private enum PrimaryTransitionResult
    {
        BecamePrimary,
        Redirected,
        ExitForRestart,
        TimedOut
    }

    /// <summary>When true, the onboarding flow is shown even if the user is already onboarded (debug only).</summary>
    public static bool ForceOnboarding { get; private set; }

    /// <summary>
    /// When true, What's new opens after Lumi starts whatever the profile has seen, without recording it
    /// (--whats-new, or --whats-new-from with the version it counts from, else 1.0).
    /// </summary>
    public static bool ForceWhatsNew { get; private set; }

    /// <summary>The version a forced What's new counts from (--whats-new-from 1.0.1).</summary>
    public static string? WhatsNewFrom { get; private set; }

    internal static CrashReportData? PendingCrashReport { get; private set; }
    internal static SingleInstanceCoordinator? SingleInstance { get; private set; }
    /// <summary>The default name in Devices. A preview can stand in for another computer.</summary>
    internal static string RemoteDeviceName { get; private set; } = SystemDeviceName();

    private static string SystemDeviceName()
    {
        // On Windows MachineName is the upper-case, potentially truncated NetBIOS name.
        try { return System.Net.Dns.GetHostName(); }
        catch (System.Net.Sockets.SocketException ex)
        {
            Trace.TraceWarning("[Devices] Could not read the device name: {0}", ex.Message);
            return Environment.MachineName;
        }
    }

    /// <summary>Where a Devices preview looks for the others; empty in every normal run.</summary>
    internal static int[] DevicePreviewPorts { get; private set; } = [];
    /// <summary>Only these test profiles may be contacted by a Dev Tunnel preview.</summary>
    internal static string[] DevicePreviewTunnels { get; private set; } = [];
    internal static bool IsMemoryCheck
    {
        get
        {
#if DEBUG || MEMORY_CHECK
            return MemoryHarnessOptions?.Check.Enabled == true;
#else
            return false;
#endif
        }
    }
#if DEBUG || MEMORY_CHECK
    public static MemoryDiagnostics.MemoryHarnessOptions? MemoryHarnessOptions { get; private set; }
    internal static MemoryDiagnostics.MemoryProfileManifest? MemoryProfile { get; private set; }
#endif
#if DEBUG
    /// <summary>When true, opens Lumi directly into the agent debug transcript fixture.</summary>
    public static bool OpenAgentDebugHarness { get; private set; }
    public static bool OpenInteractiveControlsFixture { get; private set; }
    public static bool OpenAttentionFixture { get; private set; }
    internal static bool OpenDevicesPreview { get; private set; }

    /// <summary>When true, debug automation starts in the main app without first-run onboarding.</summary>
    public static bool SkipOnboarding { get; private set; }

    /// <summary>
    /// When true, the profile's background jobs are kept as they are but never run, so a debug instance can open a copy
    /// of a real profile without repeating its jobs (debug only).
    /// </summary>
    public static bool NoBackgroundJobs { get; private set; }

    /// <summary>
    /// When true, this debug instance runs its scheduled and script jobs, which debug builds otherwise leave to the
    /// installed Lumi. Meant for an isolated profile whose own jobs are paused, such as a copy of a real one.
    /// </summary>
    public static bool RunBackgroundJobs { get; private set; }

    /// <summary>Parsed options for the UI responsiveness harness (enabled via CLI flag, debug only).</summary>
    public static UiPerf.UiHarnessOptions? UiHarnessOptions { get; private set; }

    /// <summary>Parsed options for the history-scale harness, which measures large real-shaped profiles (debug only).</summary>
    public static MemoryDiagnostics.HistoryHarnessOptions? HistoryHarnessOptions { get; private set; }

    /// <summary>When true, runs the DEBUG-only animation lifecycle retention proof once the window opens.</summary>
    public static bool AnimationLifecycleLeakReproEnabled { get; private set; }

    /// <summary>When true, Lumi shows only its loading window and keeps it open (debug only).</summary>
    public static bool StartupPreview { get; private set; }

    internal static bool BrowserNativeHarnessEnabled { get; private set; }
    internal static bool BrowserNativeHarnessKeepOpen { get; private set; }
    internal static string? BrowserNativeHarnessOutput { get; private set; }

    /// <summary>The Copilot model that answers for Antigravity's in this run.</summary>
    internal static string? AntigravityCopilotModel { get; private set; }
    internal static Qa.QaSmokeOptions? QaSmokeOptions { get; private set; }
#endif

    [STAThread]
    public static void Main(string[] args)
    {
        // Velopack must run before anything else — it may apply updates and exit immediately
        VelopackApp.Build().Run();
        if (args is ["ask" or "acp", ..])
        {
            if (args[0] == "ask")
                AttachParentConsole();
            Environment.ExitCode = Services.LocalApi.LumiCommand.RunAsync(args).GetAwaiter().GetResult();
            return;
        }
        Services.InstalledAppWorkingDirectory.Configure();

        if (TryConfigureCrashReporterMode(args))
        {
            BuildAvaloniaApp()
                .StartWithClassicDesktopLifetime([]);
            return;
        }

        ForceOnboarding = args.Contains("--onboarding", StringComparer.OrdinalIgnoreCase);
        ForceWhatsNew = args.Contains("--whats-new", StringComparer.OrdinalIgnoreCase);
        var whatsNewFromIndex = Array.FindIndex(args, value =>
            value.Equals("--whats-new-from", StringComparison.OrdinalIgnoreCase));
        if (whatsNewFromIndex >= 0 && whatsNewFromIndex + 1 < args.Length)
        {
            ForceWhatsNew = true;
            WhatsNewFrom = args[whatsNewFromIndex + 1];
        }

#if DEBUG || MEMORY_CHECK
        try
        {
            MemoryHarnessOptions = MemoryDiagnostics.MemoryHarnessOptions.Parse(args);
            if (MemoryHarnessOptions.Check.Enabled)
            {
                AttachParentConsole();
                if (MemoryHarnessOptions.Check.EvaluationFile is { } evaluation)
                {
                    Environment.ExitCode = MemoryDiagnostics.MemoryRegression.RunEvaluation(evaluation);
                    return;
                }
                if (MemoryHarnessOptions.Check.PrepareOnly)
                {
                    MemoryDiagnostics.MemoryCheckProfile.Prepare(MemoryHarnessOptions.Check);
                    return;
                }
                MemoryProfile = MemoryDiagnostics.MemoryCheckProfile.ValidatePrepared(MemoryHarnessOptions.Check);
            }
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
                                      or InvalidOperationException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            AttachParentConsole();
            Console.Error.WriteLine("[memory-check] Profile/options failed: " + error);
            Environment.ExitCode = 1;
            return;
        }
#endif
#if DEBUG
        try { QaSmokeOptions = Qa.QaSmokeOptions.Parse(args); }
        catch (ArgumentException error)
        {
            AttachParentConsole();
            Console.Error.WriteLine(error.Message);
            Environment.ExitCode = 2;
            return;
        }
        if (QaSmokeOptions.Enabled)
        {
            AttachParentConsole();
            EnsureIsolatedHarnessAppDataDir("qa-smoke");
            SkipOnboarding = true;
        }
        OpenInteractiveControlsFixture = args.Any(DebugAgentHarness.IsInteractiveControlsFlag);
        OpenAttentionFixture = args.Contains("--debug-needs-you", StringComparer.OrdinalIgnoreCase);
        OpenDevicesPreview = args.Contains("--devices-preview", StringComparer.OrdinalIgnoreCase);
        if (OpenDevicesPreview)
        {
            EnsureIsolatedHarnessAppDataDir("devices-preview");
            if (Environment.GetEnvironmentVariable("LUMI_DEBUG_DEVICE_NAME") is { Length: > 0 and <= 64 } name)
                RemoteDeviceName = name;
            // Where the other previews listen: never the default port, where the user's own Lumi may be.
            DevicePreviewPorts = (Environment.GetEnvironmentVariable("LUMI_DEBUG_DEVICE_PORTS") ?? "")
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(int.Parse).Where(port => port != RemoteProtocol.DefaultPort).ToArray();
            DevicePreviewTunnels = (Environment.GetEnvironmentVariable("LUMI_DEBUG_DEVICE_TUNNELS") ?? "")
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        }
        OpenAgentDebugHarness = OpenAttentionFixture || OpenInteractiveControlsFixture || args.Any(DebugAgentHarness.IsUiHarnessFlag);
        SkipOnboarding = QaSmokeOptions.Enabled || OpenDevicesPreview || args.Contains("--skip-onboarding", StringComparer.OrdinalIgnoreCase)
            || args.Contains("--no-onboarding", StringComparer.OrdinalIgnoreCase);
        NoBackgroundJobs = OpenDevicesPreview || args.Contains("--no-background-jobs", StringComparer.OrdinalIgnoreCase);
        RunBackgroundJobs = !NoBackgroundJobs && args.Contains("--run-background-jobs", StringComparer.OrdinalIgnoreCase);
        if (OpenAgentDebugHarness)
        {
            EnsureIsolatedHarnessAppDataDir("agent-debug");
            SkipOnboarding = true;
        }

        var antigravityIndex = Array.FindIndex(args, value => value.Equals("--antigravity-on-copilot", StringComparison.OrdinalIgnoreCase));
        if (antigravityIndex >= 0)
        {
            AntigravityCopilotModel = args.ElementAtOrDefault(antigravityIndex + 1) is { } model && !model.StartsWith("--", StringComparison.Ordinal)
                ? model : "gpt-6-luna";
            EnsureIsolatedHarnessAppDataDir("antigravity");
        }

        BrowserNativeHarnessEnabled = args.Contains("--test-browser-native", StringComparer.OrdinalIgnoreCase);
        BrowserNativeHarnessKeepOpen = args.Contains("--browser-native-keep-open", StringComparer.OrdinalIgnoreCase);
        var browserOutputIndex = Array.FindIndex(args, value =>
            value.Equals("--browser-native-output", StringComparison.OrdinalIgnoreCase));
        if (browserOutputIndex >= 0 && browserOutputIndex + 1 < args.Length)
            BrowserNativeHarnessOutput = Path.GetFullPath(args[browserOutputIndex + 1]);
        if (BrowserNativeHarnessEnabled)
        {
            AttachParentConsole();
            EnsureIsolatedHarnessAppDataDir("browser-native", forceNew: true);
            SkipOnboarding = true;
        }

        // The UI responsiveness harness boots the real headed app, so it integrates with normal
        // startup. It must run in an isolated app-data dir (set BEFORE any DataStore access) so the
        // user's real Lumi data is never touched, and it skips onboarding on the fresh data dir.
        UiHarnessOptions = UiPerf.UiHarnessOptions.Parse(args);
        if (UiHarnessOptions.Enabled)
        {
            AttachParentConsole();
            EnsureIsolatedHarnessAppDataDir("ui-perf");
            SkipOnboarding = true;
        }

        if (MemoryHarnessOptions.Enabled)
        {
            AttachParentConsole();
            EnsureIsolatedHarnessAppDataDir("memory-stress");
            SkipOnboarding = true;
        }

        // The history-scale harness measures a caller-provided large profile (a copy, never the
        // user's own data), so it requires LUMI_APPDATA_DIR instead of creating a fresh one.
        HistoryHarnessOptions = MemoryDiagnostics.HistoryHarnessOptions.Parse(args);
        if (HistoryHarnessOptions.Enabled)
        {
            AttachParentConsole();
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LUMI_APPDATA_DIR")))
            {
                Console.WriteLine("[history] LUMI_APPDATA_DIR must point at a copy of a profile; refusing to run.");
                Environment.ExitCode = 2;
                return;
            }

            SkipOnboarding = true;
        }

        // Animation lifecycle retention proof — boots the real headed app (needs a real Compositor),
        // runs in an isolated app-data dir, and skips onboarding on the fresh data dir.
        AnimationLifecycleLeakReproEnabled = args.Any(AnimationLifecycleLeakRepro.IsFlag);
        if (AnimationLifecycleLeakReproEnabled)
        {
            AttachParentConsole();
            EnsureIsolatedHarnessAppDataDir("animation-leak-repro");
            SkipOnboarding = true;
        }

        StartupPreview = args.Contains("--startup-preview", StringComparer.OrdinalIgnoreCase);

        if (args.Any(DebugAgentHarness.IsChatStressFlag))
        {
            AttachParentConsole();
            RunChatStressAsync().GetAwaiter().GetResult();
            return;
        }

        if (args.Any(DebugAgentHarness.IsNativeMcpStressFlag))
        {
            AttachParentConsole();
            RunNativeMcpStressAsync().GetAwaiter().GetResult();
            return;
        }

        if (args.Any(DebugAgentHarness.IsProxyMcpStressFlag))
        {
            AttachParentConsole();
            RunProxyMcpStressAsync().GetAwaiter().GetResult();
            return;
        }

        if (args.Any(DebugAgentHarness.IsSessionReapFlag))
        {
            AttachParentConsole();
            RunSessionReapStressAsync().GetAwaiter().GetResult();
            return;
        }

        // Headless agent test mode — no UI, just runs the onboarding agent and prints output
        if (args.Contains("--test-onboarding-agent", StringComparer.OrdinalIgnoreCase))
        {
            AttachParentConsole();
            RunAgentTestAsync().GetAwaiter().GetResult();
            return;
        }

        // Writes the installed icons (app, installer, Android, web app) from the icon Lumi draws.
        if (args.Any(Services.AppIconAssets.IsFlag))
        {
            AttachParentConsole();
            Environment.ExitCode = Services.AppIconAssets.Write();
            return;
        }
#endif

        var wasToastActivated = NotificationService.IsToastActivationLaunch(args);
        var singleInstance = SingleInstanceCoordinator.Create();
        AppActivationRequest? initialActivation = null;
        var waitForCurrentInstanceExit = args.Contains(
            RestartAfterCurrentInstanceExitArgument,
            StringComparer.OrdinalIgnoreCase);

        if (!singleInstance.IsPrimaryInstance)
        {
            if (waitForCurrentInstanceExit)
            {
                if (!singleInstance.TryBecomePrimary(TimeSpan.FromMinutes(1)))
                {
                    Trace.TraceError(
                        "[SingleInstance] Timed out waiting for the current process to exit during restart.");
                    singleInstance.Dispose();
                    return;
                }
            }
            else
            {
                Guid? chatId = null;
                if (wasToastActivated)
                {
                    NotificationService.InitializeActivationHandling();
                    try
                    {
                        chatId = NotificationService
                            .WaitForActivationAsync(TimeSpan.FromSeconds(5))
                            .GetAwaiter()
                            .GetResult();
                    }
                    catch (TimeoutException)
                    {
                        Trace.TraceWarning(
                            "[Notification] Toast activation arguments were not delivered before timeout.");
                    }
                }

                var activation = new AppActivationRequest(chatId);
                var redirectResult = singleInstance
                    .RedirectActivationAsync(activation, TimeSpan.FromSeconds(5))
                    .GetAwaiter()
                    .GetResult();
                if (redirectResult == ActivationRedirectResult.Accepted)
                {
                    singleInstance.Dispose();
                    return;
                }

                if (redirectResult == ActivationRedirectResult.PrimaryRestarting)
                {
                    singleInstance.Dispose();
                    return;
                }

                if (redirectResult == ActivationRedirectResult.PrimaryShuttingDown)
                {
                    var transition = WaitForPrimaryTransition(
                        singleInstance,
                        activation,
                        TimeSpan.FromMinutes(1));
                    if (transition is PrimaryTransitionResult.Redirected
                        or PrimaryTransitionResult.ExitForRestart)
                    {
                        singleInstance.Dispose();
                        return;
                    }

                    if (transition == PrimaryTransitionResult.TimedOut)
                    {
                        singleInstance.Dispose();
                        return;
                    }
                }
                else if (!singleInstance.TryBecomePrimary(TimeSpan.FromSeconds(3)))
                {
                    singleInstance.Dispose();
                    return;
                }

                initialActivation = activation;
            }
        }

        NotificationService.InitializeActivationHandling();
        SingleInstance = singleInstance;
        Action<Guid?> notificationActivationHandler =
            chatId => singleInstance.PublishActivation(new AppActivationRequest(chatId));
        NotificationService.SetActivationHandler(notificationActivationHandler);

        if (initialActivation is AppActivationRequest activationRequest)
            singleInstance.PublishActivation(activationRequest);

        AppDomain.CurrentDomain.UnhandledException += OnCurrentDomainUnhandledException;
        Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;
        try
        {
            BuildAvaloniaApp()
                .StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            TryStartCrashReporter(ex, "Application lifetime", out _, out _);
            Environment.ExitCode = 1;
        }
        finally
        {
            NotificationService.ClearActivationHandler(notificationActivationHandler);
            SingleInstance = null;
            singleInstance.Dispose();
            Dispatcher.UIThread.UnhandledException -= OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException -= OnCurrentDomainUnhandledException;
        }
    }

    private static PrimaryTransitionResult WaitForPrimaryTransition(
        SingleInstanceCoordinator singleInstance,
        AppActivationRequest activation,
        TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (singleInstance.TryBecomePrimary(TimeSpan.FromMilliseconds(100)))
                return PrimaryTransitionResult.BecamePrimary;

            var remaining = timeout - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
                break;

            var redirectTimeout = remaining < TimeSpan.FromSeconds(1)
                ? remaining
                : TimeSpan.FromSeconds(1);
            var redirectResult = singleInstance
                .RedirectActivationAsync(activation, redirectTimeout)
                .GetAwaiter()
                .GetResult();

            if (redirectResult == ActivationRedirectResult.Accepted)
                return PrimaryTransitionResult.Redirected;

            if (redirectResult == ActivationRedirectResult.PrimaryRestarting)
                return PrimaryTransitionResult.ExitForRestart;

            Thread.Sleep(100);
        }

        Trace.TraceError("[SingleInstance] Timed out waiting for the primary process transition.");
        return PrimaryTransitionResult.TimedOut;
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (IsAvaloniaTextSelectionBoundsFailure(e.Exception))
        {
            System.Diagnostics.Trace.TraceWarning(
                "Suppressed known Avalonia text-selection exception: {0}", e.Exception);
            e.Handled = true;
            return;
        }

        e.Handled = true;
        if (TryStartCrashReporter(e.Exception, "Avalonia UI dispatcher", out var report, out var error))
        {
            Environment.Exit(1);
            return;
        }

        if (Application.Current is App app && app.TryShowCrashReportFallback(report, error))
            return;

        System.Diagnostics.Trace.TraceError(
            "Failed to start Lumi's crash reporter: {0}", error);
        Environment.Exit(1);
    }

    private static void OnCurrentDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception
            ?? new InvalidOperationException($"Unhandled non-exception object: {e.ExceptionObject}");
        TryStartCrashReporter(exception, "AppDomain", out _, out _);
    }

    private static bool TryStartCrashReporter(
        Exception exception,
        string source,
        out CrashReportData report,
        out string error)
    {
        report = CrashReportData.Create(
            exception,
            source,
            ResolveIsDarkTheme());

        if (Interlocked.CompareExchange(ref _fatalExceptionStarted, 1, 0) != 0)
        {
            error = "A crash report is already being handled.";
            return false;
        }

        System.Diagnostics.Trace.TraceError("Unhandled Lumi exception ({0}): {1}", source, exception);
        return CrashReportService.TryLaunchReporter(report, out error);
    }

    private static bool ResolveIsDarkTheme()
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return true;

        return Application.Current?.ActualThemeVariant != ThemeVariant.Light;
    }

    private static bool TryConfigureCrashReporterMode(string[] args)
    {
#if DEBUG
        if (args.Contains(CrashReportService.DebugCrashReportArgument, StringComparer.OrdinalIgnoreCase))
        {
            PendingCrashReport = CreateDebugCrashReport();
            return true;
        }
#endif

        if (!CrashReportService.TryGetHandoffPath(args, out var reportPath))
            return false;

        if (string.IsNullOrWhiteSpace(reportPath))
        {
            PendingCrashReport = CrashReportData.Create(
                new InvalidDataException("The crash report path was not provided."),
                "Crash reporter handoff",
                isDarkTheme: true);
            return true;
        }

        if (!CrashReportService.TryLoadHandoffReport(reportPath, out var report, out var error)
            || report is null)
        {
            PendingCrashReport = CrashReportData.Create(
                new InvalidDataException($"The crash report could not be loaded: {error}"),
                "Crash reporter handoff",
                isDarkTheme: true);
        }
        else
        {
            PendingCrashReport = report;
        }

        CrashReportService.TryDeleteHandoffReport(reportPath);
        return true;
    }

    internal static bool IsAvaloniaTextSelectionBoundsFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is InvalidOperationException
                && string.Equals(current.Message, "Covered length must be greater than zero.", StringComparison.Ordinal)
                && IsAvaloniaTextSelectionStack(current.StackTrace))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAvaloniaTextSelectionStack(string? stackTrace)
    {
        if (string.IsNullOrEmpty(stackTrace)
            || !stackTrace.Contains("HitTestTextRange", StringComparison.Ordinal))
        {
            return false;
        }

        return stackTrace.Contains("TextLineImpl.GetTextBounds", StringComparison.Ordinal)
            && stackTrace.Contains("TextLayout.HitTestTextRange", StringComparison.Ordinal);
    }

#if DEBUG
    private static CrashReportData CreateDebugCrashReport()
    {
        try
        {
            try
            {
                throw new ArgumentException("Synthetic inner exception with diagnostic context.");
            }
            catch (Exception inner)
            {
                throw new InvalidOperationException(
                    "Synthetic unhandled exception for the crash-report window.",
                    inner);
            }
        }
        catch (Exception exception)
        {
            return CrashReportData.Create(
                exception,
                "Debug crash reporter preview",
                isDarkTheme: true);
        }
    }

    private static async System.Threading.Tasks.Task RunAgentTestAsync()
    {
        var copilotService = new Services.CopilotService();
        await copilotService.ConnectAsync(default);
        await OnboardingAgentTest.RunAsync(copilotService, default);
    }

    private static async System.Threading.Tasks.Task RunChatStressAsync()
    {
        var copilotService = new Services.CopilotService();
        var exitCode = await DebugAgentHarness.RunChatStressAsync(copilotService, default);
        Environment.ExitCode = exitCode;
    }

    private static async System.Threading.Tasks.Task RunNativeMcpStressAsync()
    {
        var copilotService = new Services.CopilotService();
        var exitCode = await DebugAgentHarness.RunNativeMcpStressAsync(copilotService, default);
        Environment.ExitCode = exitCode;
    }

    private static async System.Threading.Tasks.Task RunProxyMcpStressAsync()
    {
        var copilotService = new Services.CopilotService();
        var exitCode = await DebugAgentHarness.RunProxyMcpStressAsync(copilotService, default);
        Environment.ExitCode = exitCode;
    }

    private static async System.Threading.Tasks.Task RunSessionReapStressAsync()
    {
        var copilotService = new Services.CopilotService();
        // Bound the whole harness so a hung transport / session.destroy RPC can never wedge CI: on
        // timeout the ct fires, the awaits (all ct- or WaitAsync(ct)-bounded) surface cancellation,
        // and the harness reports FAIL (exit 1) instead of hanging indefinitely.
        using var cts = new System.Threading.CancellationTokenSource(System.TimeSpan.FromMinutes(10));
        var exitCode = await DebugAgentHarness.RunSessionReapStressAsync(copilotService, cts.Token);
        Environment.ExitCode = exitCode;
    }

#endif
    private const uint AttachParentProcess = 0xFFFFFFFF;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    private static void AttachParentConsole()
    {
        if (!OperatingSystem.IsWindows())
            return;

        if (!AttachConsole(AttachParentProcess))
            return;

        Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
        Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
    }

#if DEBUG || MEMORY_CHECK
    /// <summary>Points Lumi at a throwaway app-data directory so the harness never touches real data.</summary>
    private static void EnsureIsolatedHarnessAppDataDir(string harnessName, bool forceNew = false)
    {
        var existing = Environment.GetEnvironmentVariable("LUMI_APPDATA_DIR");
        if (!forceNew && !string.IsNullOrWhiteSpace(existing))
        {
            Console.WriteLine($"[{harnessName}] Using caller-provided LUMI_APPDATA_DIR: {existing}");
            return;
        }

        var dir = Path.Combine(
            Path.GetTempPath(),
            $"Lumi-{harnessName}-appdata",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("LUMI_APPDATA_DIR", dir);
        Console.WriteLine($"[{harnessName}] Using isolated app-data dir: {dir}");
    }
#endif

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .AfterPlatformServicesSetup(_ =>
            {
                if (OperatingSystem.IsLinux() && X11Clipboard.IsWaylandSession(
                        Environment.GetEnvironmentVariable("XDG_SESSION_TYPE")))
                    X11Clipboard.Install();
            })
            .With(new SkiaOptions { MaxGpuResourceSizeBytes = 128 * 1024 * 1024 })
            .LogToTrace();

        if (OperatingSystem.IsWindows())
            builder = builder.With(WindowsOptions(RuntimeInformation.ProcessArchitecture));

#if DEBUG
        builder = builder.UseMcpDiagnostics();
#endif

        return builder;
    }

    internal static Win32PlatformOptions WindowsOptions(Architecture architecture) => new()
    {
        OverlayPopups = true,
        GraphicsAdapterSelectionCallback = architecture == Architecture.Arm64 ? SelectArm64Adapter : null,
    };

    private static int SelectArm64Adapter(IReadOnlyList<PlatformGraphicsDeviceAdapterDescription> adapters)
    {
        // Keep DXGI order among usable GPUs, with WARP as a last resort.
        var fallback = 0;
        for (var i = 0; i < adapters.Count; i++)
        {
            var name = adapters[i].Description;
            if (string.Equals(name, "Microsoft Basic Render Driver", StringComparison.OrdinalIgnoreCase))
                fallback = i;
            else if (name is null || !name.Contains("Adreno", StringComparison.OrdinalIgnoreCase) || IsSnapdragonX(name))
                return i;
        }

        return fallback;
    }

    // Avalonia skips every Adreno on ARM64. Snapdragon X shipped the driver fix for
    // transparent windows (AvaloniaUI/Avalonia#10405); early X drivers report Adreno 741.
    private static bool IsSnapdragonX(string name) =>
        name.Contains(" X1-", StringComparison.OrdinalIgnoreCase) ||
        name.Contains(" X2-", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(" 741", StringComparison.Ordinal) || name.Contains(" 741 ", StringComparison.Ordinal);
}
