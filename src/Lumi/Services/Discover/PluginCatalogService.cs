using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Lumi.Localization;

namespace Lumi.Services.Discover;

/// <summary>A plugin source registered with the Copilot runtime.</summary>
public sealed record PluginMarketplace(
    string Name,
    string Source,
    GitHubRepoRef? Repository,
    bool IsDefault,
    bool IsManaged);

/// <summary>A plugin a marketplace offers, with what its catalog says about it.</summary>
public sealed record PluginListing(
    string Name,
    string Marketplace,
    string? Description,
    string? Version,
    string? Author,
    string? AuthorUrl,
    string? Homepage,
    string? Repository,
    string? License,
    IReadOnlyList<string> Keywords,
    GitHubRepoRef? SourceFolder)
{
    /// <summary>The runtime's install spec.</summary>
    public string Spec => $"{Name}@{Marketplace}";
}

/// <summary>An installed plugin as the runtime reports it.</summary>
/// <param name="IsAvailable">
/// Whether the folder Copilot reports for the plugin's content exists (<see cref="PluginInstallLocator.Root"/>,
/// the lookup session setup uses), so chats can get it once it is on. Copilot keeps listing a plugin
/// from a local folder, and turns it on, after that folder is gone. Separate from <paramref name="Enabled"/>.
/// </param>
/// <param name="IsFolderBacked">
/// Copilot runs the plugin from a folder added as a marketplace (it reports that folder as
/// <c>installedFrom</c>). Such a plugin is never copied or uninstalled: on or off is all that changes.
/// </param>
public sealed record PluginInstallation(
    string Name,
    string Marketplace,
    string? Version,
    bool Enabled,
    string? DirectSourceId,
    bool IsManaged,
    bool IsAvailable = true,
    bool IsFolderBacked = false)
{
    public string Spec => string.IsNullOrEmpty(Marketplace) ? Name : $"{Name}@{Marketplace}";
    internal string? Description { get; init; }
}

public sealed record PluginInstallOutcome(PluginInstallation? Plugin, string? PostInstallMessage, string? Warning);

/// <param name="Plugin">Copilot's record of the plugin after the update, or null when it no longer lists it.</param>
public sealed record PluginUpdateOutcome(string? PreviousVersion, string? NewVersion, PluginInstallation? Plugin);

public sealed record MarketplaceRemoveOutcome(bool Removed, IReadOnlyList<string> DependentPlugins);

/// <summary>Adding a marketplace was stopped: by whoever added it, or because its download stalled.</summary>
/// <param name="completion">The add, when the runtime goes on with it (see <see cref="Completion"/>).</param>
public sealed class MarketplaceAddStoppedException(string message, bool stalled, Task<string>? completion, CancellationToken cancellationToken)
    : OperationCanceledException(message, cancellationToken)
{
    /// <summary>The download made no progress for <see cref="PluginCatalogService.StallTimeout"/>.</summary>
    public bool Stalled { get; } = stalled;

    /// <summary>No download was stopped (none was found, or the add was at a ref), so the runtime may still add the marketplace.</summary>
    public bool StillRunning => Completion is not null;

    /// <summary>
    /// While <see cref="StillRunning"/>, the add the runtime goes on with: the marketplace's name once it
    /// is added, or the error it fails with.
    /// </summary>
    public Task<string>? Completion { get; } = completion;
}

/// <summary>
/// Plugins through the GitHub Copilot runtime: its marketplaces, installs, updates and removals.
/// Lumi shares the runtime's home with Copilot CLI, so a plugin added in either appears in both.
/// </summary>
/// <remarks>
/// The runtime's browse call names each plugin but says little else, so a marketplace hosted on
/// GitHub also has its <c>marketplace.json</c> read for authors, versions and where each plugin
/// lives. This optional metadata may be unavailable for private Git sources authenticated as
/// another identity; it must not prevent an explicit runtime update.
/// </remarks>
public sealed class PluginCatalogService
{
    private readonly Func<CopilotClient?> _client;
    private readonly Action _pluginsChanged;
    private readonly GitHubRepoReader _reader;
    private readonly PluginInspector _inspector;
    private readonly MarketplaceDownloads? _downloads;
    private readonly ConcurrentDictionary<string, Task<IReadOnlyList<MarketplaceListing>>> _manifests = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedRefreshes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<PluginContents>> _contents = new(StringComparer.OrdinalIgnoreCase);

