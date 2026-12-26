using Lumi.Models;

namespace Lumi.Services.Sources;

/// <summary>An account a source is connected to. The user chooses accounts by name; the source tools only give a model their ids.</summary>
public sealed record SourceConnection(Guid Id, string Source, string Account, string? Path = null, bool NeedsSignIn = false);

/// <summary>The sources on this computer and the accounts connected to them, shared by every chat, job and window.</summary>
internal sealed class SourceCatalog(DataStore store)
{
    private readonly Lock _sync = new();

    internal event Action? Changed;

    /// <summary>Tells a chat whether the sources it was last told about are still current.</summary>
    internal long Version { get; private set; }

    /// <summary>The built-in sources and the user's. One the user had before Lumi brought its own keeps working.</summary>
    internal Source[] Sources => [.. Source.BuiltIn.ExceptBy(store.Data.Sources.Select(own => own.Id), source => source.Id), .. store.Data.Sources];
    /// <summary>The connected accounts, without those whose source was removed meanwhile.</summary>
    internal SourceConnection[] Connections => [.. store.Data.SourceConnections.Where(connection => Sources.Any(source => source.Id == connection.Source))];

    internal Source Find(string? id) => Sources.FirstOrDefault(source => source.Id == id)
        ?? throw new SourceException($"There is no source {id}. Available: {string.Join(", ", Sources.Select(source => source.Id))}.");

    internal SourceConnection Connection(Guid id) => Connections.FirstOrDefault(connection => connection.Id == id)
        ?? throw new SourceException("This account was disconnected.", needsSignIn: true);

    /// <summary>The names of the sources a job watches, for the user.</summary>
    internal string Names(SourceWatch? watch) => string.Join(", ", (watch?.Feeds ?? [])
        .Select(feed => Connections.FirstOrDefault(connection => connection.Id == feed.ConnectionId)).OfType<SourceConnection>()
        .Select(connection => Find(connection.Source).Name).Distinct());

    /// <summary>Whether every account a job watches is still connected.</summary>
    internal bool Covers(SourceWatch? watch) => watch is { Feeds.Length: > 0 }
        && watch.Feeds.All(feed => Connections.Any(connection => connection.Id == feed.ConnectionId));

    internal async Task SaveAsync(Source source, bool replace)
    {
        var existing = store.Data.Sources.FirstOrDefault(saved => saved.Id == source.Id);
        SourceException.Require(existing is not null || Source.BuiltIn.All(known => known.Id != source.Id), $"{source.Id} is built in. Choose another id");
        SourceException.Require(replace == existing is not null, replace
            ? $"There is no saved source {source.Id} to update" : $"{source.Id} already exists. Update it or choose another id");
        // The accounts stay connected unless it is now another site, or one without accounts.
        if (existing is not null && (existing.Manifest.Origin, existing.HasAccounts) != (source.Manifest.Origin, source.HasAccounts))
            Disconnect(connection => connection.Source == source.Id);
        store.Data.Sources = [.. store.Data.Sources.Where(saved => saved != existing), source];
        // Nobody signs in to a site without accounts, so it is ready to use and to watch.
        await (!source.HasAccounts ? ConnectAsync(source, source.Host, path: null) : SaveAsync()).ConfigureAwait(false);
    }

    internal Task DeleteAsync(string id)
    {
        SourceException.Require(!Find(id).IsBuiltIn, $"{id} is built in and can't be deleted");
        Disconnect(connection => connection.Source == id);
        store.Data.Sources = [.. store.Data.Sources.Where(saved => saved.Id != id)];
        return SaveAsync();
    }

    internal async Task<SourceConnection> ConnectAsync(Source source, string account, string? path)
    {
        var known = Connections.FirstOrDefault(connection => connection.Source == source.Id && connection.Account == account);
        var connection = new SourceConnection(known?.Id ?? Guid.NewGuid(), source.Id, account, path);
        Change(all => known is null ? all.Append(connection) : all.Select(other => other == known ? connection : other));
        await SaveAsync().ConfigureAwait(false);
        return connection;
    }

    internal Task ExpireAsync(SourceConnection connection)
    {
        Change(all => all.Select(other => other == connection ? connection with { NeedsSignIn = true } : other));
        return SaveAsync();
    }

    internal Task DisconnectAsync(Guid id)
    {
        Disconnect(connection => connection.Id == id);
        return SaveAsync();
    }

    // Jobs that watch a removed account pause, so nothing keeps failing or silently watches less than it says.
    private void Disconnect(Func<SourceConnection, bool> remove)
    {
        var removed = Connections.Where(remove).Select(connection => connection.Id).ToHashSet();
        Change(all => all.Where(connection => !removed.Contains(connection.Id)));
        foreach (var job in store.SnapshotBackgroundJobs())
        {
            lock (job.SyncRoot)
            {
                if (job.Watch?.Feeds.Any(feed => removed.Contains(feed.ConnectionId)) != true) continue;
                job.IsEnabled = false;
                job.NextRunAt = null;
                job.MarkConfigurationChanged();
            }
        }
        store.MarkBackgroundJobsChanged();
    }

    // Jobs find expired logins in the background while the user may be connecting another account.
    private void Change(Func<IEnumerable<SourceConnection>, IEnumerable<SourceConnection>> change)
    {
        lock (_sync) store.Data.SourceConnections = [.. change(store.Data.SourceConnections)];
    }

    private async Task SaveAsync()
    {
        Version++;
        await store.SaveAsync().ConfigureAwait(false);
        Changed?.Invoke();
    }
}
