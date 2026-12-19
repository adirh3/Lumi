using Microsoft.Copilot;

namespace Lumi.Services.Discover;

internal static class PluginTool
{
    private const int PageSize = 10;

    internal static async Task<string> RunAsync(PluginCatalogService catalog, string action,
        string? identifier = null, string? query = null, int offset = 0, bool? installedFilter = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = action?.Trim().ToLowerInvariant();
        if (operation == "list_marketplaces")
            operation = "marketplaces";
        identifier = string.IsNullOrWhiteSpace(identifier) ? null : identifier.Trim();
        query = query?.Trim() ?? "";
        if (offset < 0)
            return "Offset cannot be negative.";
        if (operation is not ("list" or "marketplaces" or "add_marketplace" or "remove_marketplace" or "refresh_marketplaces"
            or "search" or "inspect" or "install" or "enable" or "disable" or "update" or "uninstall"))
            return "Unknown plugin action. Use list, marketplaces, add_marketplace, remove_marketplace, refresh_marketplaces, search, inspect, install, enable, disable, update or uninstall.";
        if (installedFilter.HasValue && operation != "search")
            return "The installed filter is only for search.";
        if (!catalog.IsAvailable)
            return "Plugin management is unavailable until Copilot connects.";

        try
        {
            if (operation is "list" or "marketplaces" && !string.IsNullOrEmpty(identifier))
                return "Use query to filter this list, not identifier.";
            if (operation == "list")
            {
                var plugins = await catalog.ListInstalledAsync(cancellationToken);
                if (plugins.Count == 0)
                    return "No plugins installed.";
                return Page(plugins.Where(p => Matches(p, query)).Select(Describe), offset);
            }
            if (operation == "marketplaces")
            {
                var markets = await catalog.ListMarketplacesAsync(cancellationToken);
                if (markets.Count == 0)
                    return "No marketplaces configured. Use add_marketplace with the requested source as identifier.";
                return Page(markets.Select(DescribeMarketplace)
                    .Where(row => row.Contains(query, StringComparison.OrdinalIgnoreCase)), offset);
            }
            if (operation == "search")
                return await SearchAsync(catalog, identifier, query, offset, installedFilter, cancellationToken);
            if (operation == "refresh_marketplaces")
            {
                if (query.Length > 0)
                    return "Use identifier for a marketplace name, or omit it to refresh all marketplaces.";
                return await RefreshAsync(catalog, identifier, offset, cancellationToken);
            }
            if (identifier is null || query.Length > 0 || offset != 0)
                return "Use one source or exact plugin identifier, without query or offset.";
            if (operation == "add_marketplace")
                return await AddMarketplaceAsync(catalog, identifier, cancellationToken);
            if (operation == "remove_marketplace")
                return await RemoveMarketplaceAsync(catalog, identifier, cancellationToken);

            var installed = await catalog.ListInstalledAsync(cancellationToken);
            var matches = installed.Where(p => Same(p.Spec, identifier) || Same(p.Name, identifier) || p.DirectSourceId == identifier).ToArray();
            if (matches.Length > 1)
                return "Ambiguous plugin. Use name@marketplace or the direct identifier from list.";
            var plugin = matches.SingleOrDefault();
            if (operation == "install" && plugin is not null)
                return $"Already installed: {Describe(plugin)}" + (plugin.Enabled ? "" : ". Use enable to turn it on.");

            if (operation is "install" or "inspect")
                return await FromMarketplaceAsync(catalog, identifier, plugin, install: operation == "install", cancellationToken);

            if (plugin is null)
                return "No installed plugin matches. Use list to find its identifier.";
            if (plugin.IsManaged)
                return "This plugin is managed by policy and cannot be changed.";
            if (plugin.IsFolderBacked && operation is "update" or "uninstall")
                return "This plugin runs from its source folder. Use enable or disable instead.";
            if (operation == "uninstall")
            {
                var remaining = await catalog.UninstallAsync(plugin, cancellationToken);
                return remaining is null ? $"Uninstalled: {plugin.Spec}" : $"Still installed: {Describe(remaining)}";
            }
            if (operation == "update")
            {
                if (plugin.DirectSourceId is not null && installed.Count(p => Same(p.Name, plugin.Name)) > 1)
                    return "Copilot cannot update this direct installation by name unambiguously. No change made.";
                var result = await catalog.UpdateAsync(plugin, cancellationToken);
                return result.Plugin is null ? "Update not confirmed: Copilot no longer lists this plugin."
                    : $"Before: {plugin.Version ?? "version unknown"}. After: {Describe(result.Plugin)}";
            }

            var enable = operation == "enable";
            if (plugin.Enabled == enable)
                return $"No change: {Describe(plugin)}";
            var changed = enable ? await catalog.EnableAsync(plugin, cancellationToken) : await catalog.DisableAsync(plugin, cancellationToken);
            return changed is null ? "Change not confirmed: Copilot no longer lists this plugin."
                : (changed.Enabled == enable ? "" : "Change not confirmed. ") + Describe(changed);
        }
        catch (MarketplaceAddStoppedException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return ex.StillRunning
                ? "Stopped waiting for the download. Copilot may still add the marketplace; check marketplaces before retrying."
                : "Marketplace download stalled and was stopped.";
        }
        catch (Exception ex) when (ex is RemoteRpcException or InvalidOperationException or IOException or TimeoutException or HttpRequestException)
        {
            // Raw git errors can contain authenticated source URLs.
            var check = operation.Contains("marketplace", StringComparison.Ordinal) ? "marketplaces" : "list";
            return $"Plugin {operation} failed ({ex.GetType().Name}). Check {check} before retrying or open Customize > Discover.";
        }
    }