    public PluginCatalogService(CopilotService copilotService, GitHubRepoReader? reader = null)
        : this(
            () => copilotService.IsConnected ? copilotService.Client : null,
            copilotService.NotifyPluginsChanged,
            reader,
            new MarketplaceDownloads(CopilotService.RuntimeCacheDirectory, () => copilotService.RuntimeProcessId))
    {
    }

    /// <param name="downloads">The runtime's marketplace downloads; without them, an add can't be measured or stopped.</param>
    internal PluginCatalogService(
        Func<CopilotClient?> client,
        Action pluginsChanged,
        GitHubRepoReader? reader = null,
        MarketplaceDownloads? downloads = null)
    {
        _client = client;
        _pluginsChanged = pluginsChanged;
        _reader = reader ?? new GitHubRepoReader();
        _inspector = new PluginInspector(_reader);
        _downloads = downloads;
    }

    /// <summary>How often an add checks the download's progress.</summary>
    internal TimeSpan ProgressInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a download may make no progress before Lumi stops it.</summary>
    internal TimeSpan StallTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How long the runtime gets to report a stopped download and remove its staging folder.</summary>
    internal TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(60);

    // Keep the runtime's shared inventory (chat sessions have an isolated config directory),
    // but resolve repository overlays and enablement guards in the owning chat's checkout.
    internal string? WorkingDirectory { get; init; }
    internal Action<IReadOnlyList<MarketplaceRefreshEntry>>? MarketplacesRefreshed { get; init; }

    /// <summary>False until the Copilot runtime is connected.</summary>
    public bool IsAvailable => _client() is not null;

    public async Task<IReadOnlyList<PluginMarketplace>> ListMarketplacesAsync(CancellationToken cancellationToken)
    {
        var markets = Client.Rpc.Plugins.Marketplaces;
        var result = await (WorkingDirectory is null ? markets.ListAsync(cancellationToken)
            : markets.ListAsync(new() { WorkingDirectory = WorkingDirectory }, cancellationToken)).ConfigureAwait(false);
        return (result?.Marketplaces ?? [])
            .Where(static marketplace => marketplace.Available != false)
            .Select(static marketplace => new PluginMarketplace(
                marketplace.Name,
                marketplace.Source ?? "",
                GitHubRepoRef.TryParse(marketplace.Source),
                marketplace.IsDefault == true,
                marketplace.Managed == true))
            .ToArray();
    }

    /// <summary>Every plugin a marketplace offers.</summary>
    public Task<IReadOnlyList<PluginListing>> BrowseAsync(PluginMarketplace marketplace, CancellationToken cancellationToken)
        => BrowseAsync(marketplace, includeMetadata: true, cancellationToken);

    internal async Task<IReadOnlyList<PluginListing>> BrowseAsync(
        PluginMarketplace marketplace, bool includeMetadata, CancellationToken cancellationToken)
    {
        var browse = Client.Rpc.Plugins.Marketplaces.BrowseAsync(marketplace.Name, cancellationToken);
        var catalog = includeMetadata && marketplace.Repository is { } repository
            ? ReadMarketplaceManifestAsync(repository, cancellationToken)
            : Task.FromResult<IReadOnlyList<MarketplaceListing>>([]);

        var result = await browse.ConfigureAwait(false);
        IReadOnlyList<MarketplaceListing> listings;
        try
        {
            listings = await catalog.ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Metadata access uses the Copilot identity, not necessarily the Git identity.
            // Neither failure nor missing metadata means the installed plugin is current.
            System.Diagnostics.Debug.WriteLine($"[Plugins] Catalog metadata unavailable: {ex.GetType().Name}");
            listings = [];
        }

        var details = listings
            .GroupBy(static listing => listing.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);

        return (result?.Plugins ?? [])
            .Where(static plugin => !string.IsNullOrWhiteSpace(plugin.Name))
            .Select(plugin =>
            {
                details.TryGetValue(plugin.Name, out var detail);
                return new PluginListing(
                    plugin.Name,
                    marketplace.Name,
                    plugin.Description ?? detail?.Description,
                    _failedRefreshes.Contains(marketplace.Name) ? null : detail?.Version,
                    detail?.Author,
                    detail?.AuthorUrl,
                    detail?.Homepage,
                    detail?.Repository,
                    detail?.License,
                    detail?.Keywords ?? [],
                    detail?.Source?.Resolve(marketplace.Repository));
            })
            .ToArray();
    }

