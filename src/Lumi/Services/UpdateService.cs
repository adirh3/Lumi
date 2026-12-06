using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Lumi.Localization;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace Lumi.Services;

/// <summary>
/// Checks for app updates via GitHub Releases using Velopack.
/// Gracefully no-ops when running in dev/debug (not installed via Velopack).
/// </summary>
public sealed class UpdateService
{
    public const string RepoUrl = "https://github.com/adirh3/Lumi";
    public const string ReleasesPageUrl = RepoUrl + "/releases";

    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(4);
    private static readonly HttpClient ReleaseMetadataClient = CreateReleaseMetadataClient();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IUpdateBlockerService _blockerService;
    private readonly IUpdateRestartLauncher _restartLauncher;
    private readonly Func<IReadOnlyList<string>> _updateResourceRootsProvider;
    private readonly Func<bool, IUpdateSource> _sourceFactory;
    private readonly Func<bool> _includePrereleases;
    private readonly IVelopackLocator? _locator;
    private UpdateManager? _manager;
    private UpdateInfo? _pendingUpdate;
    private Timer? _periodicTimer;
    private IReadOnlyList<string> _updateResourceRoots = [];

    /// <summary>Raised on UI thread when update state changes.</summary>
    public event Action<UpdateStatus>? StatusChanged;

    /// <summary>Raised after Velopack starts waiting for Lumi to exit gracefully.</summary>
    public event Action? RestartRequested;

    /// <summary>Current update status.</summary>
    public UpdateStatus CurrentStatus { get; private set; } = UpdateStatus.Idle;

    /// <summary>Version string of the available update, if any.</summary>
    public string? AvailableVersion { get; private set; }

    /// <summary>Download progress 0-100.</summary>
    public int DownloadProgress { get; private set; }

    /// <summary>Markdown release notes for the available update.</summary>
    public string ReleaseNotesMarkdown { get; private set; } = string.Empty;

    /// <summary>Human-friendly release title, typically from GitHub releases.</summary>
    public string ReleaseTitle { get; private set; } = string.Empty;

    /// <summary>Release page URL for the available update or the releases page.</summary>
    public string ReleasePageUrl { get; private set; } = ReleasesPageUrl;

    /// <summary>When the available release was published, if known.</summary>
    public DateTimeOffset? ReleasePublishedAt { get; private set; }

    /// <summary>When the update service last checked for updates.</summary>
    public DateTimeOffset? LastCheckedAt { get; private set; }

    /// <summary>Processes currently preventing Velopack from replacing Lumi's files.</summary>
    public IReadOnlyList<UpdateBlockingProcess> BlockingProcesses { get; private set; } = [];

    /// <summary>Details from the latest blocker-close attempt, if it could not finish.</summary>
    public string BlockerErrorMessage { get; private set; } = string.Empty;

    /// <summary>Details from the latest update operation failure.</summary>
    public string ErrorMessage { get; private set; } = string.Empty;

    /// <summary>Whether the app was installed via Velopack (vs running from IDE).</summary>
    public bool IsInstalled => _manager?.IsInstalled == true;

    public UpdateService(Func<bool>? includePrereleases = null)
        : this(
            new UpdateBlockerService(),
            new VelopackUpdateRestartLauncher(),
            VelopackUpdatePathResolver.GetUpdateResourceRoots,
            includePrereleases: includePrereleases)
    {
    }

    internal UpdateService(
        IUpdateBlockerService blockerService,
        IUpdateRestartLauncher restartLauncher,
        Func<IReadOnlyList<string>> updateResourceRootsProvider,
        Func<bool, IUpdateSource>? sourceFactory = null,
        IVelopackLocator? locator = null,
        Func<bool>? includePrereleases = null)
    {
        _blockerService = blockerService;
        _restartLauncher = restartLauncher;
        _updateResourceRootsProvider = updateResourceRootsProvider;
        _sourceFactory = sourceFactory
            ?? (static includePrereleases => new GithubSource(RepoUrl, null, includePrereleases));
        _locator = locator;
        _includePrereleases = includePrereleases ?? (static () => false);
    }