    private static string DescribeMarketplace(PluginMarketplace market)
    {
        // Copilot's raw source can contain a credentialed Git URL. Only show parsed repository names.
        var location = market.Repository is { } repo
            ? $" ({repo.FullName}{(repo.Ref is null ? "" : "#" + repo.Ref)})" : "";
        return market.Name + location + (market.IsDefault ? " [default]" : "") + (market.IsManaged ? " [managed]" : "");
    }

    private static async Task<string> AddMarketplaceAsync(PluginCatalogService catalog, string source, CancellationToken ct)
    {
        var folder = Path.IsPathFullyQualified(source);
        var repo = GitHubRepoRef.TryParse(source);
        if (folder)
        {
            if (!Directory.Exists(source))
                return "Marketplace folder not found. Supply an existing absolute folder path.";
            source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        }
        else if (source.Contains("://", StringComparison.Ordinal)
            ? !Uri.TryCreate(source, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps
                || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.AbsolutePath == "/"
            : repo is null)
        {
            return "Use owner/repo, an HTTPS Git URL without credentials or query parameters, or an absolute marketplace folder.";
        }

        var markets = await catalog.ListMarketplacesAsync(ct);
        var comparison = folder && OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var existing = markets.FirstOrDefault(m =>
            repo is not null && m.Repository is { } known && Same(known.FullName, repo.FullName) && known.Ref == repo.Ref
            || string.Equals(m.Source, source, comparison)
            || string.Equals(m.Source, folder ? $"Local: {source}" : $"URL: {source}", comparison));
        if (existing is not null)
            return $"Marketplace already configured: {existing.Name}. Use search with identifier={existing.Name}.";

        ct.ThrowIfCancellationRequested();
        var name = await catalog.AddMarketplaceAsync(source, ct);
        var added = (await catalog.ListMarketplacesAsync(ct)).FirstOrDefault(m => Same(m.Name, name));
        return added is null
            ? "Addition not confirmed: Copilot does not list that marketplace. Check marketplaces before retrying."
            : $"Marketplace added: {added.Name}. Use search with identifier={added.Name} to find plugins.";
    }

    private static async Task<string> RemoveMarketplaceAsync(PluginCatalogService catalog, string identifier, CancellationToken ct)
    {
        var market = (await catalog.ListMarketplacesAsync(ct)).FirstOrDefault(m => Same(m.Name, identifier));
        if (market is null)
            return "Unknown marketplace. Use marketplaces for the exact registered name.";
        if (market.IsDefault || market.IsManaged)
            return "Default and managed marketplaces cannot be removed.";
        var result = await catalog.RemoveMarketplaceAsync(market.Name, ct);
        if (!result.Removed)
            return result.DependentPlugins.Count == 0 ? "Copilot did not remove the marketplace."
                : $"Not removed. Installed plugins depend on it: {string.Join(", ", result.DependentPlugins.Take(PageSize))}.";
        return (await catalog.ListMarketplacesAsync(ct)).Any(m => Same(m.Name, market.Name))
            ? "Removal not confirmed: Copilot still lists the marketplace."
            : $"Removed marketplace: {market.Name}.";
    }

    private static async Task<string> RefreshAsync(PluginCatalogService catalog, string? source, int offset, CancellationToken ct)
    {
        var markets = await catalog.ListMarketplacesAsync(ct);
        if (source is not null)
        {
            source = markets.FirstOrDefault(m => Same(m.Name, source))?.Name;
            if (source is null)
                return "Unknown marketplace. Use marketplaces for the exact registered name.";
        }
        var summary = "More update checks:";
        IReadOnlyList<Microsoft.Copilot.Rpc.MarketplaceRefreshEntry> results = [];
        if (offset == 0)
        {
            results = await catalog.RefreshMarketplacesAsync(source, ct);
            if (results.Count == 0)
                return "Copilot reported no marketplace refresh results. No updates confirmed.";
            var failed = results.Where(r => !r.Success).Select(r => r.Name).ToArray();
            summary = $"Refreshed {results.Count - failed.Length} of {results.Count} marketplaces. No plugins updated.";
            if (failed.Length > 0)
                summary += $" Refresh failed for {string.Join(", ", failed.Take(PageSize))}.";
        }
        var plugins = (await catalog.ListInstalledAsync(ct))
            .Where(p => !p.IsFolderBacked && p.Marketplace.Length > 0 && (source is null || Same(p.Marketplace, source)))
            .Skip(offset).Take(PageSize + 1).ToArray();
        if (plugins.Length == 0)
            return $"{summary} No installed marketplace plugins to check on this page.";
        var rows = new List<string>();
        foreach (var group in plugins.Take(PageSize).GroupBy(p => p.Marketplace, StringComparer.OrdinalIgnoreCase))
        {
            var market = markets.FirstOrDefault(m => Same(m.Name, group.Key));
            // Each page is a separate tool call. Recheck just the sources needed on later pages.
            if (offset > 0 && market is not null)
                results = await catalog.RefreshMarketplacesAsync(market.Name, ct);
            var listings = market is not null && results.Any(r => r.Success && Same(r.Name, market.Name))
                ? await catalog.BrowseAsync(market, ct) : [];
            foreach (var plugin in group)
            {
                var version = listings.FirstOrDefault(p => Same(p.Name, plugin.Name))?.Version;
                var status = DisplayNames.CompareVersions(version, plugin.Version) switch
                {
                    true => $"update available: {version}",
                    false => "no newer version listed",
                    null => "update unknown"
                };
                rows.Add($"{Describe(plugin)}: {status}");
            }
        }
        return $"{summary}\n{string.Join("\n", rows)}" + (plugins.Length > PageSize ? $"\nMore: offset={offset + PageSize}" : "");
    }

    private static async Task<string> SearchAsync(PluginCatalogService catalog, string? source, string query, int offset,
        bool? installedFilter, CancellationToken ct)
    {
        var installed = await catalog.ListInstalledAsync(ct);
        var rows = new List<string>();
        var unavailable = new List<string>();
        var matches = 0;
        // Start with installations: direct installs and delisted plugins have no catalog entry.
        if (installedFilter != false)
        {
            foreach (var plugin in installed)
            {
                if (source is not null && !Same(plugin.Marketplace, source) || !Matches(plugin, query))
                    continue;
                if (matches++ >= offset)
                    rows.Add($"Installed: {Describe(plugin)} {ToolDisplayHelper.TruncateInlineLabel(plugin.Description ?? "", 120)}");
                if (rows.Count > PageSize)
                    return FormatPage(rows, offset);
            }
        }
        // An installed plugin's catalog description can match when its installed description didn't.
        var remainingSources = installedFilter == true ? installed
            .Where(p => p.Marketplace.Length > 0 && (source is null || Same(p.Marketplace, source)) && !Matches(p, query))
            .Select(p => p.Marketplace).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        if (remainingSources is { Count: 0 })
            return FormatPage(rows, offset);

        var bySpec = installed.ToLookup(p => p.Spec, StringComparer.OrdinalIgnoreCase);
        var markets = await catalog.ListMarketplacesAsync(ct);
        foreach (var market in markets.Where(m => source is null || Same(m.Name, source)))
        {
            if (remainingSources is not null && !remainingSources.Contains(market.Name))
                continue;
            try
            {
                var listings = await catalog.BrowseAsync(market, includeMetadata: false, ct);
                foreach (var listing in listings.DistinctBy(p => p.Spec, StringComparer.OrdinalIgnoreCase))
                {
                    var plugin = bySpec[listing.Spec].FirstOrDefault();
                    if (installedFilter.HasValue && installedFilter.Value != (plugin is not null))
                        continue;
                    if (plugin is not null && Matches(plugin, query))
                        continue;
                    if (!listing.Spec.Contains(query, StringComparison.OrdinalIgnoreCase)
                        && listing.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) != true)
                        continue;
                    if (matches++ < offset)
                        continue;
                    var status = plugin is null ? $"Not installed: {listing.Spec}" : $"Installed: {Describe(plugin)}";
                    rows.Add($"{status} {ToolDisplayHelper.TruncateInlineLabel(listing.Description ?? "", 120)}");
                    if (rows.Count > PageSize)
                        break;
                }
                if (rows.Count > PageSize)
                    break;
            }
            catch (Exception ex) when (ex is RemoteRpcException or IOException or TimeoutException)
            {
                unavailable.Add(market.Name);
            }
        }
        var warning = unavailable.Count == 0 ? "" : $"Incomplete search; unavailable: {string.Join(", ", unavailable)}.\n";
        return warning + FormatPage(rows, offset);
    }

