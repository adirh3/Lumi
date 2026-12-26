using System.Text.Json;

namespace Lumi.Services.Sources;

/// <summary>Where a lookup reads on: a page of the site's list, after the last item that was shown.</summary>
internal sealed record SourcePosition(JsonElement? Page = null, string? After = null);

/// <summary>What a lookup found: the matches it was asked to return, each with its page, and how much of the list it covered.</summary>
internal sealed record SourceMatches(List<(SourceItem Item, string? Page)> Items, int Matched, int Read, bool Complete, string? NextPage)
{
    /// <summary>Where to read on when only the first matches were shown: at the others, or else at the next page.</summary>
    internal SourcePosition? After(int shown)
    {
        var last = Items.ElementAtOrDefault(shown - 1);
        var isCut = shown > 0 && shown < Matched;
        if (!isCut && NextPage is null) return null;
        var page = isCut ? last.Page : NextPage;
        return new(page is null ? null : JsonElement.Parse(page), last.Item?.Key);
    }
}

/// <summary>
/// Runs source operations for connected accounts. Chats call it directly and jobs through <see cref="SourceWatcher"/>;
/// neither knows how a website works.
/// </summary>
internal sealed class SourceEngine(SourceCatalog catalog, ISourceBrowser browser)
{
    /// <summary>Pages one lookup or check loads at most. Each is a page load on the website.</summary>
    internal const int MaxPages = 5;

    internal SourceCatalog Catalog => catalog;

    internal DecideAsync Decide { get; set; } = static (_, _, _) =>
        throw new SourceException("Matching by meaning needs GitHub Copilot, which isn't available.");

    /// <summary>Connects the account Lumi's browser is already signed in to. Null when that takes the user.</summary>
    internal async Task<SourceConnection?> TryConnectAsync(Source source, CancellationToken ct)
    {
        if (source.Manifest.Restricted) return null;
        try
        {
            var (account, path) = await browser.IdentifyAsync(source, ct).ConfigureAwait(false);
            return await catalog.ConnectAsync(source, account, path).ConfigureAwait(false);
        }
        catch (SourceException ex) when (ex.NeedsSignIn)
        {
            return null;
        }
    }

    internal async Task<JsonElement> QueryAsync(SourceCall call, CancellationToken ct)
    {
        var connection = catalog.Connection(call.ConnectionId);
        var source = catalog.Find(connection.Source);
        SourceException.Require(!source.Operation(call.Operation).IsAction, $"{call.Operation} is an action, not a query");
        if (connection.NeedsSignIn) throw SourceException.SignIn(source.Name);
        try
        {
            return await browser.QueryAsync(source, connection, call, ct).ConfigureAwait(false);
        }
        catch (SourceException ex) when (ex.NeedsSignIn)
        {
            await catalog.ExpireAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<SourcePage> ReadPageAsync(SourceCall call, CancellationToken ct)
        => OperationOf(call).ReadPage(await QueryAsync(call, ct).ConfigureAwait(false));

    /// <summary>
    /// Reads a list page by page until it has enough matches, the list ends, or it has loaded <see cref="MaxPages"/>.
    /// Matches beyond <paramref name="show"/> on the pages it read are counted, not returned.
    /// </summary>
    internal async Task<SourceMatches> FindAsync(SourceCall call, SourceFilter? filter, int show, int enough, CancellationToken ct, string? after = null)
    {
        var operation = OperationOf(call);
        var items = new List<(SourceItem, string?)>();
        var seen = new HashSet<string>();
        var matched = 0;
        for (var page = 1; ; page++)
        {
            var read = await ReadPageAsync(call, ct).ConfigureAwait(false);
            // Counting takes no paging when the site says how long the list is.
            if (filter is null && show == 0 && after is null && read.Total is { } total) return new(items, total, total, Complete: true, NextPage: null);
            // Without the item it reads on from, the page starts over: better one twice than one missed.
            var start = Array.FindIndex(read.Items, item => item.Key == after) + 1;
            foreach (var item in read.Items.Skip(start).Where(item => seen.Add(item.Key)))
            {
                if (filter is not null && !await filter.MatchesAsync(operation, item, static _ => true, Decide, ct).ConfigureAwait(false)) continue;
                if (matched++ < show) items.Add((item, call.Cursor));
            }
            if (read.Cursor is null || matched >= enough || page == MaxPages)
                return new(items, matched, seen.Count, read.Complete, read.Cursor);
            call = call with { Cursor = read.Cursor };
        }
    }

    private SourceOperation OperationOf(SourceCall call)
    {
        var operation = catalog.Find(catalog.Connection(call.ConnectionId).Source).Operation(call.Operation);
        SourceException.Require(operation.IsCollection, $"{call.Operation} doesn't return a list");
        return operation;
    }
}