    public async Task<IReadOnlyList<PluginInstallation>> ListInstalledAsync(CancellationToken cancellationToken)
    {
        var result = await PluginInstallLocator.ListAsync(Client, WorkingDirectory, cancellationToken).ConfigureAwait(false);
        return (result?.Plugins ?? [])
            .Where(static plugin => plugin.Installed != false && !string.IsNullOrWhiteSpace(plugin.Name))
            .Select(static plugin => new PluginInstallation(
                plugin.Name,
                plugin.Marketplace ?? "",
                plugin.Version,
                plugin.Enabled,
                plugin.DirectSourceId,
                plugin.Managed == true,
                PluginInstallLocator.Root(plugin) is not null,
                !string.IsNullOrEmpty(plugin.InstalledFrom)) { Description = plugin.Description })
            .ToArray();
    }

    public async Task<PluginInstallOutcome> InstallAsync(PluginListing listing, CancellationToken cancellationToken)
    {
        var result = await Client.Rpc.Plugins.InstallAsync(listing.Spec, WorkingDirectory, cancellationToken).ConfigureAwait(false);
        _pluginsChanged();

        var installed = await FindInstalledAsync(listing.Name, listing.Marketplace, cancellationToken).ConfigureAwait(false);
        return new PluginInstallOutcome(installed, result?.PostInstallMessage, result?.DeprecationWarning);
    }