    public static string ResolveDisplayVersion(Assembly? assembly = null)
    {
        assembly ??= Assembly.GetEntryAssembly();
        var informational = assembly?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plusIndex = informational.IndexOf('+');
            var trimmed = (plusIndex >= 0 ? informational[..plusIndex] : informational).Trim();
            if (!string.IsNullOrWhiteSpace(trimmed))
                return trimmed;
        }

        return assembly?.GetName().Version is { } version
            ? $"{version.Major}.{version.Minor}.{version.Build}"
            : "dev";
    }

    public static bool IsPrereleaseVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return false;

        var trimmed = version.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..];

        var plusIndex = trimmed.IndexOf('+');
        if (plusIndex >= 0)
            trimmed = trimmed[..plusIndex];

        var hyphenIndex = trimmed.IndexOf('-');
        if (hyphenIndex <= 0 || hyphenIndex >= trimmed.Length - 1)
            return false;

        return Version.TryParse(trimmed[..hyphenIndex], out _);
    }

    public void Initialize()
    {
        try
        {
            _manager = CreateUpdateManager(includePrereleases: false);
            CurrentStatus = _manager.IsInstalled ? UpdateStatus.Idle : UpdateStatus.NotInstalled;
            if (_manager.IsInstalled)
            {
                try
                {
                    _updateResourceRoots = _updateResourceRootsProvider();
                }
                catch (Exception ex) when (ex is IOException
                                           or InvalidOperationException
                                           or ArgumentException
                                           or NotSupportedException)
                {
                    Trace.TraceWarning(
                        $"[UpdateService] Could not resolve every Velopack update path: {ex.Message}");
                    _updateResourceRoots = [AppContext.BaseDirectory];
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[UpdateService] Failed to initialize: {ex.Message}");
            CurrentStatus = UpdateStatus.NotInstalled;
        }
    }

    internal async Task DismissPrereleaseOfferAsync()
    {
        if (CurrentStatus is not (UpdateStatus.Checking or UpdateStatus.UpdateAvailable or UpdateStatus.Error))
            return;

        await _gate.WaitAsync();
        try
        {
            if (CurrentStatus is (UpdateStatus.UpdateAvailable or UpdateStatus.Error) && !AllowsDownload)
            {
                ClearPendingUpdate();
                SetStatus(CurrentStatus == UpdateStatus.Error ? UpdateStatus.Error : UpdateStatus.Idle);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private UpdateManager CreateUpdateManager(bool includePrereleases)
        => new(_sourceFactory(includePrereleases), ResolveUpdateOptions(), _locator);

    private bool AllowsDownload => AllowsOffer(IsPrereleaseVersion(AvailableVersion));

    private bool AllowsOffer(bool isPrerelease) => !isPrerelease || _includePrereleases();

    private void ClearPendingUpdate()
    {
        _pendingUpdate = null;
        AvailableVersion = null;
        DownloadProgress = 0;
        ClearBlockingProcesses();
        ClearReleaseMetadata();
    }

    /// <summary>
    /// Windows/Linux x64 retain Velopack's default channels. ARM64 and both macOS builds
    /// explicitly select their architecture-matched feeds. Use the process architecture so
    /// an x64 build running under emulation stays on its original channel.
    /// </summary>
    private static UpdateOptions? ResolveUpdateOptions()
    {
        var channel = ResolveUpdateChannel(
            OperatingSystem.IsWindows() ? OSPlatform.Windows
            : OperatingSystem.IsLinux() ? OSPlatform.Linux
            : OperatingSystem.IsMacOS() ? OSPlatform.OSX : default,
            RuntimeInformation.ProcessArchitecture);
        return channel is null ? null : new UpdateOptions { ExplicitChannel = channel };
    }

    internal static string? ResolveUpdateChannel(OSPlatform platform, Architecture processArchitecture)
    {
        if (platform == OSPlatform.OSX)
            return processArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";

        if (processArchitecture != Architecture.Arm64)
            return null;

        return platform == OSPlatform.Windows ? "win-arm64"
            : platform == OSPlatform.Linux ? "linux-arm64" : null;
    }

    /// <summary>Start periodic background checks. Call once after UI is ready.</summary>
    public void StartPeriodicChecks()
    {
        if (_manager is null || !_manager.IsInstalled) return;

        CheckInBackground();
        _periodicTimer = new Timer(_ => CheckInBackground(), null, CheckInterval, CheckInterval);
    }

    private async void CheckInBackground()
    {
        try { await CheckForUpdateAsync(); }
        catch { /* already handled inside */ }
    }

    public async Task CheckForUpdateAsync()
    {
        if (!await _gate.WaitAsync(0)) return; // skip if already checking/downloading
        try
        {
            // Don't replace a download the user already accepted.
            if (CurrentStatus is UpdateStatus.ReadyToRestart or UpdateStatus.PreparingToRestart
                or UpdateStatus.BlockedByProcesses or UpdateStatus.ClosingBlockingProcesses)
                return;

            await CheckForUpdateLockedAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CheckForUpdateLockedAsync()
    {
        var includePrereleases = _includePrereleases();

#if DEBUG
        if (TryGetDebugSimulation(out var debugSimulation) && (_manager is null || !_manager.IsInstalled))
        {
            if (!AllowsOffer(IsPrereleaseVersion(debugSimulation.Version)))
            {
                ErrorMessage = string.Empty;
                ClearPendingUpdate();
                LastCheckedAt = DateTimeOffset.Now;
                SetStatus(UpdateStatus.UpToDate);
            }
            else
            {
                ApplyDebugSimulation(debugSimulation);
            }
            return;
        }
#endif

        var checkedAt = DateTimeOffset.Now;

        if (_manager is null || !_manager.IsInstalled)
        {
            LastCheckedAt = checkedAt;
            ClearReleaseMetadata();
            SetStatus(UpdateStatus.NotInstalled);
            return;
        }

        try
        {
            ErrorMessage = string.Empty;
            SetStatus(UpdateStatus.Checking);
            var manager = CreateUpdateManager(includePrereleases);
            var update = await manager.CheckForUpdatesAsync();
            LastCheckedAt = checkedAt;

            if (update is null)
            {
                ClearPendingUpdate();
                SetStatus(UpdateStatus.UpToDate);
            }
            else
            {
                var isPrerelease = update.TargetFullRelease.Version.IsPrerelease;
                if (DiscardIneligibleOffer(isPrerelease))
                    return;

                var version = update.TargetFullRelease.Version.ToString();
                var releaseMetadata = await TryGetReleaseMetadataAsync(version);
                if (DiscardIneligibleOffer(isPrerelease))
                    return;

                _manager = manager;
                _pendingUpdate = update;
                AvailableVersion = version;
                DownloadProgress = 0;
                ClearBlockingProcesses();
                ApplyAssetMetadata(update.TargetFullRelease);

                ApplyReleaseMetadata(releaseMetadata);

                SetStatus(UpdateStatus.UpdateAvailable);
            }
        }
        catch (Exception ex)
        {
            LastCheckedAt = checkedAt;
            Trace.TraceWarning($"[UpdateService] Update check failed: {ex.Message}");
            if (!AllowsDownload)
                ClearPendingUpdate();

            ErrorMessage = ex.Message;
            SetStatus(UpdateStatus.Error);
        }
    }

    private bool DiscardIneligibleOffer(bool isPrerelease)
    {
        if (AllowsOffer(isPrerelease))
            return false;

        ClearPendingUpdate();
        SetStatus(UpdateStatus.Idle);
        return true;
    }

    public async Task DownloadUpdateAsync()
    {
#if DEBUG
        if (TryGetDebugSimulation(out _) && (_manager is null || !_manager.IsInstalled))
        {
            if (!await _gate.WaitAsync(0)) return;
            try
            {
                if (!AllowsDownload || CurrentStatus != UpdateStatus.UpdateAvailable)
                    return;

                foreach (var progress in new[] { 8, 24, 47, 73, 91, 100 })
                {
                    DownloadProgress = progress;
                    SetStatus(UpdateStatus.Downloading);
                    await Task.Delay(120);
                }

                SetStatus(UpdateStatus.ReadyToRestart);
            }
            finally
            {
                _gate.Release();
            }
            return;
        }
#endif

        if (_manager is null) return;

        if (!await _gate.WaitAsync(0)) return;
        try
        {
            var update = _pendingUpdate;
            if (update is null || !AllowsDownload || CurrentStatus != UpdateStatus.UpdateAvailable)
                return;

            ErrorMessage = string.Empty;
            SetStatus(UpdateStatus.Downloading);
            ClearBlockingProcesses();
            await _manager.DownloadUpdatesAsync(
                update,
                progress =>
                {
                    DownloadProgress = progress;
                    SetStatus(UpdateStatus.Downloading);
                });
            SetStatus(UpdateStatus.ReadyToRestart);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[UpdateService] Update download failed: {ex.Message}");
            ErrorMessage = ex.Message;
            SetStatus(UpdateStatus.Error);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ApplyUpdateAndRestartAsync()
    {
#if DEBUG
        if (TryGetDebugSimulation(out _) && (_manager is null || !_manager.IsInstalled))
        {
            if (!await _gate.WaitAsync(0))
                return;

            try
            {
                SetStatus(UpdateStatus.PreparingToRestart);
                if (TryGetDebugUpdateBlockers(out var simulatedBlockers))
                {
                    SetBlockingProcesses(simulatedBlockers);
                    SetStatus(UpdateStatus.BlockedByProcesses);
                    return;
                }

                CompleteDebugUpdate();
            }
            finally
            {
                _gate.Release();
            }
            return;
        }
#endif

        var update = _pendingUpdate;
        if (_manager is null || update is null)
            return;

        if (!await _gate.WaitAsync(0))
            return;

        try
        {
            ErrorMessage = string.Empty;
            BlockerErrorMessage = string.Empty;
            SetStatus(UpdateStatus.PreparingToRestart);

            var blockers = await _blockerService.FindBlockingProcessesAsync(_updateResourceRoots);
            if (blockers.Count > 0)
            {
                SetBlockingProcesses(blockers);
                SetStatus(UpdateStatus.BlockedByProcesses);
                return;
            }

            LaunchUpdateAndRequestShutdown(update);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[UpdateService] Failed to apply update: {ex.Message}");
            ErrorMessage = ex.Message;
            SetStatus(UpdateStatus.ReadyToRestart);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task CloseBlockingProcessesAndRestartAsync()
    {
#if DEBUG
        if (TryGetDebugSimulation(out _) && (_manager is null || !_manager.IsInstalled))
        {
            if (!await _gate.WaitAsync(0))
                return;

            try
            {
                SetStatus(UpdateStatus.ClosingBlockingProcesses);
                await Task.Delay(180);
                CompleteDebugUpdate();
            }
            finally
            {
                _gate.Release();
            }
            return;
        }
#endif

        var update = _pendingUpdate;
        if (_manager is null || update is null || BlockingProcesses.Count == 0)
            return;

        if (!await _gate.WaitAsync(0))
            return;

        try
        {
            BlockerErrorMessage = string.Empty;
            SetStatus(UpdateStatus.ClosingBlockingProcesses);

            var closeResult = await _blockerService.CloseBlockingProcessesAsync(BlockingProcesses);
            var remainingBlockers = await _blockerService.FindBlockingProcessesAsync(_updateResourceRoots);
            SetBlockingProcesses(remainingBlockers);

            if (remainingBlockers.Count > 0)
            {
                if (closeResult.FailedProcessIds.Count > 0
                    || remainingBlockers.All(static process => !process.CanClose))
                {
                    BlockerErrorMessage = Loc.Update_BlockersCouldNotClose;
                }

                SetStatus(UpdateStatus.BlockedByProcesses);
                return;
            }

            LaunchUpdateAndRequestShutdown(update);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[UpdateService] Failed while closing update blockers: {ex.Message}");
            BlockerErrorMessage = ex.Message;
            SetStatus(UpdateStatus.BlockedByProcesses);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void CancelBlockedRestart()
    {
        if (CurrentStatus != UpdateStatus.BlockedByProcesses)
            return;

        ClearBlockingProcesses();
        SetStatus(UpdateStatus.ReadyToRestart);
    }

    public void Dispose()
    {
        _periodicTimer?.Dispose();
    }

    private void SetStatus(UpdateStatus status)
    {
        CurrentStatus = status;
        StatusChanged?.Invoke(status);
    }

    private void LaunchUpdateAndRequestShutdown(UpdateInfo update)
    {
        if (_manager is null)
            throw new InvalidOperationException(Loc.Update_ManagerNotInitialized);
        if (RestartRequested is null)
            throw new InvalidOperationException(Loc.Update_ShutdownUnavailable);

        _restartLauncher.Launch(_manager, update.TargetFullRelease);
        RestartRequested.Invoke();
    }

    private void SetBlockingProcesses(IReadOnlyList<UpdateBlockingProcess> processes)
    {
        BlockingProcesses = processes;
    }

    private void ClearBlockingProcesses()
    {
        BlockingProcesses = [];
        BlockerErrorMessage = string.Empty;
    }

    private static HttpClient CreateReleaseMetadataClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8)
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Lumi", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private void ApplyAssetMetadata(VelopackAsset asset)
    {
        ReleaseNotesMarkdown = asset.NotesMarkdown?.Trim() ?? string.Empty;
        ReleaseTitle = string.IsNullOrWhiteSpace(AvailableVersion)
            ? string.Empty
            : $"Lumi v{AvailableVersion}";
        ReleasePageUrl = string.IsNullOrWhiteSpace(AvailableVersion)
            ? ReleasesPageUrl
            : BuildReleasePageUrl(AvailableVersion);
        ReleasePublishedAt = null;
    }

    private void ApplyReleaseMetadata(GitHubReleaseMetadata? metadata)
    {
        if (metadata is null)
            return;

        if (!string.IsNullOrWhiteSpace(metadata.Name))
            ReleaseTitle = metadata.Name.Trim();

        if (string.IsNullOrWhiteSpace(ReleaseNotesMarkdown) && !string.IsNullOrWhiteSpace(metadata.Body))
            ReleaseNotesMarkdown = metadata.Body.Trim();

        if (!string.IsNullOrWhiteSpace(metadata.HtmlUrl))
            ReleasePageUrl = metadata.HtmlUrl.Trim();

        ReleasePublishedAt = metadata.PublishedAt;
    }

    private void ClearReleaseMetadata()
    {
        ReleaseNotesMarkdown = string.Empty;
        ReleaseTitle = string.Empty;
        ReleasePageUrl = ReleasesPageUrl;
        ReleasePublishedAt = null;
    }

    private static string BuildReleasePageUrl(string version)
        => $"{ReleasesPageUrl}/tag/v{version}";

    private static async Task<GitHubReleaseMetadata?> TryGetReleaseMetadataAsync(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;

        try
        {
            using var response = await ReleaseMetadataClient.GetAsync(
                $"https://api.github.com/repos/adirh3/Lumi/releases/tags/v{version}");

            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;

            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var document = await JsonDocument.ParseAsync(stream);

            var root = document.RootElement;
            var name = root.TryGetProperty("name", out var nameElement)
                ? nameElement.GetString()
                : null;
            var body = root.TryGetProperty("body", out var bodyElement)
                ? bodyElement.GetString()
                : null;
            var htmlUrl = root.TryGetProperty("html_url", out var htmlUrlElement)
                ? htmlUrlElement.GetString()
                : null;
            DateTimeOffset? publishedAt = root.TryGetProperty("published_at", out var publishedAtElement)
                && publishedAtElement.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(publishedAtElement.GetString(), out var parsedPublishedAt)
                    ? parsedPublishedAt
                    : null;

            return new GitHubReleaseMetadata(name, body, htmlUrl, publishedAt);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[UpdateService] Failed to load GitHub release metadata: {ex.Message}");
            return null;
        }
    }

#if DEBUG
    private void CompleteDebugUpdate()
    {
        ErrorMessage = string.Empty;
        ClearPendingUpdate();
        SetStatus(UpdateStatus.UpToDate);
    }

    private void ApplyDebugSimulation(DebugUpdateSimulation simulation)
    {
        _pendingUpdate = null;
        AvailableVersion = simulation.Version;
        DownloadProgress = 0;
        ErrorMessage = string.Empty;
        ClearBlockingProcesses();
        LastCheckedAt = DateTimeOffset.Now;
        ReleaseNotesMarkdown = simulation.NotesMarkdown;
        ReleaseTitle = $"Lumi v{simulation.Version}";
        ReleasePageUrl = BuildReleasePageUrl(simulation.Version);
        ReleasePublishedAt = simulation.PublishedAt;
        SetStatus(UpdateStatus.UpdateAvailable);
    }

    private static bool TryGetDebugSimulation(out DebugUpdateSimulation simulation)
    {
        var version = Environment.GetEnvironmentVariable("LUMI_DEBUG_UPDATE_VERSION");
        if (string.IsNullOrWhiteSpace(version))
        {
            simulation = default;
            return false;
        }

        var notes = Environment.GetEnvironmentVariable("LUMI_DEBUG_UPDATE_NOTES");
        if (string.IsNullOrWhiteSpace(notes))
        {
            notes = "## What's new\n\n"
                + "- A clearer update callout across the app.\n"
                + "- Better guidance inside Settings > About.\n"
                + "- Rich release notes and a direct link to the GitHub release.";
        }

        var publishedAt = DateTimeOffset.TryParse(
            Environment.GetEnvironmentVariable("LUMI_DEBUG_UPDATE_PUBLISHED_AT"),
            out var parsedPublishedAt)
            ? parsedPublishedAt
            : DateTimeOffset.Now.AddDays(-2);

        simulation = new DebugUpdateSimulation(version.Trim(), notes.Trim(), publishedAt);
        return true;
    }

    private static bool TryGetDebugUpdateBlockers(out IReadOnlyList<UpdateBlockingProcess> blockers)
    {
        var rawBlockers = Environment.GetEnvironmentVariable("LUMI_DEBUG_UPDATE_BLOCKERS");
        if (string.IsNullOrWhiteSpace(rawBlockers))
        {
            blockers = [];
            return false;
        }

        var names = string.Equals(rawBlockers.Trim(), "1", StringComparison.Ordinal)
            ? ["PowerShell", "GitHub Copilot CLI"]
            : rawBlockers.Split(
                [';', '\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        blockers = names
            .Select((name, index) => new UpdateBlockingProcess(
                41000 + index,
                null,
                name,
                null,
                canClose: true,
                isSimulated: true))
            .ToArray();
        return blockers.Count > 0;
    }
#endif

    private sealed record GitHubReleaseMetadata(
        string? Name,
        string? Body,
        string? HtmlUrl,
        DateTimeOffset? PublishedAt);

#if DEBUG
    private readonly record struct DebugUpdateSimulation(
        string Version,
        string NotesMarkdown,
        DateTimeOffset? PublishedAt);
#endif
}

public enum UpdateStatus
{
    Idle,
    NotInstalled,
    Checking,
    UpToDate,
    UpdateAvailable,
    Downloading,
    ReadyToRestart,
    PreparingToRestart,
    BlockedByProcesses,
    ClosingBlockingProcesses,
    Error
}

internal interface IUpdateRestartLauncher
{
    void Launch(UpdateManager manager, VelopackAsset release);
}

internal sealed class VelopackUpdateRestartLauncher : IUpdateRestartLauncher
{
    public void Launch(UpdateManager manager, VelopackAsset release)
        => manager.WaitExitThenApplyUpdates(release);
}
