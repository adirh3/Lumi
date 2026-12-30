using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Copilot;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services.Byok;

namespace Lumi.Services;

public sealed record SessionModelRoute(
    string? SelectionToken,
    string? WireModelId,
    ByokModel? ByokModel,
    ByokEndpoint? Endpoint,
    bool IsInvalidByok)
{
    public bool IsByok => Endpoint is not null && ByokModel is not null;

    public string? ProviderName => ByokModel is { } model
        ? ByokConfigHelper.GetSessionProviderName(model.EndpointId)
        : null;

    public string? SessionModelId
        => !IsByok
            ? CopilotModelCatalog.GetWireModelId(SelectionToken)
            : $"{ProviderName}/{ByokModel!.Id}";

    internal async Task<ProviderConfig?> BuildProviderConfigAsync(ISecureKeyStore? keyStore = null, CancellationToken ct = default)
        => Endpoint is null
            ? null
            : await ByokConfigHelper.BuildProviderConfigAsync(
                ByokConfigHelper.CloneEndpoint(Endpoint), ByokModel, keyStore, ct).ConfigureAwait(false);

    public bool HasSameProviderAs(SessionModelRoute other)
        => !IsInvalidByok && !other.IsInvalidByok
           && string.Equals(ProviderName, other.ProviderName, StringComparison.Ordinal);

    /// <summary>
    /// Compares a runtime-reported model/provider pair against this route without confusing
    /// colliding wire model IDs across providers (e.g. Copilot's <c>gpt-5.4</c> vs BYOK's <c>gpt-5.4</c>).
    /// </summary>
    public bool MatchesRuntimeModel(string? reportedModelId, string? reportedProviderId = null)
    {
        if (string.IsNullOrWhiteSpace(reportedModelId))
            return false;

        if (IsByok && ByokModel is { } byokModel)
        {
            if (string.Equals(reportedModelId, SessionModelId, StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrWhiteSpace(reportedProviderId)
                       || string.Equals(reportedProviderId, ProviderName, StringComparison.Ordinal);

            if (!string.IsNullOrWhiteSpace(reportedProviderId))
                return string.Equals(reportedProviderId, ProviderName, StringComparison.Ordinal)
                       && (string.Equals(reportedModelId, WireModelId, StringComparison.OrdinalIgnoreCase)
                           || string.Equals(reportedModelId, byokModel.Id, StringComparison.OrdinalIgnoreCase));

            return false;
        }

        if (ByokConfigHelper.IsByokProviderName(reportedProviderId)
            || ByokConfigHelper.TryParseSessionModelId(reportedModelId, out _, out _))
            return false;

        return string.Equals(reportedModelId, SessionModelId, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// All enabled, valid BYOK providers and models registered into a Copilot session so any
/// configured account can be selected in-place without recreating the session.
/// </summary>
public sealed record ByokSessionCatalog(
    IReadOnlyList<NamedProviderConfig> Providers,
    IReadOnlyList<ProviderModelConfig> Models,
    IReadOnlyList<ByokModel> RegisteredModels)
{
    public static readonly ByokSessionCatalog Empty = new([], [], []);

    public bool ContainsModel(string? providerName, string? modelId)
        => !string.IsNullOrWhiteSpace(providerName)
           && !string.IsNullOrWhiteSpace(modelId)
           && Models.Any(m =>
               string.Equals(m.Provider, providerName, StringComparison.Ordinal)
               && string.Equals(m.Id, modelId, StringComparison.Ordinal));
}

public enum ByokTokenLimitWarningKind
{
    LongContextWindowBelowDefault,
    TokenBudgetExceedsContextWindow
}

public sealed record ByokTokenLimitWarning(
    ByokTokenLimitWarningKind Kind,
    string? ContextTier = null,
    long? ConfiguredTokenBudget = null,
    int? ContextWindowTokens = null);

/// <summary>
/// Helper for Lumi's BYOK2 (Endpoint + Models) configuration.
///
/// Resolution chain for a selected model token:
///   selectedModel (e.g. "byok:abc123") → ByokModel → ByokEndpoint → ProviderConfig
///
/// The BYOK2 picker token is canonical: <c>byok:{ByokModel.Id}</c>. <see cref="ByokModel.Id"/>
/// is the stable identity — rename of DisplayName/ModelId never changes it, and the token
/// continues to resolve across restarts.
///
/// Failures (stale id, missing endpoint, invalid config) return <c>null</c> rather than
/// silently falling back to Copilot. Callers must check the return value and surface a clear
/// BYOK error to the user instead of silently switching providers.
/// </summary>
public static class ByokConfigHelper
{
    /// <summary>Prefix for all BYOK picker tokens.</summary>
    public const string TokenPrefix = "byok:";
    /// <summary>Fallback provider name for standalone single-provider configs (e.g. lightweight verification).</summary>
    internal const string SessionProviderName = "lumi-byok";
    /// <summary>Per-endpoint provider prefix so multiple BYOK endpoints coexist in one Copilot session.</summary>
    internal const string SessionProviderPrefix = "lumi-byok-";

    internal static string GetSessionProviderName(string? endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
            return SessionProviderName;
        var safe = endpointId.Trim().Replace('/', '-');
        return string.IsNullOrEmpty(safe) ? SessionProviderName : SessionProviderPrefix + safe;
    }

    internal static string GetSessionModelId(ByokModel model)
        => $"{GetSessionProviderName(model.EndpointId)}/{model.Id}";

    internal static bool IsByokProviderName(string? providerName)
        => string.Equals(providerName, SessionProviderName, StringComparison.Ordinal)
           || providerName?.StartsWith(SessionProviderPrefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// Parses a provider-qualified BYOK session model ID (<c>lumi-byok-{endpointId}/{modelId}</c>
    /// or standalone <c>lumi-byok/{modelId}</c>) into its provider name and model entry ID.
    /// </summary>
    internal static bool TryParseSessionModelId(string? sessionModelId, out string providerName, out string modelId)
    {
        providerName = string.Empty;
        modelId = string.Empty;
        if (string.IsNullOrWhiteSpace(sessionModelId))
            return false;

        var slash = sessionModelId.IndexOf('/');
        if (slash <= 0 || slash == sessionModelId.Length - 1)
            return false;

        var provider = sessionModelId[..slash];
        if (!IsByokProviderName(provider))
            return false;

        providerName = provider;
        modelId = sessionModelId[(slash + 1)..];
        return true;
    }

    /// <summary>
    /// Resolves a runtime-reported BYOK model/provider pair to its canonical <c>byok:{id}</c>
    /// picker token, or <c>null</c> when the reported model does not belong to a BYOK provider.
    /// </summary>
    internal static string? TryResolveByokTokenFromRuntime(
        UserSettings settings,
        string? reportedModelId,
        string? reportedProviderId)
    {
        if (string.IsNullOrWhiteSpace(reportedModelId))
            return null;

        if (TryParseSessionModelId(reportedModelId, out _, out var parsedModelId))
            return TokenPrefix + parsedModelId;

        if (!IsByokProviderName(reportedProviderId))
            return null;

        var matchingModels = settings.ByokModels
            .Where(m => m.IsEnabled
                        && string.Equals(GetSessionProviderName(m.EndpointId), reportedProviderId, StringComparison.Ordinal)
                        && (string.Equals(m.Id, reportedModelId, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(m.ModelId, reportedModelId, StringComparison.OrdinalIgnoreCase)))
            .Take(2)
            .ToArray();
        return matchingModels is [var match] ? BuildModelToken(match) : null;
    }

    /// <summary>Fallback environment variable when an endpoint's <see cref="ByokEndpoint.ApiKeyEnvVar"/> is blank.</summary>
    public const string FallbackApiKeyEnvVar = "LUMI_BYOK_API_KEY";

    /// <summary>
    /// Header value placeholder that resolves to the endpoint's configured API key at runtime.
    /// Use in <see cref="ByokEndpoint.Headers"/> values (for example: <c>api-key = ${apiKey}</c>).
    /// </summary>
    public const string ApiKeyHeaderToken = "${apiKey}";

    /// <summary>
    /// Legacy alias for <see cref="ApiKeyHeaderToken"/>. Kept for backward compatibility with
    /// manually-authored config files.
    /// </summary>
    public const string ApiKeyHeaderTokenLegacy = "${byok.apiKey}";

    /// <summary>True when <paramref name="modelId"/> is a BYOK picker token.</summary>
    public static bool IsByokModel(string? modelId)
        => !string.IsNullOrWhiteSpace(modelId)
           && modelId.StartsWith(TokenPrefix, StringComparison.Ordinal);

    /// <summary>True for a connection that uses a ChatGPT plan through Sign in with ChatGPT.</summary>
    public static bool IsChatGptEndpoint(ByokEndpoint? endpoint)
        => string.Equals(endpoint?.ConnectionProviderId, ProviderCatalog.ChatGptId, StringComparison.Ordinal);

    /// <summary>Builds the canonical token for a model entry.</summary>
    public static string BuildModelToken(ByokModel model) => $"{TokenPrefix}{model.Id}";

    /// <summary>
    /// Parses a BYOK picker token. Returns <c>true</c> for any <c>byok:{id}</c> form;
    /// <paramref name="modelEntryId"/> is the id segment (non-empty when the input is a
    /// well-formed token). Returns <c>false</c> for non-BYOK input or <c>null</c>.
    /// </summary>
    public static bool TryParseModelToken(string? modelId, out string? modelEntryId)
    {
        if (!IsByokModel(modelId))
        {
            modelEntryId = null;
            return false;
        }

        var id = modelId!.Substring(TokenPrefix.Length);
        if (string.IsNullOrWhiteSpace(id))
        {
            modelEntryId = null;
            return false;
        }

        modelEntryId = id;
        return true;
    }

    /// <summary>
    /// Normalizes the WireApi to a canonical SDK value. The Copilot SDK's
    /// <c>wireApi</c> is the request format — <c>"completions"</c> (Chat
    /// Completions, <c>/v1/chat/completions</c>) or <c>"responses"</c> (Responses
    /// API, <c>/v1/responses</c>). It applies only to openai/azure providers;
    /// anthropic omits it. Legacy Lumi values are migrated: <c>"openai"</c> and
    /// <c>"anthropic"</c> map to <c>"completions"</c> (the SDK default).
    /// Unknown/empty → <c>"completions"</c>.
    /// </summary>
    public static string NormalizeWireApi(string? wireApi)
    {
        var v = (wireApi ?? string.Empty).Trim().ToLowerInvariant();
        return v == "responses" ? "responses" : "completions";
    }

    public static void NormalizeEndpoint(ByokEndpoint endpoint)
    {
        endpoint.Name = (endpoint.Name ?? string.Empty).Trim();
        endpoint.ProviderType = (endpoint.ProviderType ?? string.Empty).Trim().ToLowerInvariant();
        endpoint.BaseUrl = (endpoint.BaseUrl ?? string.Empty).Trim();
        endpoint.WireApi = NormalizeWireApi(endpoint.WireApi);
        endpoint.AzureApiVersion = string.IsNullOrWhiteSpace(endpoint.AzureApiVersion)
            ? null
            : endpoint.AzureApiVersion.Trim();
        endpoint.ApiKeyEnvVar = string.IsNullOrWhiteSpace(endpoint.ApiKeyEnvVar)
            ? null
            : endpoint.ApiKeyEnvVar.Trim();
        // ApiKey is never trimmed — the key is opaque.
    }

    /// <summary>Normalizes a model entry by trimming fields in place.</summary>
    public static void NormalizeModel(ByokModel model)
    {
        model.EndpointId = (model.EndpointId ?? string.Empty).Trim();
        model.ModelId = (model.ModelId ?? string.Empty).Trim();
        model.DisplayName = (model.DisplayName ?? string.Empty).Trim();
        model.SupportedReasoningEfforts = (model.SupportedReasoningEfforts ?? [])
            .Where(static effort => !string.IsNullOrWhiteSpace(effort))
            .Select(static effort => effort.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var defaultEffort = model.DefaultReasoningEffort?.Trim();
        model.DefaultReasoningEffort = model.SupportedReasoningEfforts.FirstOrDefault(effort =>
            string.Equals(effort, defaultEffort, StringComparison.OrdinalIgnoreCase));
        model.DefaultContextWindowTokens = NormalizePositiveTokenLimit(model.DefaultContextWindowTokens);
        model.LongContextWindowTokens = NormalizePositiveTokenLimit(model.LongContextWindowTokens);
        // Advanced token/rate limits: negative or zero values are meaningless (0 RPM means
        // "unlimited", not "never allow"), so normalize them to null ("inherit default").
        // This keeps persisted JSON tidy and lets the rate limiter treat null as a pure
        // passthrough — there is no separate "disabled" state to track.
        model.MaxOutputTokens = NormalizePositiveTokenLimit(model.MaxOutputTokens);
        model.MaxPromptTokens = NormalizePositiveTokenLimit(model.MaxPromptTokens);
        model.MaxRequestsPerMinute = NormalizePositiveTokenLimit(model.MaxRequestsPerMinute);
    }

    /// <summary>
    /// Coerces a token/rate limit into a clean positive value or <c>null</c>. Values &lt;= 0
    /// become <c>null</c> ("inherit the default / unlimited"); values are left intact otherwise.
    /// </summary>
    internal static int? NormalizePositiveTokenLimit(int? value)
        => value is <= 0 ? null : value;

    /// <summary>
    /// Validates that <paramref name="url"/> is an absolute http/https URL. Returns <c>null</c>
    /// on success, otherwise a human-readable error message.
    /// </summary>
    public static string? ValidateBaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return Loc.Byok_BaseUrlRequired;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return Loc.Byok_BaseUrlInvalid;

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return Loc.Byok_BaseUrlSchemeInvalid;

        return null;
    }

    /// <summary>
    /// Detects Azure AI Foundry and Azure OpenAI host patterns.
    /// This helper is used for diagnostics/migrations only; BYOK2 does not auto-inject
    /// auth headers based on URL and instead relies on explicit endpoint headers.
    /// </summary>
    public static bool IsAzureAiFoundryUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        return url.Contains("services.ai.azure.com", StringComparison.OrdinalIgnoreCase)
               || url.Contains(".openai.azure.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validates an endpoint after <see cref="NormalizeEndpoint"/> has been called. Returns
    /// <c>null</c> on success, otherwise a human-readable error message.
    /// </summary>
    public static string? ValidateEndpoint(ByokEndpoint endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint.Name))
            return Loc.Byok_EndpointNameRequired;

        if (string.IsNullOrWhiteSpace(endpoint.ProviderType))
            return Loc.Byok_ProviderTypeRequired;

        var urlError = ValidateBaseUrl(endpoint.BaseUrl);
        if (urlError is not null)
            return urlError;

        if (endpoint.FoundryIdentity is { } identity
            && (endpoint.ConnectionProviderId != "foundry" || endpoint.ProviderType != "openai"
                || !FoundryEntraCredential.IsAllowedEndpoint(endpoint.BaseUrl)
                || !Guid.TryParse(identity.TenantId, out _) || !Guid.TryParse(identity.UserId, out _)
                || (identity.ClientId is not null
                    && (!Guid.TryParse(identity.ClientId, out _) || string.IsNullOrWhiteSpace(identity.BrowserAccount)))))
            return Loc.Get("EasyConnect_FoundryIdentityEndpoint");

        // wireApi applies only to openai/azure providers; anthropic omits it entirely.
        if (endpoint.ProviderType != "anthropic" && string.IsNullOrWhiteSpace(endpoint.WireApi))
            return Loc.Byok_ApiFormatRequired;

        if (endpoint.ProviderType == "azure" && string.IsNullOrWhiteSpace(endpoint.AzureApiVersion))
            return Loc.Byok_AzureVersionRequired;

        // Note: an empty ApiKeyEnvVar in EnvVar mode is intentionally allowed — ResolveApiKey
        // falls back to LUMI_BYOK_API_KEY in that case, so there's nothing to validate here.

        return null;
    }

    /// <summary>
    /// Validates a model entry after <see cref="NormalizeModel"/> has been called.
    /// The endpoint (when provided) must also pass <see cref="ValidateEndpoint"/>.
    /// </summary>
    public static string? ValidateModel(ByokModel model, ByokEndpoint? endpoint)
    {
        if (string.IsNullOrWhiteSpace(model.DisplayName))
            return Loc.Byok_DisplayNameRequired;

        if (string.IsNullOrWhiteSpace(model.ModelId))
            return Loc.Byok_ModelIdRequired;

        if (string.IsNullOrWhiteSpace(model.EndpointId))
            return Loc.Byok_EndpointRequired;

        if (endpoint is null)
            return Loc.Byok_EndpointMissing;

        if (!string.Equals(endpoint.Id, model.EndpointId, StringComparison.Ordinal))
            return Loc.Byok_EndpointMismatch;

        // Advanced token/rate limits: NormalizeModel already converted <=0 to null, so a
        // non-null value here that is still negative means the JSON contained a value the
        // normalizer deliberately kept (i.e. a positive int). Nothing else to validate for v1.
        return null;
    }

    /// <summary>
    /// Resolves the API key for an endpoint using automatic source fallback.
    ///
    /// Resolution by <see cref="ByokApiKeyMode"/>:
    /// - <see cref="ByokApiKeyMode.CredentialStore"/> — read from the OS credential store
    ///   (key <c>Endpoint.{endpoint.Id}.ApiKey</c>). When <paramref name="keyStore"/> is null
    ///   or unsupported, or the entry is absent, falls through to environment variables.
    /// - <see cref="ByokApiKeyMode.Stored"/> — the plaintext <see cref="ByokEndpoint.ApiKey"/>
    ///   field, then env-var fallback.
    /// - <see cref="ByokApiKeyMode.EnvVar"/> — endpoint env var, then
    ///   <see cref="FallbackApiKeyEnvVar"/>.
    /// - <see cref="ByokApiKeyMode.None"/> — always <c>null</c> (no key sent).
    ///
    /// Plaintext is only read in <see cref="ByokApiKeyMode.Stored"/> mode. All authenticated
    /// modes may fall back to the endpoint-specific and global environment variables.
    ///
    /// <see cref="ByokApiKeyMode.None"/> is the only true opt-out: it short-circuits and
    /// always returns <c>null</c>, so local/no-auth endpoints (e.g. Ollama) can disable key
    /// injection intentionally regardless of any configured key or env var.
    /// </summary>
    /// <param name="endpoint">The endpoint to resolve the key for.</param>
    /// <param name="keyStore">
    /// Optional OS credential store. Required for <see cref="ByokApiKeyMode.CredentialStore"/>
    /// to actually return its key; when <c>null</c> that mode degrades to environment variables.
    /// </param>
    public static string? ResolveApiKey(ByokEndpoint endpoint, ISecureKeyStore? keyStore = null)
        => ResolveApiKeyAsync(endpoint, keyStore, CancellationToken.None).GetAwaiter().GetResult();

    private static async Task<string?> ResolveApiKeyAsync(
        ByokEndpoint endpoint, ISecureKeyStore? keyStore, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (endpoint.CredentialExpiresAt is { } expiresAt && expiresAt <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException(Lumi.Localization.Loc.Get("EasyConnect_Expired"));
        if (endpoint.ApiKeyMode == ByokApiKeyMode.None)
            return null;

        if (endpoint.ApiKeyMode == ByokApiKeyMode.Stored
            && !string.IsNullOrWhiteSpace(endpoint.ApiKey))
        {
            return endpoint.ApiKey;
        }

        if (endpoint.ApiKeyMode == ByokApiKeyMode.CredentialStore
            && keyStore is { IsSupported: true })
        {
            // Windows Credential Manager reads synchronously even though the store returns a Task.
            var key = SecureKeyStoreFactory.EndpointKey(endpoint.Id);
            var storedKey = await Task.Run(() => keyStore.GetAsync(key), ct).WaitAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(storedKey))
                return storedKey;
        }

        return ResolveApiKeyFromEnvironment(endpoint);
    }

    internal static string? ResolveApiKeyFromEnvironment(ByokEndpoint endpoint)
    {
        if (!string.IsNullOrWhiteSpace(endpoint.ApiKeyEnvVar))
        {
            var endpointEnv = Environment.GetEnvironmentVariable(endpoint.ApiKeyEnvVar.Trim());
            if (!string.IsNullOrEmpty(endpointEnv))
                return endpointEnv;
        }

        var fallback = Environment.GetEnvironmentVariable(FallbackApiKeyEnvVar);
        return string.IsNullOrEmpty(fallback) ? null : fallback;
    }

    /// <summary>Find an endpoint by id. Returns <c>null</c> when not found.</summary>
    public static ByokEndpoint? FindEndpoint(UserSettings settings, string endpointId)
        => settings.ByokEndpoints.FirstOrDefault(e => e.Id == endpointId);

    /// <summary>Find a model entry by id. Returns <c>null</c> when not found.</summary>
    public static ByokModel? FindModel(UserSettings settings, string modelEntryId)
        => settings.ByokModels.FirstOrDefault(m => m.Id == modelEntryId);

    /// <summary>
    /// All endpoints that are enabled and pass <see cref="ValidateEndpoint"/>.
    /// </summary>
    /// <remarks>
    /// Non-mutating read: endpoint normalization/validation is done on a temporary copy so this
    /// helper never rewrites persisted settings as a side effect of querying.
    /// </remarks>
    public static IReadOnlyList<ByokEndpoint> GetValidEndpoints(UserSettings settings)
    {
        var list = new List<ByokEndpoint>();
        foreach (var e in settings.ByokEndpoints)
        {
            if (!e.IsEnabled) continue;
            var candidate = CloneEndpoint(e);
            NormalizeEndpoint(candidate);
            if (ValidateEndpoint(candidate) is null) list.Add(e);
        }
        return list;
    }

    /// <summary>
    /// All models that are enabled and point to a valid enabled endpoint.
    /// </summary>
    /// <remarks>
    /// Non-mutating read: model/endpoint normalization and validation are performed on temporary
    /// copies so this helper does not change persisted settings.
    /// </remarks>
    public static IReadOnlyList<ByokModel> GetValidModels(UserSettings settings)
    {
        var validEndpoints = GetValidEndpoints(settings);
        var list = new List<ByokModel>();
        foreach (var m in settings.ByokModels)
        {
            if (!m.IsEnabled) continue;
            var candidate = CloneModel(m);
            NormalizeModel(candidate);
            var endpoint = validEndpoints.FirstOrDefault(e => e.Id == candidate.EndpointId);
            if (endpoint is null) continue;
            if (ValidateModel(candidate, endpoint) is not null) continue;
            list.Add(WithProviderModelDefaults(m, endpoint));
        }
        return list;
    }

    /// <summary>All model entries (enabled or not) pointing to a specific endpoint id.</summary>
    public static IReadOnlyList<ByokModel> GetModelsForEndpoint(UserSettings settings, string endpointId)
        => settings.ByokModels
            .Where(m => string.Equals(m.EndpointId, endpointId, StringComparison.Ordinal))
            .ToList();

    internal static IReadOnlyList<ByokModel> GetSessionEndpointModels(UserSettings settings, string? endpointId)
    {
        if (endpointId is null || FindEndpoint(settings, endpointId) is not { IsEnabled: true } endpoint)
            return [];

        return settings.ByokModels
            .Where(model => model.IsEnabled && model.EndpointId == endpointId)
            .Select(NormalizeModelCopy)
            .Where(model => !string.IsNullOrWhiteSpace(model.Id) && !model.Id.Contains('/')
                && ValidateModel(model, endpoint) is null)
            .Select(model => WithProviderModelDefaults(model, endpoint))
            .DistinctBy(model => model.Id, StringComparer.Ordinal)
            .OrderBy(model => model.Id, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Builds the full multi-provider catalog across every enabled, valid BYOK endpoint so a
    /// single Copilot session can switch models across endpoints without teardown or replay.
    /// Failures on unselected endpoints are skipped; the selected endpoint's error reaches the caller.
    /// </summary>
    internal static async Task<ByokSessionCatalog> BuildSessionCatalogAsync(
        UserSettings settings,
        ISecureKeyStore? keyStore = null,
        string? activeModelToken = null,
        string? activeContextTier = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        TryParseModelToken(activeModelToken, out var activeModelEntryId);

        // Account settings can change on the UI thread while credentials are being read.
        var endpoints = settings.ByokEndpoints
            .Where(static e => e.IsEnabled && !string.IsNullOrWhiteSpace(e.Id))
            .OrderBy(static e => e.Id, StringComparer.Ordinal)
            .Select(e => (Endpoint: e, Models: GetSessionEndpointModels(settings, e.Id)))
            .Where(static entry => entry.Models.Count > 0)
            .Select(static entry => (Endpoint: CloneEndpoint(entry.Endpoint), entry.Models))
            .ToArray();

        var providers = new List<NamedProviderConfig>();
        var models = new List<ProviderModelConfig>();
        var registeredModels = new List<ByokModel>();
        var seenProviders = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (endpoint, endpointModels) in endpoints)
        {
            ct.ThrowIfCancellationRequested();
            var providerName = GetSessionProviderName(endpoint.Id);
            if (!seenProviders.Add(providerName))
                continue;

            ProviderConfig providerConfig;
            try
            {
                providerConfig = await BuildProviderConfigAsync(endpoint, keyStore: keyStore, ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is (InvalidOperationException or TimeoutException or ArgumentException)
                                       && !endpointModels.Any(model => model.Id == activeModelEntryId))
            {
                Trace.TraceWarning("[BYOK] Could not register endpoint {0} ({1}).", endpoint.Id, ex.GetType().Name);
                continue;
            }

            if (!HasValidByokUrl(providerConfig))
                continue;

            providers.Add(SessionConfigBuilder.CreateNamedProvider(providerConfig, providerName));

            foreach (var model in endpointModels)
            {
                var isActive = activeModelEntryId is not null
                    && string.Equals(model.Id, activeModelEntryId, StringComparison.Ordinal);
                var capabilities = BuildModelCapabilitiesOverride(model, isActive ? activeContextTier : null);
                var contextWindow = SessionConfigBuilder.ResolveMaxContextWindowTokens(capabilities);
                var maxOutputTokens = NormalizePositiveTokenLimit(model.MaxOutputTokens);
                models.Add(new ProviderModelConfig
                {
                    Provider = providerName,
                    Id = model.Id,
                    ModelId = model.ModelId,
                    WireModel = model.ModelId,
                    Name = model.DisplayName,
                    MaxPromptTokens = SessionConfigBuilder.ResolveEffectiveMaxPromptTokens(
                        NormalizePositiveTokenLimit(model.MaxPromptTokens), contextWindow, maxOutputTokens),
                    MaxContextWindowTokens = contextWindow,
                    MaxOutputTokens = maxOutputTokens,
                    Capabilities = capabilities
                });
                registeredModels.Add(model);
            }
        }

        return providers.Count == 0
            ? ByokSessionCatalog.Empty
            : new ByokSessionCatalog(providers, models, registeredModels);
    }

    /// <summary>
    /// Resolves a subagent model request to its registered BYOK session ID.
    /// Explicit <c>byok:{id}</c> tokens always resolve. Bare aliases must be unique and must not
    /// conflict with the Copilot catalog. Without that catalog, only BYOK-only sessions allow them.
    /// </summary>
    internal static string? ResolveSubagentModel(
        IReadOnlyList<ByokModel> registeredModels,
        string? requested,
        bool allowBareAliases = true,
        IReadOnlySet<string>? copilotModelNames = null)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return null;

        var name = requested.Trim();
        if (TryParseSessionModelId(name, out _, out _))
            return null;

        if (TryParseModelToken(name, out var entryId))
            return registeredModels.FirstOrDefault(model => model.Id == entryId) is { } tokenMatch
                ? GetSessionModelId(tokenMatch)
                : null;

        if (copilotModelNames?.Contains(name) ?? !allowBareAliases)
            return null;

        var matches = registeredModels.Where(model =>
            string.Equals(model.ModelId, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length == 0)
            matches = registeredModels.Where(model =>
                string.Equals(model.DisplayName, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();

        return matches is [var match] ? GetSessionModelId(match) : null;
    }

    /// <summary>
    /// Builds a <see cref="ProviderConfig"/> from an endpoint. <c>ModelId</c> and
    /// <c>WireModel</c> are intentionally NOT set — callers supply the actual model id via
    /// <see cref="TryBuildProviderConfig"/>, which routes it to
    /// <c>CreateSessionOptions.Model</c> via SDK fallback.
    /// When <paramref name="model"/> is supplied, its advanced token limits
    /// (<see cref="ByokModel.MaxOutputTokens"/>, <see cref="ByokModel.MaxPromptTokens"/>) are
    /// copied onto the resulting <c>ProviderConfig</c> so the SDK forwards them to the provider.
    /// <c>null</c> limits are left unset, preserving the provider/SDK default behavior.
    /// </summary>
    public static ProviderConfig BuildProviderConfig(ByokEndpoint endpoint, ByokModel? model = null, ISecureKeyStore? keyStore = null)
        => BuildProviderConfigAsync(endpoint, model, keyStore).GetAwaiter().GetResult();

    internal static async Task<ProviderConfig> BuildProviderConfigAsync(
        ByokEndpoint endpoint, ByokModel? model = null, ISecureKeyStore? keyStore = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        NormalizeEndpoint(endpoint);
        var validationError = ValidateEndpoint(endpoint);
        if (validationError is not null)
            throw new InvalidOperationException(string.Format(Loc.Byok_EndpointConfigurationInvalid, validationError));

        if (IsChatGptEndpoint(endpoint))
        {
            // The plan's renewable token stays inside Lumi: sessions reach ChatGPT through the bridge.
            if (endpoint.CredentialExpiresAt is { } signInExpiry && signInExpiry <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException(Lumi.Localization.Loc.Get("ChatGpt_SignInExpired"));
            var bridged = ChatGptPlanBridge.Shared.CreateProviderConfig(endpoint, keyStore);
            bridged.MaxPromptTokens = model is null ? null : NormalizePositiveTokenLimit(model.MaxPromptTokens);
            return bridged;
        }

        // Resolve the API key ONCE and reuse it everywhere. This matters for correctness, not
        // just perf: a ${apiKey} header placeholder must resolve to the EXACT same value as
        // pc.ApiKey (the SDK sends the latter as 'Authorization: Bearer'). Resolving twice would
        // re-read the environment and could, in principle, race if the env var changed between
        // the two calls — leaving the Authorization header and the api-key header disagreeing.
        var identity = endpoint.FoundryIdentity is not null ? FoundryEntraCredential.For(endpoint) : null;

        // Coerce the model's advanced limits through the same normalizer so a stray <=0 value
        // (e.g. from a hand-edited data.json) never reaches the SDK as an invalid cap.
        var maxOutputTokens = model is null ? null : NormalizePositiveTokenLimit(model.MaxOutputTokens);
        var maxPromptTokens = model is null ? null : NormalizePositiveTokenLimit(model.MaxPromptTokens);
        var resolvedKey = identity is null ? await ResolveApiKeyAsync(endpoint, keyStore, ct).ConfigureAwait(false) : null;

        var pc = new ProviderConfig
        {
            Type = string.IsNullOrWhiteSpace(endpoint.ProviderType) ? "openai" : endpoint.ProviderType,
            BaseUrl = endpoint.BaseUrl,
            ApiKey = resolvedKey,
            BearerTokenProvider = identity is null ? null : identity.GetProviderTokenAsync,
            // Token limits: null = inherit provider/SDK default (no cap sent). Verified to reach
            // the provider via ProviderConfig.MaxPromptTokens / MaxOutputTokens (SDK 1.0.1).
            MaxOutputTokens = maxOutputTokens,
            MaxPromptTokens = maxPromptTokens,
        };

        // WireApi only applies to openai/azure providers (valid values: "completions", "responses").
        // Anthropic uses its native Messages API; setting WireApi would be ignored.
        // Default to "completions" when the user hasn't explicitly set a value.
        if (pc.Type != "anthropic")
        {
            var wire = string.IsNullOrWhiteSpace(endpoint.WireApi) ? "completions" : endpoint.WireApi;
            pc.WireApi = wire;
        }

        if (endpoint.ProviderType == "azure" && !string.IsNullOrWhiteSpace(endpoint.AzureApiVersion))
        {
            pc.Azure = new AzureOptions { ApiVersion = endpoint.AzureApiVersion };
        }

        // Copy the user-configured custom headers.
        //
        // Header values support dynamic placeholders:
        //   ${apiKey} / ${byok.apiKey}   -> endpoint API key resolved via ApiKeyMode
        //   ${env:MY_VAR_NAME}           -> process environment variable value
        //
        // Unresolved dynamic placeholders are skipped (instead of being sent literally).
        if (identity is null && endpoint.Headers is { Count: > 0 })
        {
            var resolvedHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, rawValue) in endpoint.Headers)
            {
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                if (!TryResolveHeaderValue(rawValue, resolvedKey, out var resolvedValue))
                    continue;

                resolvedHeaders[name] = resolvedValue;
            }

            if (resolvedHeaders.Count > 0)
                pc.Headers = resolvedHeaders;
        }

        return pc;
    }

    /// <summary>
    /// Resolves a single header value, applying dynamic placeholders. <paramref name="resolvedKey"/>
    /// is the already-resolved endpoint API key (computed once by the caller) so a header using
    /// <c>${apiKey}</c> is guaranteed to match the <c>Authorization: Bearer</c> key the SDK sends.
    /// </summary>
    internal static bool TryResolveHeaderValue(string rawValue, string? resolvedKey, out string resolvedValue)
    {
        var value = rawValue ?? string.Empty;
        var trimmed = value.Trim();

        if (trimmed.Equals(ApiKeyHeaderToken, StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals(ApiKeyHeaderTokenLegacy, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(resolvedKey))
            {
                resolvedValue = string.Empty;
                return false;
            }

            resolvedValue = resolvedKey;
            return true;
        }

        if (trimmed.StartsWith("${env:", StringComparison.OrdinalIgnoreCase)
            && trimmed.EndsWith('}'))
        {
            var envName = trimmed[6..^1].Trim();
            if (string.IsNullOrWhiteSpace(envName))
            {
                resolvedValue = string.Empty;
                return false;
            }

            var envValue = Environment.GetEnvironmentVariable(envName);
            if (string.IsNullOrEmpty(envValue))
            {
                resolvedValue = string.Empty;
                return false;
            }

            resolvedValue = envValue;
            return true;
        }

        resolvedValue = value;
        return true;
    }

    internal static ByokEndpoint CloneEndpoint(ByokEndpoint endpoint)
        => new()
        {
            Id = endpoint.Id,
            ConnectionProviderId = endpoint.ConnectionProviderId,
            CredentialExpiresAt = endpoint.CredentialExpiresAt,
            Account = endpoint.Account?.Clone(),
            FoundryIdentity = endpoint.FoundryIdentity,
            Name = endpoint.Name,
            ProviderType = endpoint.ProviderType,
            BaseUrl = endpoint.BaseUrl,
            WireApi = endpoint.WireApi,
            AzureApiVersion = endpoint.AzureApiVersion,
            IsEnabled = endpoint.IsEnabled,
            ApiKeyMode = endpoint.ApiKeyMode,
            ApiKeyEnvVar = endpoint.ApiKeyEnvVar,
            ApiKey = endpoint.ApiKey,
            Headers = endpoint.Headers is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(endpoint.Headers, StringComparer.OrdinalIgnoreCase),
        };

    private static ByokModel CloneModel(ByokModel model)
        => new()
        {
            Id = model.Id,
            EndpointId = model.EndpointId,
            ModelId = model.ModelId,
            DisplayName = model.DisplayName,
            IsEnabled = model.IsEnabled,
            SupportsReasoningEffort = model.SupportsReasoningEffort,
            SupportsVision = model.SupportsVision,
            SupportsVisionOverride = model.SupportsVisionOverride,
            PromptDetail = model.PromptDetail,
            ReasoningEffortDisabled = model.ReasoningEffortDisabled,
            SupportedReasoningEfforts = model.SupportedReasoningEfforts?.ToList() ?? [],
            DefaultReasoningEffort = model.DefaultReasoningEffort,
            DefaultContextWindowTokens = model.DefaultContextWindowTokens,
            LongContextWindowTokens = model.LongContextWindowTokens,
            MaxOutputTokens = model.MaxOutputTokens,
            MaxPromptTokens = model.MaxPromptTokens,
            MaxRequestsPerMinute = model.MaxRequestsPerMinute,
        };

    internal static ByokModel WithProviderModelDefaults(ByokModel model, ByokEndpoint? endpoint)
    {
        var effective = WithFoundryModelDefaults(model, endpoint);
        // The user's choice wins over the catalog's answer. Saved ChatGPT plan models from before
        // input_modalities discovery still accept images.
        var supportsVision = effective.SupportsVisionOverride ?? effective.SupportsVision
            ?? (IsChatGptEndpoint(endpoint) ? true : null);
        if (effective.SupportsVision != supportsVision)
        {
            effective = CloneModel(effective);
            effective.SupportsVision = supportsVision;
        }
        return effective;
    }

    internal static ByokModel WithFoundryModelDefaults(ByokModel model, ByokEndpoint? endpoint)
    {
        if (endpoint is not { ConnectionProviderId: "foundry", WireApi: "responses" }
            || !ProviderCatalog.IsFoundryAstra62(model.ModelId.Trim()))
            return model;

        var efforts = !model.ReasoningEffortDisabled && model.SupportedReasoningEfforts is not { Count: > 0 }
            ? ProviderCatalog.GetFoundryReasoningEfforts(model.ModelId.Trim(), endpoint.WireApi)
            : null;

        // These are input budgets: stay in short-context pricing by default, or allow the
        // full documented input limit while leaving the model's output budget available.
        const int shortContext = 272_000;
        const int longContext = 922_000;
        var defaultTokens = model.DefaultContextWindowTokens ?? shortContext;
        var longTokens = model.LongContextWindowTokens ?? (defaultTokens < longContext ? (int?)longContext : null);
        if (efforts is null && defaultTokens == model.DefaultContextWindowTokens && longTokens == model.LongContextWindowTokens)
            return model;

        var effective = CloneModel(model);
        if (efforts is not null)
        {
            effective.SupportsReasoningEffort = true;
            effective.SupportedReasoningEfforts = efforts.ToList();
        }
        effective.DefaultContextWindowTokens = defaultTokens;
        effective.LongContextWindowTokens = longTokens;
        return effective;
    }

    internal static ByokModel NormalizeModelCopy(ByokModel model)
    {
        var copy = CloneModel(model);
        NormalizeModel(copy);
        return copy;
    }

    public static Microsoft.Copilot.Rpc.ModelCapabilitiesOverride? BuildModelCapabilitiesOverride(
        ByokModel? model,
        string? contextTier)
    {
        if (model is null)
            return null;

        var normalized = NormalizeModelCopy(model);
        var maxContextWindowTokens = string.Equals(
                contextTier,
                ModelContextWindowTiers.LongContext,
                StringComparison.OrdinalIgnoreCase)
            ? normalized.LongContextWindowTokens
            : normalized.DefaultContextWindowTokens;
        // Vision's false is sent too: when it is left out, the runtime decides from its own list of models.
        var supports = normalized.SupportsReasoningEffort || normalized.SupportsVision is not null
            ? new Microsoft.Copilot.Rpc.ModelCapabilitiesOverrideSupports
            {
                ReasoningEffort = normalized.SupportsReasoningEffort ? true : null,
                Vision = normalized.SupportsVision
            }
            : null;
        var limits = maxContextWindowTokens is > 0
            ? new Microsoft.Copilot.Rpc.ModelCapabilitiesOverrideLimits
            {
                MaxContextWindowTokens = maxContextWindowTokens
            }
            : null;

        return supports is null && limits is null
            ? null
            : new Microsoft.Copilot.Rpc.ModelCapabilitiesOverride
            {
                Supports = supports,
                Limits = limits
            };
    }

    /// <summary>Finds configured BYOK token limits that conflict with declared context windows.</summary>
    public static IReadOnlyList<ByokTokenLimitWarning> GetTokenLimitWarnings(ByokModel? model)
    {
        if (model is null)
            return [];

        var normalized = NormalizeModelCopy(model);
        var warnings = new List<ByokTokenLimitWarning>();

        if (normalized.DefaultContextWindowTokens is int defaultWindow
            && normalized.LongContextWindowTokens is int longWindow
            && longWindow < defaultWindow)
        {
            warnings.Add(new(ByokTokenLimitWarningKind.LongContextWindowBelowDefault));
        }

        long? configuredTokenBudget = null;
        if (normalized.MaxPromptTokens is int maxPromptTokens
            && normalized.MaxOutputTokens is int maxOutputTokens)
        {
            configuredTokenBudget = (long)maxPromptTokens + maxOutputTokens;
        }
        else if (normalized.MaxPromptTokens is int promptTokens)
        {
            configuredTokenBudget = promptTokens;
        }
        else if (normalized.MaxOutputTokens is int outputTokens)
        {
            configuredTokenBudget = outputTokens;
        }

        if (configuredTokenBudget is not long tokenBudget)
            return warnings;

        AddContextWindowWarning(ModelContextWindowTiers.Default, normalized.DefaultContextWindowTokens);
        AddContextWindowWarning(ModelContextWindowTiers.LongContext, normalized.LongContextWindowTokens);
        return warnings;

        void AddContextWindowWarning(string tier, int? contextWindowTokens)
        {
            if (contextWindowTokens is not int contextWindow || tokenBudget <= contextWindow)
                return;

            warnings.Add(new(
                ByokTokenLimitWarningKind.TokenBudgetExceedsContextWindow,
                tier,
                tokenBudget,
                contextWindow));
        }
    }

    internal static string? BuildSessionProviderSignature(
        NamedProviderConfig? provider,
        ProviderModelConfig? model)
    {
        if (provider is null)
            return null;

        var headers = provider.Headers is null
            ? ""
            : string.Join("&",
                provider.Headers
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => $"{kv.Key}={HashOpaqueSecret(kv.Value)}"));
        var signature = string.Join(
            "|",
            provider.Name,
            provider.Type?.Trim() ?? "",
            provider.BaseUrl?.Trim() ?? "",
            provider.WireApi?.Trim() ?? "",
            HashOpaqueSecret(provider.ApiKey),
            BearerSignature(provider.BearerToken, provider.BearerTokenProvider),
            provider.Azure?.ApiVersion?.Trim() ?? "",
            headers,
            model?.Id,
            model?.ModelId,
            model?.WireModel,
            $"out={model?.MaxOutputTokens?.ToString() ?? ""}",
            $"in={model?.MaxPromptTokens?.ToString() ?? ""}",
            $"context={model?.MaxContextWindowTokens?.ToString() ?? ""}",
            $"cap-context={model?.Capabilities?.Limits?.MaxContextWindowTokens?.ToString() ?? ""}",
            $"cap-output={model?.Capabilities?.Limits?.MaxOutputTokens?.ToString() ?? ""}",
            $"vision={model?.Capabilities?.Supports?.Vision}",
            $"reasoning={model?.Capabilities?.Supports?.ReasoningEffort == true}");
        return signature;
    }

    /// <summary>
    /// Resolves a selected model token to its model entry + endpoint + the wire model id
    /// to pass to the SDK. Returns <c>false</c> (and null outputs) when:
    /// <list type="bullet">
    ///   <item>the token is non-BYOK,</item>
    ///   <item>the token references a missing model,</item>
    ///   <item>the model is disabled,</item>
    ///   <item>the model points at a missing / disabled / invalid endpoint.</item>
    /// </list>
    /// Callers must NOT fall back to Copilot silently on stale tokens — surface a BYOK error.
    /// </summary>
    public static bool TryResolveModel(
        UserSettings settings,
        string? selectedModel,
        out ByokModel? model,
        out ByokEndpoint? endpoint,
        out string? actualModelId)
    {
        model = null;
        endpoint = null;
        actualModelId = null;

        if (!TryParseModelToken(selectedModel, out var modelEntryId) || modelEntryId is null)
            return false;

        var foundModel = FindModel(settings, modelEntryId);
        if (foundModel is null || !foundModel.IsEnabled)
            return false;

        NormalizeModel(foundModel);

        var foundEndpoint = FindEndpoint(settings, foundModel.EndpointId);
        if (foundEndpoint is null || !foundEndpoint.IsEnabled)
            return false;

        NormalizeEndpoint(foundEndpoint);
        if (ValidateEndpoint(foundEndpoint) is not null)
            return false;

        if (ValidateModel(foundModel, foundEndpoint) is not null)
            return false;

        model = WithProviderModelDefaults(foundModel, foundEndpoint);
        endpoint = foundEndpoint;
        actualModelId = foundModel.ModelId;
        return true;
    }

    /// <summary>Returns true when an SDK-reported model id matches the selected BYOK model's wire or session id.</summary>
    public static bool MatchesWireModelId(
        UserSettings settings,
        string? selectedModel,
        string? reportedModelId)
    {
        if (string.IsNullOrWhiteSpace(reportedModelId)
            || !TryResolveModel(settings, selectedModel, out var model, out _, out var wireModelId))
            return false;

        return string.Equals(wireModelId, reportedModelId, StringComparison.Ordinal)
            || string.Equals(GetSessionModelId(model!), reportedModelId, StringComparison.Ordinal)
            || string.Equals(SessionProviderName + "/" + model!.Id, reportedModelId, StringComparison.Ordinal);
    }

    /// <summary>
    /// Entry point for session construction: resolves the selected model to a
    /// <see cref="ProviderConfig"/> and the wire model id to pass to
    /// <c>CreateSessionOptions.Model</c>. Returns <c>null</c> for non-BYOK tokens (caller should
    /// use the regular non-BYOK session build path) or stale BYOK tokens (caller must
    /// surface a BYOK error and not fall back silently).
    /// </summary>
    public static ProviderConfig? TryBuildProviderConfig(
        UserSettings settings,
        string? selectedModel,
        out string? actualModelId,
        ISecureKeyStore? keyStore = null)
    {
        actualModelId = null;

        if (!TryResolveModel(settings, selectedModel, out var model, out var endpoint, out actualModelId))
            return null;

        // TryResolveModel guarantees model != null and endpoint != null when it returns true.
        // Pass the model so its advanced token limits (MaxOutputTokens/MaxPromptTokens) are
        // copied onto the ProviderConfig and forwarded to the provider by the SDK.
        return BuildProviderConfig(endpoint!, model, keyStore);
    }

    /// <summary>
    /// Pure metadata lookup from picker selection token to BYOK model + endpoint (or Copilot wire ID).
    /// Performs no credential-store I/O and starts no bridges; call
    /// <see cref="SessionModelRoute.BuildProviderConfigAsync"/> only when creating a standalone provider config.
    /// </summary>
    public static SessionModelRoute ResolveSessionModelRoute(
        UserSettings settings,
        string? selectedModel)
    {
        if (IsByokModel(selectedModel))
        {
            if (!TryResolveModel(settings, selectedModel, out var model, out var endpoint, out var wireModelId))
                return new(selectedModel, null, null, null, IsInvalidByok: true);

            return new(
                BuildModelToken(model!),
                wireModelId,
                model,
                endpoint,
                IsInvalidByok: false);
        }

        return new(selectedModel, CopilotModelCatalog.GetWireModelId(selectedModel), null, null, IsInvalidByok: false);
    }

    /// <summary>
    /// True when <paramref name="provider"/> carries a usable BYOK endpoint — i.e. it is set
    /// AND has a non-empty <c>BaseUrl</c>. This is the authoritative "is this a BYOK request?"
    /// check used by the non-BYOK block, rather than relying on the <c>byok:</c> token prefix.
    /// </summary>
    public static bool HasValidByokUrl(Microsoft.Copilot.ProviderConfig? provider)
        => provider is not null
           && !string.IsNullOrWhiteSpace(provider.BaseUrl);

    /// <summary>
    /// Lightweight local validation for the UI's "Test" button — does not perform an HTTP
    /// request (avoids token charges). Returns <c>null</c> when the endpoint passes local
    /// validation, otherwise a human-readable error message describing the first issue found.
    /// </summary>
    /// <param name="endpoint">The endpoint to test.</param>
    /// <param name="keyStore">
    /// Optional OS credential store. Required for <see cref="ByokApiKeyMode.CredentialStore"/>
    /// to be recognized as a valid key source; when <c>null</c> (or unsupported) that mode
    /// degrades to environment variables, mirroring <see cref="ResolveApiKey"/>.
    /// </param>
    public static string? TestEndpoint(ByokEndpoint endpoint, ISecureKeyStore? keyStore = null)
    {
        NormalizeEndpoint(endpoint);
        var baseError = ValidateEndpoint(endpoint);
        if (baseError is not null) return baseError;

        // (Azure AI Foundry detection intentionally has no special test branch here: the SDK
        // already sends 'Authorization: Bearer', and Lumi does NOT auto-inject an 'api-key'
        // header. Foundry auth is configured explicitly via endpoint Headers with ${apiKey}.)

        switch (endpoint.ApiKeyMode)
        {
            case ByokApiKeyMode.None:
                // No key to verify — assume OK.
                return null;

            case ByokApiKeyMode.CredentialStore:
                if (keyStore is { IsSupported: true })
                {
                    var storedKey = Task.Run(() => keyStore.GetAsync(SecureKeyStoreFactory.EndpointKey(endpoint.Id)))
                        .GetAwaiter().GetResult();
                    if (!string.IsNullOrEmpty(storedKey))
                        return null;
                }

                return ResolveEnvVarError(endpoint);

            case ByokApiKeyMode.Stored:
                if (!string.IsNullOrWhiteSpace(endpoint.ApiKey))
                    return null;

                return ResolveEnvVarError(endpoint);

            case ByokApiKeyMode.EnvVar:
            default:
                return ResolveEnvVarError(endpoint);
        }
    }

    /// <summary>
    /// Shared env-var resolution + error message for the tail of <see cref="TestEndpoint"/>.
    /// Returns <c>null</c> when an env var resolves, otherwise a human-readable message naming
    /// the configured env var (if any) and the global fallback.
    /// </summary>
    private static string? ResolveEnvVarError(ByokEndpoint endpoint)
    {
        if (!string.IsNullOrWhiteSpace(endpoint.ApiKeyEnvVar))
        {
            var endpointEnvName = endpoint.ApiKeyEnvVar.Trim();
            var endpointEnvValue = Environment.GetEnvironmentVariable(endpointEnvName);
            if (!string.IsNullOrEmpty(endpointEnvValue))
                return null;

            var fallbackValue = Environment.GetEnvironmentVariable(FallbackApiKeyEnvVar);
            if (!string.IsNullOrEmpty(fallbackValue))
                return null;

            return $"API key not found. Set a stored API key, environment variable '{endpointEnvName}', or fallback '{FallbackApiKeyEnvVar}'.";
        }

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(FallbackApiKeyEnvVar)))
            return $"API key not found. Set a stored API key or fallback environment variable '{FallbackApiKeyEnvVar}'.";

        return null;
    }

    /// <summary>
    /// Computes a short, non-reversible hash of an opaque secret (API key, bearer token,
    /// or header value). Used by <see cref="BuildSessionProviderSignature"/> so lightweight
    /// helper signatures stay stable across key edits without exposing secrets.
    /// </summary>
    private static string BearerSignature(string? token, Func<ProviderTokenArgs, Task<string>>? callback)
        => callback?.Target is FoundryEntraCredential foundry
            ? "foundry:" + HashOpaqueSecret(foundry.RoutingIdentity)
            : callback is null ? HashOpaqueSecret(token) : "bearer-callback";

    private static string HashOpaqueSecret(string? secret)
    {
        if (string.IsNullOrEmpty(secret)) return "";
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
    }
}