    /// <summary>Uninstalls a plugin and returns the runtime's record of it afterwards, or null once it's gone.</summary>
    public async Task<PluginInstallation?> UninstallAsync(PluginInstallation plugin, CancellationToken cancellationToken)
    {
        await Client.Rpc.Plugins.UninstallAsync(plugin.Spec, plugin.DirectSourceId, cancellationToken).ConfigureAwait(false);
        _pluginsChanged();
        return await FindInstalledAsync(plugin, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PluginUpdateOutcome> UpdateAsync(PluginInstallation plugin, CancellationToken cancellationToken)
    {
        var result = await Client.Rpc.Plugins.UpdateAsync(plugin.Spec, cancellationToken).ConfigureAwait(false);
        _pluginsChanged();
        var updated = await FindInstalledAsync(plugin, cancellationToken).ConfigureAwait(false);
        return new PluginUpdateOutcome(result?.PreviousVersion, result?.NewVersion, updated);
    }

    /// <summary>
    /// Turns on a plugin the runtime lists as off (as it lists the plugins of a folder added as a
    /// marketplace) and returns the runtime's record of it afterwards. The runtime ignores a plugin it
    /// doesn't know, so only that record says whether the plugin is on.
    /// </summary>
    public async Task<PluginInstallation?> EnableAsync(PluginInstallation plugin, CancellationToken cancellationToken)
    {
        await Client.Rpc.Plugins.EnableAsync([plugin.DirectSourceId ?? plugin.Spec], WorkingDirectory, cancellationToken).ConfigureAwait(false);
        _pluginsChanged();
        return await FindInstalledAsync(plugin, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Turns off a plugin Copilot runs from a folder added as a marketplace, which is all removing it would
    /// do, and returns the runtime's record of it afterwards.
    /// </summary>
    public async Task<PluginInstallation?> DisableAsync(PluginInstallation plugin, CancellationToken cancellationToken)
    {
        await Client.Rpc.Plugins.DisableAsync([plugin.DirectSourceId ?? plugin.Spec], WorkingDirectory, cancellationToken).ConfigureAwait(false);
        _pluginsChanged();
        return await FindInstalledAsync(plugin, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PluginInstallation?> FindInstalledAsync(PluginInstallation plugin, CancellationToken ct)
        => plugin.DirectSourceId is { } id
            ? (await ListInstalledAsync(ct).ConfigureAwait(false)).FirstOrDefault(p => p.DirectSourceId == id)
            : await FindInstalledAsync(plugin.Name, plugin.Marketplace, ct).ConfigureAwait(false);

    /// <summary>
    /// The runtime's current record of one plugin, or null when it no longer lists it. Its
    /// <see cref="PluginInstallation.IsAvailable"/> comes from the folder lookup session setup uses, so
    /// asking again tells whether a plugin from a local folder was moved away or back.
    /// </summary>
    public async Task<PluginInstallation?> FindInstalledAsync(string name, string marketplace, CancellationToken cancellationToken)
        => (await ListInstalledAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(installed => installed.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                                         && installed.Marketplace.Equals(marketplace, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Registers a marketplace (<c>owner/repo</c>, a Git URL or a local folder). The runtime first
    /// downloads a Git marketplace's whole repository, which takes long for a large one, so
    /// <paramref name="progress"/> reports what has reached disk every <see cref="ProgressInterval"/>.
    /// The runtime ignores cancellation: cancelling, or a download that makes no progress for
    /// <see cref="StallTimeout"/>, stops the download itself, after which the runtime fails the add and
    /// removes its clone. An add at a ref is only stopped waiting for (see <see cref="MarketplaceDownloads.Stop"/>),
    /// and so is one whose download can't be found; the exception then carries the add as it goes on.
    /// </summary>
    /// <exception cref="MarketplaceAddStoppedException">The add was cancelled or its download stalled.</exception>
    public async Task<string> AddMarketplaceAsync(
        string source,
        CancellationToken cancellationToken,
        IProgress<MarketplaceDownloadProgress?>? progress = null)
    {
        source = source.Trim();
        var before = _downloads?.Snapshot() ?? new HashSet<string>();
        var add = AddedNameAsync(Client.Rpc.Plugins.Marketplaces.AddAsync(source, WorkingDirectory, CancellationToken.None), source);
        MarketplaceDownloadProgress? last = null;
        var sinceChange = Stopwatch.StartNew();
        var stalled = false;
        try
        {
            while (!add.IsCompleted)
            {
                await Task.WhenAny(add, Task.Delay(ProgressInterval, cancellationToken)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (add.IsCompleted)
                    break;

                var current = _downloads?.Measure(before, source);
                if (current != last)
                {
                    last = current;
                    sinceChange.Restart();
                }
                else if (current is { Phase: MarketplaceDownloadPhase.Downloading } && sinceChange.Elapsed >= StallTimeout)
                {
                    // Only a download Lumi can see is judged: writing out the files is local work, and
                    // a clone Lumi can't find may still be making progress.
                    stalled = true;
                    break;
                }

                progress?.Report(current);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        if ((stalled || cancellationToken.IsCancellationRequested) && !add.IsCompleted)
        {
            var stillRunning = await StopAsync(add, before, source).ConfigureAwait(false);
            if (!add.IsCompletedSuccessfully)
            {
                var message = stillRunning ? string.Format(CultureInfo.CurrentCulture, Loc.Discover_AddStillRunning, source)
                    : stalled ? string.Format(CultureInfo.CurrentCulture, Loc.Discover_AddStalled, source, (int)Math.Ceiling(StallTimeout.TotalMinutes))
                    : string.Format(CultureInfo.CurrentCulture, Loc.Discover_AddStopped, source);
                throw new MarketplaceAddStoppedException(message, stalled, stillRunning ? add : null, stalled ? CancellationToken.None : cancellationToken);
            }
        }

        return await add.ConfigureAwait(false);
    }

    /// <summary>The marketplace's name once the runtime has added it: as its answer names it, else the source.</summary>
    private async Task<string> AddedNameAsync(Task<Microsoft.Copilot.Rpc.MarketplaceAddResult> add, string source)
    {
        var name = (await add.ConfigureAwait(false))?.Name ?? source;
        // A folder source can register plugins even if its caller already stopped waiting.
        _pluginsChanged();
        return name;
    }

    /// <summary>
    /// Stops an add's download and gives the runtime time to report the failure and remove its staging
    /// folder. True when no download was stopped and the runtime is still adding.
    /// </summary>
    private async Task<bool> StopAsync(Task<string> add, IReadOnlySet<string> before, string source)
    {
        // A clone may not have started yet: look for it a few more times.
        var stopped = false;
        for (var attempt = 0; attempt < 5 && !add.IsCompleted && !stopped; attempt++)
        {
            stopped = _downloads?.Stop(before, source) == true;
            if (!stopped)
                await Task.WhenAny(add, Task.Delay(ProgressInterval)).ConfigureAwait(false);
        }

        if (stopped)
            await Task.WhenAny(add, Task.Delay(StopTimeout)).ConfigureAwait(false);

        // Once Lumi gives up on the add, nothing may await it (a caller may ignore the exception's
        // Completion): observe its failure whenever it comes.
        _ = add.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return !add.IsCompleted;
    }

    /// <summary>
    /// Removes the clones of adds interrupted when Lumi or the runtime closed, which the runtime never
    /// removes. Anything git still writes, or written in the last ten minutes, stays, and so do locks.
    /// An isolated Lumi profile on the user's own runtime (a Release test run) leaves that cache alone.
    /// </summary>
    public Task RemoveAbandonedDownloadsAsync()
        => _downloads is { } downloads && !(DataStore.UsesIsolatedProfile && CopilotService.IsolatedRuntimeHome is null)
            ? Task.Run(() => downloads.RemoveAbandoned(TimeSpan.FromMinutes(10)))
            : Task.CompletedTask;

    public async Task<MarketplaceRemoveOutcome> RemoveMarketplaceAsync(string name, CancellationToken cancellationToken)
    {
        var result = await Client.Rpc.Plugins.Marketplaces.RemoveAsync(name, false, cancellationToken).ConfigureAwait(false);
        if (result?.Removed == true)
            _pluginsChanged();
        return new MarketplaceRemoveOutcome(result?.Removed == true, result?.DependentPlugins?.ToArray() ?? []);
    }

    /// <summary>Fetches every marketplace again and forgets cached catalogs and previews.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await RefreshMarketplacesAsync(null, cancellationToken).ConfigureAwait(false);
        if (RefreshError is { } error)
            throw new InvalidOperationException(error);
    }

    internal string? RefreshError => _failedRefreshes.Count == 0 ? null
        : Loc.Get(nameof(Loc.Discover_RefreshFailed), string.Join(", ", _failedRefreshes));

    internal async Task<IReadOnlyList<MarketplaceRefreshEntry>> RefreshMarketplacesAsync(
        string? name, CancellationToken cancellationToken)
    {
        var result = await Client.Rpc.Plugins.Marketplaces.RefreshAsync(new() { Name = name }, cancellationToken).ConfigureAwait(false);
        var entries = result?.Results?.ToArray() ?? [];
        if (name is null)
            _failedRefreshes.Clear();
        ApplyRefresh(entries);
        MarketplacesRefreshed?.Invoke(entries);
        return entries;
    }

    internal void ApplyRefresh(IReadOnlyList<MarketplaceRefreshEntry> entries)
    {
        _manifests.Clear();
        _contents.Clear();
        foreach (var entry in entries)
        {
            if (entry.Success)
                _failedRefreshes.Remove(entry.Name);
            else
                _failedRefreshes.Add(entry.Name);
        }
    }

    /// <summary>What a plugin adds, read from its repository before it is installed.</summary>
    public Task<PluginContents> InspectAsync(PluginListing listing, CancellationToken cancellationToken)
    {
        if (listing.SourceFolder is not { } folder)
            return Task.FromResult(PluginContents.Empty);

        var key = $"{folder.FullName}#{folder.Ref}:{folder.Path}";
        var task = _contents.GetOrAdd(key, _ => _inspector.InspectAsync(folder, CancellationToken.None));
        if (task.IsFaulted || task.IsCanceled)
        {
            _contents.TryRemove(key, out _);
            task = _contents.GetOrAdd(key, _ => _inspector.InspectAsync(folder, CancellationToken.None));
        }

        return task.WaitAsync(cancellationToken);
    }

    private Task<IReadOnlyList<MarketplaceListing>> ReadMarketplaceManifestAsync(GitHubRepoRef repository, CancellationToken cancellationToken)
    {
        var task = _manifests.GetOrAdd(repository.FullName + "#" + repository.Ref, _ => LoadManifestAsync(repository));
        if (task.IsFaulted || task.IsCanceled)
        {
            _manifests.TryRemove(repository.FullName + "#" + repository.Ref, out _);
            task = _manifests.GetOrAdd(repository.FullName + "#" + repository.Ref, _ => LoadManifestAsync(repository));
        }

        return task.WaitAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<MarketplaceListing>> LoadManifestAsync(GitHubRepoRef repository)
    {
        foreach (var location in MarketplaceManifest.Locations)
        {
            if (await _reader.TryGetTextAsync(repository, location, CancellationToken.None).ConfigureAwait(false) is { } json)
                return MarketplaceManifest.Parse(json);
        }

        return [];
    }

    private CopilotClient Client
        => _client() ?? throw new InvalidOperationException(Loc.Discover_CopilotNotConnected);
}

/// <summary>
/// Where a plugin's content is: the folder Copilot reports for it (<c>rootPath</c>), which is where it
/// installed the plugin or, for a plugin of a folder added as a marketplace, the plugin's folder there.
/// Session setup loads plugins from these folders, and Discover uses the same lookup to say whether
/// chats can get a plugin.
/// </summary>
public static class PluginInstallLocator
{
    internal static Task<PluginListResult> ListAsync(CopilotClient client, string? workingDirectory, CancellationToken ct)
        => workingDirectory is null
            ? client.Rpc.Plugins.ListAsync(ct)
            : client.Rpc.Plugins.ListWithOptionsAsync(new() { WorkingDirectory = workingDirectory }, ct);

    /// <summary>The plugin's folder, or null when Copilot reports none or the folder is gone.</summary>
    public static string? Root(Microsoft.Copilot.Rpc.InstalledPluginInfo plugin)
        => Directory.Exists(plugin.RootPath) ? plugin.RootPath : null;
}
