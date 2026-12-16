using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Copilot;

namespace Lumi.Services;

/// <summary>The model list and native metadata returned by one models RPC.</summary>
public sealed record ModelCatalogSnapshot(
    IReadOnlyList<ModelInfo> Models,
    ModelContextWindowCatalog ContextWindows,
    string? DefaultAutoTier = null,
    CopilotImageModel? ImageModel = null)
{
    public IReadOnlyList<CopilotAccountInfo> Accounts { get; init; } = [];
    public string? DefaultAccountId { get; init; }
}

/// <summary>The image model GitHub Copilot's native <c>image_generation</c> tool uses for this account.</summary>
public sealed record CopilotImageModel(string Id, string Name);

/// <summary>
/// Caches the Copilot model catalog and refreshes it on demand so a model released while Lumi is
/// running shows up without a restart. Deliberately knows nothing about the CLI connection: it takes
/// a fetch delegate, and treats any <see cref="Invalidate"/> (which <see cref="CopilotService"/> calls
/// on every connect and disconnect) as "the connection changed", which is what makes a refresh that
/// raced a reconnect safe to discard.
/// </summary>
public sealed class ModelCatalogCache
{
    /// <summary>How long a fetched catalog is trusted before an on-demand refresh is allowed to hit
    /// the CLI again. Keeps repeated picker opens from issuing an RPC every click.</summary>
    public static readonly TimeSpan Freshness = TimeSpan.FromMinutes(5);

    private readonly Func<CancellationToken, Task<ModelCatalogSnapshot>> _fetch;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateLock = new();

    private ModelCatalogSnapshot? _snapshot;
    private long _loadedAtTicks;
    private long _generation;

    /// <param name="fetch">Reads the complete native catalog. Throws when the fetch fails.</param>
    public ModelCatalogCache(Func<CancellationToken, Task<ModelCatalogSnapshot>> fetch) => _fetch = fetch;

    /// <summary>
    /// Fires when a refresh found a catalog that differs from the cached one. Never fires for an
    /// unchanged catalog, so subscribers can rebind unconditionally. Raised off the UI thread.
    /// </summary>
    public event Action<ModelCatalogSnapshot>? Changed;

    public static ModelContextWindowCatalog Empty => new(
        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, ModelContextWindowLimits>(StringComparer.OrdinalIgnoreCase));

    /// <summary>The catalog already fetched, without fetching one.</summary>
    public ModelCatalogSnapshot? Cached
    {
        get { lock (_stateLock) return _snapshot; }
    }

    public async Task<List<ModelInfo>> GetModelsAsync(CancellationToken ct = default)
        => (await GetSnapshotAsync(ct).ConfigureAwait(false)).Models.ToList();

    public async Task<ModelCatalogSnapshot> GetSnapshotAsync(CancellationToken ct = default)
    {
        while (true)
        {
            long generation;
            lock (_stateLock)
            {
                if (_snapshot is { } cached)
                    return cached;
                generation = _generation;
            }

            var snapshot = await _fetch(ct).ConfigureAwait(false);
            lock (_stateLock)
            {
                if (_generation != generation)
                    continue;
                var current = _snapshot ??= snapshot;
                _loadedAtTicks = Stopwatch.GetTimestamp();
                return current;
            }
        }
    }

    /// <summary>Account changes replace the catalog without waiting for a refresh of the old credentials.</summary>
    internal async Task<ModelCatalogSnapshot> ReloadAsync(CancellationToken ct)
    {
        Invalidate();
        var snapshot = await GetSnapshotAsync(ct).ConfigureAwait(false);
        Changed?.Invoke(snapshot);
        return snapshot;
    }