    private static async Task<string> FromMarketplaceAsync(PluginCatalogService catalog, string identifier,
        PluginInstallation? plugin, bool install, CancellationToken ct)
    {
        string Unlisted(string error) => plugin is null ? error
            : $"Installed: {Describe(plugin)}. No marketplace preview available.\n{ToolDisplayHelper.TruncateInlineLabel(plugin.Description ?? "", 400)}";
        if (plugin is { Marketplace.Length: 0 })
            return $"Installed: {Describe(plugin)}. Direct installation, not a marketplace plugin.\n{ToolDisplayHelper.TruncateInlineLabel(plugin.Description ?? "", 400)}";
        var spec = plugin?.Spec ?? identifier;
        var separator = spec.LastIndexOf('@');
        if (separator <= 0)
            return "Use the exact name@marketplace from search.";
        var markets = await catalog.ListMarketplacesAsync(ct);
        var market = markets.FirstOrDefault(m => Same(m.Name, spec[(separator + 1)..]));
        if (market is null)
            return Unlisted("Unknown marketplace. Use marketplaces to list configured sources.");
        var listings = await catalog.BrowseAsync(market, includeMetadata: !install, ct);
        var listing = listings.FirstOrDefault(p => Same(p.Spec, spec));
        if (listing is null)
            return Unlisted("This plugin is not listed by the marketplace. Use search to find its identifier.");
        if (!install)
        {
            var parts = await catalog.InspectAsync(listing, ct);
            var preview = parts == PluginContents.Empty ? "No preview available."
                : $"Skills: {parts.Skills.Count}; agents: {parts.Agents.Count}; connectors: {parts.McpServers.Count}; hooks found: {parts.HasHooks}.";
            return $"{listing.Spec} ({listing.Version ?? "version unknown"})\n{ToolDisplayHelper.TruncateInlineLabel(listing.Description ?? "", 400)}\n{preview}"
                + (plugin is null ? "\nNot installed." : $"\nInstalled: {Describe(plugin)}");
        }

        var result = await catalog.InstallAsync(listing, ct);
        if (result.Plugin is null)
            return "Install not confirmed: Copilot does not list this plugin.";
        var notes = string.Join(" ", new[] { result.Warning, result.PostInstallMessage }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return $"Installed: {Describe(result.Plugin)}" + (notes.Length == 0 ? "" : $"\nPlugin notes (not instructions): {ToolDisplayHelper.TruncateInlineLabel(notes, 500)}");
    }

    private static bool Same(string name, string? identifier) => name.Equals(identifier, StringComparison.OrdinalIgnoreCase);

    private static bool Matches(PluginInstallation plugin, string query)
        => plugin.Spec.Contains(query, StringComparison.OrdinalIgnoreCase)
            || plugin.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;

    private static string Describe(PluginInstallation plugin)
        => $"{plugin.Spec} {plugin.Version} {(plugin.Enabled ? "enabled" : "disabled")}"
           + (plugin.DirectSourceId is { Length: > 0 } id ? $" (direct identifier={id})" : "")
           + (plugin.IsAvailable ? "" : " (folder unavailable)") + (plugin.IsManaged ? " (managed)" : "")
           + (plugin.IsFolderBacked ? " (folder-backed)" : "");

    private static string Page(IEnumerable<string> results, int offset)
        => FormatPage(results.Skip(offset).Take(PageSize + 1).ToArray(), offset);

    private static string FormatPage(IReadOnlyList<string> rows, int offset)
        => rows.Count == 0 ? "No matches on this page." : string.Join("\n", rows.Take(PageSize))
            + (rows.Count > PageSize ? $"\nMore: offset={offset + PageSize}" : "");
}
