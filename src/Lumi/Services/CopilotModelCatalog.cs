using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Copilot;
using Lumi.Localization;

namespace Lumi.Services;

internal static class CopilotModelCatalog
{
    // A picker selection, not a wire model ID. Persisting the tier in the existing model field
    // keeps desktop, phone, saved chats and AI-feature selections on the same native route.
    internal const string AutoTierPrefix = "auto:";

    internal static bool IsAutoTierSelection(string? selection)
        => CopilotAccountSelection.ModelOf(selection)?.StartsWith(AutoTierPrefix, StringComparison.Ordinal) == true;

    internal static bool IsAutoSelection(string? selection)
        => CopilotAccountSelection.ModelOf(selection) == "auto" || IsAutoTierSelection(selection);

    internal static string[] GetAutoTierSelections(IEnumerable<string> models)
        => models.Where(IsAutoTierSelection).Distinct(StringComparer.Ordinal).ToArray();

    private static string[] GetAutoTierSelections(string? selection, IEnumerable<string> models)
    {
        var account = CopilotAccountSelection.AccountOf(selection);
        return GetAutoTierSelections(models.Where(model => CopilotAccountSelection.AccountOf(model) == account));
    }

    // The family row's representative, not the provider's runtime default.
    internal static string? DefaultAutoTierSelection(IReadOnlyList<string> selections)
        => selections.FirstOrDefault(id => CopilotAccountSelection.ModelOf(id) == "auto:balance")
            ?? selections.FirstOrDefault();

    internal static string? FormatAutoTierLevel(string? selection)
        => CopilotAccountSelection.ModelOf(selection) switch
        {
            "auto:balance" => Loc.Get("Quality_Standard"),
            "auto:hydrafusion" => Loc.Quality_High,
            "auto:hydrafusion-max" => Loc.Quality_Max,
            { } id when IsAutoTierSelection(id) => id[AutoTierPrefix.Length..],
            _ => null
        };

    internal static string[]? GetAutoTierQualityLevels(
        string? selection, IEnumerable<string> models, bool includeDefaultAuto = true)
    {
        if (!IsAutoTierSelection(selection) && !(includeDefaultAuto && CopilotAccountSelection.ModelOf(selection) == "auto"))
            return null;
        var choices = GetAutoTierSelections(selection, models);
        return choices.Length == 0 ? null : choices.Select(id => FormatAutoTierLevel(id)!).ToArray();
    }

    internal static string? GetAutoTierQuality(
        string? selection, IEnumerable<string> models, bool includeDefaultAuto = true,
        string? defaultAutoTier = null)
    {
        if (GetAutoTierQualityLevels(selection, models, includeDefaultAuto) is null)
            return null;
        return FormatAutoTierLevel(CopilotAccountSelection.ModelOf(selection) == "auto"
            ? string.IsNullOrWhiteSpace(defaultAutoTier) ? null : AutoTierPrefix + defaultAutoTier
            : selection);
    }

    internal static string? ResolveAutoTierQuality(
        string? selection, string? quality, IEnumerable<string> models)
    {
        if (!IsAutoSelection(selection) || string.IsNullOrWhiteSpace(quality))
            return null;
        var canonical = quality.Trim().ToLowerInvariant() switch
        {
            "standard" => "auto:balance",
            "high" => "auto:hydrafusion",
            "max" => "auto:hydrafusion-max",
            _ => null
        };
        return GetAutoTierSelections(selection, models).FirstOrDefault(id =>
            CopilotAccountSelection.ModelOf(id) == canonical
            || string.Equals(FormatAutoTierLevel(id), quality, StringComparison.OrdinalIgnoreCase));
    }

    internal static AutoTier? GetAutoTier(string? selection)
        => CopilotAccountSelection.ModelOf(selection) is { } id && IsAutoTierSelection(id)
            ? new AutoTier(id[AutoTierPrefix.Length..]) : null;

    internal static string? GetWireModelId(string? selection, ProviderConfig? provider = null)
        => provider is null
            ? IsAutoTierSelection(selection) ? "auto" : CopilotAccountSelection.ModelOf(selection)
            : selection;

    internal static string? GetSessionModelSelection(string? model, AutoTier? autoTier)
    {
        if (IsAutoSelection(model) && autoTier is { } tier)
        {
            var selection = AutoTierPrefix + tier.Value;
            return CopilotAccountSelection.AccountOf(model) is { } account
                ? CopilotAccountSelection.For(account, selection)
                : selection;
        }
        return model?.StartsWith(ByokConfigHelper.SessionProviderName + "/", StringComparison.Ordinal) == true
            ? ByokConfigHelper.TokenPrefix + model[(ByokConfigHelper.SessionProviderName.Length + 1)..]
            : model;
    }

    internal static CapiSessionOptions? CreateCapiOptions(string? selection, ProviderConfig? provider = null)
        => provider is null && GetAutoTier(selection) is { } tier
            ? new CapiSessionOptions { AutoTier = tier }
            : null;