    public async Task<ModelContextWindowCatalog> GetContextWindowsAsync(CancellationToken ct = default)
    {
        try
        {
            return (await GetSnapshotAsync(ct).ConfigureAwait(false)).ContextWindows;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Lumi] Model context-window catalog unavailable: {ex.Message}");
            return Empty;
        }
    }

    /// <summary>
    /// Refetches when the cache is older than <see cref="Freshness"/> and raises <see cref="Changed"/>
    /// only when the result actually differs. Concurrent callers collapse onto one fetch, and a failed
    /// fetch leaves the cached catalog untouched.
    /// </summary>
    /// <param name="force">Bypass the freshness window (used by explicit user-driven refreshes).</param>
    /// <returns>True when the catalog changed and subscribers were notified.</returns>
    public async Task<bool> RefreshAsync(bool force = false, CancellationToken ct = default)
    {
        if (!force && !IsStale)
            return false;

        // Non-blocking: a caller that finds a refresh already running simply skips.
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false))
            return false;

        try
        {
            // A caller that queued behind the gate would otherwise refetch what just landed.
            if (!force && !IsStale)
                return false;

            long generation;
            lock (_stateLock)
                generation = _generation;

            var snapshot = await _fetch(ct).ConfigureAwait(false);

            string previousSignature;
            lock (_stateLock)
            {
                // A reconnect or explicit invalidation during the fetch already discarded the catalog;
                // committing this now-stale read would resurrect it.
                if (_generation != generation)
                    return false;

                previousSignature = _snapshot is { } previous ? BuildSignature(previous) : string.Empty;
                _snapshot = snapshot;
                _loadedAtTicks = Stopwatch.GetTimestamp();
            }

            var signature = BuildSignature(snapshot);
            if (string.Equals(previousSignature, signature, StringComparison.Ordinal))
                return false;

            Changed?.Invoke(snapshot);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Lumi] Model catalog refresh failed: {ex.Message}");
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached catalog and marks any refresh already in flight as stale.</summary>
    public void Invalidate()
    {
        lock (_stateLock)
        {
            _snapshot = null;
            _loadedAtTicks = 0;
            _generation++;
        }
    }

    private bool IsStale
    {
        get
        {
            lock (_stateLock)
            {
                return _snapshot is null
                    || _loadedAtTicks == 0
                    || Stopwatch.GetElapsedTime(_loadedAtTicks) >= Freshness;
            }
        }
    }

    private static string BuildSignature(ModelCatalogSnapshot snapshot)
        => BuildSignature(snapshot.Models, snapshot.ContextWindows, snapshot.DefaultAutoTier)
            + "|image:" + snapshot.ImageModel?.Id + "|account:" + snapshot.DefaultAccountId
            + string.Concat(snapshot.Accounts.Select(account => $"|{account.Id}:{account.Login}:{account.Host}"));

    /// <summary>
    /// Builds a stable, order-independent fingerprint of everything Lumi's UI derives from the model
    /// catalog (ids, reasoning efforts, context limits, rich-row badges and policy). Two catalogs
    /// with the same fingerprint produce an identical picker, so a refresh can skip rebinding.
    /// </summary>
    internal static string BuildSignature(
        IEnumerable<ModelInfo> models,
        ModelContextWindowCatalog contextWindows,
        string? defaultAutoTier = null)
    {
        var builder = new StringBuilder();
        builder.Append("default-auto-tier|").Append(defaultAutoTier).Append('\n');
        foreach (var model in models
                     .Where(static model => !string.IsNullOrWhiteSpace(model.Id))
                     .OrderBy(static model => model.Id, StringComparer.Ordinal))
        {
            builder.Append(model.Id).Append('|');
            builder.Append(model.Name).Append('|');
            builder.Append(model.DefaultReasoningEffort).Append('|');
            if (model.SupportedReasoningEfforts is { Count: > 0 } efforts)
                builder.AppendJoin(',', efforts.OrderBy(static effort => effort, StringComparer.Ordinal));
            builder.Append('|');
            builder.Append(model.Capabilities?.Limits?.MaxContextWindowTokens ?? 0).Append('|');
            builder.Append(model.Capabilities?.Supports?.Vision == true ? '1' : '0').Append('|');
            builder.Append(model.Capabilities?.Supports?.ReasoningEffort == true ? '1' : '0').Append('|');
            builder.Append(model.Billing?.Multiplier is { } multiplier
                ? multiplier.ToString("R", CultureInfo.InvariantCulture)
                : string.Empty).Append('|');
            var tokenPrices = model.Billing?.TokenPrices;
            builder.Append(tokenPrices?.BatchSize?.ToString(CultureInfo.InvariantCulture)).Append('|');
            builder.Append(tokenPrices?.InputPrice?.ToString("R", CultureInfo.InvariantCulture)).Append('|');
            builder.Append(tokenPrices?.OutputPrice?.ToString("R", CultureInfo.InvariantCulture)).Append('|');
            builder.Append(model.Policy?.State).Append('|');

            if (contextWindows.Limits.TryGetValue(model.Id, out var limits))
                builder.Append(limits.Default).Append(':').Append(limits.LongContext ?? 0);
            builder.Append('|');
            builder.Append(contextWindows.LongContextModelIds.Contains(model.Id) ? '1' : '0');
            builder.Append('\n');
        }

        return builder.ToString();
    }
}