    internal static ModelCatalogSnapshot WithAccounts(ModelCatalogSnapshot primary,
        IReadOnlyList<CopilotAccountInfo> accounts, string? defaultAccountId,
        IEnumerable<(string AccountId, ModelCatalogSnapshot Catalog)> sources)
    {
        var models = primary.Models.ToList();
        var longContext = new HashSet<string>(primary.ContextWindows.LongContextModelIds, StringComparer.OrdinalIgnoreCase);
        var limits = new Dictionary<string, ModelContextWindowLimits>(primary.ContextWindows.Limits, StringComparer.OrdinalIgnoreCase);
        foreach (var (account, catalog) in sources)
        {
            foreach (var model in catalog.Models)
            {
                var id = CopilotAccountSelection.For(account, model.Id);
                models.Add(new ModelInfo
                {
                    Id = id,
                    Name = model.Name,
                    Capabilities = model.Capabilities,
                    Billing = model.Billing,
                    Policy = model.Policy,
                    SupportedReasoningEfforts = model.SupportedReasoningEfforts,
                    DefaultReasoningEffort = model.DefaultReasoningEffort
                });
                if (catalog.ContextWindows.LongContextModelIds.Contains(model.Id))
                    longContext.Add(id);
                if (catalog.ContextWindows.Limits.TryGetValue(model.Id, out var modelLimits))
                    limits[id] = modelLimits;
            }
        }

        return primary with
        {
            Models = models,
            ContextWindows = new(longContext, limits),
            Accounts = accounts,
            DefaultAccountId = defaultAccountId
        };
    }

#pragma warning disable GHCP001 // Read the native account-bound catalog, including its advertised Auto tiers.
    internal static ModelCatalogSnapshot BuildSnapshot(Microsoft.Copilot.Rpc.ModelList catalog)
    {
        var longContextModelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var limits = new Dictionary<string, ModelContextWindowLimits>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in catalog.Models)
        {
            if (string.IsNullOrWhiteSpace(model.Id))
                continue;

            var tokenPrices = model.Billing?.TokenPrices;
            var defaultContextMax = NormalizeContextMax(model.Capabilities?.Limits?.MaxContextWindowTokens);
            var longPromptMax = NormalizeContextMax(tokenPrices?.LongContext?.MaxPromptTokens);
            var maxOutputTokens = NormalizeContextMax(model.Capabilities?.Limits?.MaxOutputTokens);
            var longContextMax = longPromptMax > 0 ? longPromptMax + maxOutputTokens : 0;
            if (longContextMax > 0)
                longContextModelIds.Add(model.Id);
            if (defaultContextMax > 0 || longContextMax > 0)
                limits[model.Id] = new(defaultContextMax, longContextMax > 0 ? longContextMax : null);
        }

        return new(BuildModels(catalog), new(longContextModelIds, limits), catalog.Auto?.DefaultTier, BuildImageModel(catalog));
    }

    /// <summary>The image model Copilot's native tool uses: the account's default available one, if any.</summary>
    internal static CopilotImageModel? BuildImageModel(Microsoft.Copilot.Rpc.ModelList catalog)
        => catalog.ImageModels?
            .Where(static model => model.Availability == Microsoft.Copilot.Rpc.ImageToolModelAvailability.Available
                && !string.IsNullOrWhiteSpace(model.Id))
            .OrderByDescending(static model => model.IsDefault == true)
            .Select(static model => new CopilotImageModel(model.Id, string.IsNullOrWhiteSpace(model.Name) ? model.Id : model.Name))
            .FirstOrDefault();

    internal static List<ModelInfo> BuildModels(Microsoft.Copilot.Rpc.ModelList catalog)
    {
        // The SDK's flat and native model types share the wire schema. Preserve all flat metadata
        // without calling ListModelsAsync, whose internal cache survives a picker refresh.
        var models = JsonSerializer.SerializeToElement(catalog.Models, CopilotCatalogJsonContext.Default.NativeModels)
            .Deserialize(CopilotPickerJsonContext.Default.PickerModels)
            ?? throw new JsonException("The Copilot runtime returned an invalid model catalog.");
        var tiers = catalog.Auto?.Tiers
            .Where(tier => tier.Status.Enabled && tier.Status.PickerVisible != false
                && !string.IsNullOrWhiteSpace(tier.Id))
            .DistinctBy(tier => tier.Id, StringComparer.Ordinal)
            .Select(tier => new ModelInfo
            {
                Id = AutoTierPrefix + tier.Id,
                Name = tier.FusionTier is not null
                    ? $"Copilot Fusion {tier.DisplayName}"
                    : $"Auto {tier.DisplayName}",
                Capabilities = new ModelCapabilities
                {
                    Limits = new Microsoft.Copilot.Rpc.ModelCapabilitiesLimits { MaxContextWindowTokens = 0 }
                }
            })
            .ToList();
        if (tiers is { Count: > 0 })
        {
            var autoIndex = models.FindIndex(model => model.Id == "auto");
            models.InsertRange(autoIndex < 0 ? 0 : autoIndex + 1, tiers);
        }

        return models;
    }
#pragma warning restore GHCP001

    private static long NormalizeContextMax(double? tokens)
        => tokens is null || double.IsNaN(tokens.Value) || double.IsInfinity(tokens.Value) || tokens.Value <= 0
            ? 0
            : (long)Math.Round(tokens.Value);

    internal static string? FormatAutoTierName(string? selection, string? advertisedName = null)
    {
        if (!IsAutoTierSelection(selection))
            return null;

        var tier = CopilotAccountSelection.ModelOf(selection)![AutoTierPrefix.Length..];
        return tier switch
        {
            "balance" => Loc.Get("ModelPicker_FusionStandard"),
            "hydrafusion" => Loc.Get("ModelPicker_FusionHigh"),
            "hydrafusion-max" => Loc.Get("ModelPicker_FusionMax"),
            _ => advertisedName ?? string.Format(Loc.Get("ModelPicker_AutoTier"), tier)
        };
    }
}

#pragma warning disable GHCP001
[JsonSerializable(typeof(IList<Microsoft.Copilot.Rpc.Model>), TypeInfoPropertyName = "NativeModels")]
internal partial class CopilotCatalogJsonContext : JsonSerializerContext;
#pragma warning restore GHCP001

[JsonSerializable(typeof(List<ModelInfo>), TypeInfoPropertyName = "PickerModels")]
internal partial class CopilotPickerJsonContext : JsonSerializerContext;
