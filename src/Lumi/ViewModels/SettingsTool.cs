using System.Globalization;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Views.Settings;

namespace Lumi.ViewModels;

internal static class SettingsTool
{
    // An explicit allowlist: neither profile serialization nor new settings should expose secrets
    // or let a chat change its own permissions. Choices come from the same pickers as Settings.
    private sealed record Setting(
        string Section, string Key, Func<UserSettings, string> Read,
        Func<SettingsViewModel, IEnumerable<string>> Choices, Action<SettingsViewModel, string> Apply,
        bool Restart = false, string? Aliases = null);

    private static Setting Toggle(string section, string key, Func<UserSettings, bool> read,
        Action<SettingsViewModel, bool> apply, string? aliases = null, bool restart = false)
        => new(section, key, s => read(s) ? "true" : "false", _ => ["true", "false"],
            (vm, value) => apply(vm, value == "true"), restart, aliases);

    private static readonly Setting[] Settings =
    [
        new("General", "Language", s => s.Language, _ => Loc.AvailableLanguages.Select(l => l.Code),
            (vm, value) => vm.SelectedLanguage = vm.LanguageOptions.Single(l => l.EndsWith($"({value})", StringComparison.Ordinal)), Restart: true),
        Toggle("General", "NotificationsEnabled", s => s.NotificationsEnabled, (vm, v) => vm.NotificationsEnabled = v, "alerts notifications"),
        Toggle("General", "MinimizeToTray", s => s.MinimizeToTray, (vm, v) => vm.MinimizeToTray = v),
        new("Appearance", "Theme", s => s.FollowSystemTheme ? "system" : s.IsDarkTheme ? "dark" : "light",
            _ => ["light", "dark", "system"], (vm, v) => vm.SelectThemeCommand.Execute(v), Aliases: "light dark system mode"),
        new("Appearance", "AccentColor", s => s.AccentColor, vm => vm.AccentOptions.Select(o => o.Id),
            (vm, v) => vm.AccentColor = v, Aliases: "accent colour palette"),
        new("Appearance", "WindowMaterial", s => s.WindowMaterial, vm => vm.WindowMaterialOptions.Select(o => o.Id),
            (vm, v) => vm.WindowMaterial = v, Aliases: "glass transparency blur mica"),
        new("Appearance", "UiScalePercent", s => s.UiScalePercent.ToString(CultureInfo.InvariantCulture),
            _ => Enumerable.Range(0, UiScaleService.LevelCount).Select(i => UiScaleService.GetScalePercentAtLevelIndex(i).ToString(CultureInfo.InvariantCulture)),
            (vm, v) => vm.UiScalePercent = int.Parse(v, CultureInfo.InvariantCulture), Aliases: "interface scale font size text size zoom"),
        Toggle("Appearance", "IsCompactDensity", s => s.IsCompactDensity, (vm, v) => vm.IsCompactDensity = v, "spacing compact layout"),
        Toggle("Appearance", "ShowAmbientPresence", s => s.ShowAmbientPresence, (vm, v) => vm.ShowAmbientPresence = v, "ambient glow"),
        new("Appearance", "PresenceBrightness", s => s.PresenceBrightness, vm => vm.PresenceBrightnessOptions.Select(o => o.Id),
            (vm, v) => vm.PresenceBrightness = v, Aliases: "glow brightness"),
        Toggle("Appearance", "AnimatePresenceWhileWorking", s => s.AnimatePresenceWhileWorking, (vm, v) => vm.AnimatePresenceWhileWorking = v),
        Toggle("Appearance", "ShowAnimations", s => s.ShowAnimations, (vm, v) => vm.ShowAnimations = v, "motion animations", restart: true),
        Toggle("Chat", "SendWithEnter", s => s.SendWithEnter, (vm, v) => vm.SendWithEnter = v, "send key ctrl enter"),
        Toggle("Chat", "ShowTimestamps", s => s.ShowTimestamps, (vm, v) => vm.ShowTimestamps = v),
        Toggle("Chat", "ShowToolCalls", s => s.ShowToolCalls, (vm, v) => vm.ShowToolCalls = v),
        Toggle("Chat", "ShowReasoning", s => s.ShowReasoning, (vm, v) => vm.ShowReasoning = v, "thinking"),
        Toggle("Chat", "ExpandReasoningWhileStreaming", s => s.ExpandReasoningWhileStreaming, (vm, v) => vm.ExpandReasoningWhileStreaming = v),
        new("Chat", "ResponseDetail", s => s.ResponseDetail.ToString(), _ => Enum.GetNames<ResponseDetailLevel>(),
            (vm, v) => vm.ResponseDetail = Enum.Parse<ResponseDetailLevel>(v), Aliases: "verbosity reply length response length"),
        new("Chat", "PromptDetail", s => s.PromptDetail.ToString(), _ => Enum.GetNames<PromptDetailLevel>(),
            (vm, v) => vm.PromptDetail = Enum.Parse<PromptDetailLevel>(v), Aliases: "prompt tool detail minimal context local model"),
        new("Models", "PreferredModel", s => s.NewChatModel, vm => vm.AvailableDefaultModels, (vm, v) => vm.DefaultModel = v, Aliases: "default model"),
        new("Models", "BackgroundModel", s => s.BackgroundModel, vm => vm.AvailableBackgroundModels, (vm, v) => vm.BackgroundModel = v),
        Toggle("AI features", "AutoGenerateTitles", s => s.AutoGenerateTitles, (vm, v) => vm.AutoGenerateTitles = v),
        Toggle("AI features", "SuggestFollowUps", s => s.SuggestFollowUps, (vm, v) => vm.SuggestFollowUps = v, "follow up suggestions"),
        Toggle("AI features", "EnableDailyBriefs", s => s.EnableDailyBriefs, (vm, v) => vm.EnableDailyBriefs = v),
        Toggle("AI features", "EnableMemoryAutoSave", s => s.EnableMemoryAutoSave, (vm, v) => vm.EnableMemoryAutoSave = v, "automatic memories"),
        Toggle("AI features", "EnableMemoryAutoMaintenance", s => s.EnableMemoryAutoMaintenance, (vm, v) => vm.EnableMemoryAutoMaintenance = v),
    ];

    internal static async Task<string> RunAsync(UserSettings settings, IReadOnlyList<SettingsViewModel> windows,
        string action, string? key, string? value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = action?.Trim().ToLowerInvariant();
        key = key?.Trim() ?? "";
        if (operation is "list" or "search")
        {
            var filter = string.Concat(SettingsSearch.Words(key));
            var groups = Settings.Where(s => s.Key.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || SettingsSearch.Matches(key, [s.Section, s.Aliases])).GroupBy(s => s.Section);
            string Entry(Setting s) => filter.Length == 0 ? s.Key : $"{s.Key}={Describe(s.Read(settings))}";
            var result = string.Join("\n", groups.Select(g => $"{g.Key}: {string.Join(", ", g.Select(Entry))}"));
            return result.Length > 0 ? result : "No matching settings. Use list without a filter for all supported keys.";
        }
        if (operation is not ("get" or "set" or "reset"))
            return "Unknown settings action. Use list, search, get, set or reset.";
        var setting = Settings.FirstOrDefault(s => s.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (setting is null)
            return "An exact supported key is required. Use list to find it.";
        if (windows.Count == 0)
            return "Lumi Settings is unavailable. No change made.";

        var choices = setting.Choices(windows[0]).ToArray();
        string Options() => choices.Length == 0 ? "No choices currently available." : $"Choices: {string.Join(", ", choices.Select(Describe))}.";
        var current = setting.Read(settings);
        var defaultValue = setting.Key == nameof(UserSettings.PreferredModel) && settings.UseBYOKOnly
            ? ByokConfigHelper.GetValidModels(settings).Select(ByokConfigHelper.BuildModelToken).FirstOrDefault()
            : setting.Read(new UserSettings());
        var note = setting.Restart ? " Restart Lumi for changes to take effect." : "";
        if (operation == "get")
            return $"{setting.Key} = {Describe(current)}. Default: {(defaultValue is null ? "no usable account model" : Describe(defaultValue))}. {Options()}{note}";

        if (operation == "reset" && value is not null)
            return "Reset takes a key without a value. No change made.";
        if (operation == "reset" && defaultValue is null)
            return "No usable default model is configured for your own accounts. No change made.";
        var choice = operation == "reset" ? defaultValue
            : choices.FirstOrDefault(c => c.Equals(value?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (choice is null)
            return $"Invalid value for {setting.Key}. {Options()} No change made.";
        if (current == choice)
            return $"{setting.Key} is already {Describe(current)}.{note}";

        // Another window may have saved the current value and closed. Catch up the first
        // setter before relying on its change notification. The theme command does this itself.
        if (setting.Key != "Theme" && choices.Contains(current))
            setting.Apply(windows[0], current);
        foreach (var window in windows)
            setting.Apply(window, choice);
        var applied = setting.Read(settings);
        try
        {
            await Task.WhenAll(windows.Select(vm => vm.PendingSave));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{setting.Key} is {Describe(applied)} in memory, but Lumi could not save the change ({ex.GetType().Name}).";
        }
        return applied == choice
            ? $"{setting.Key}: {Describe(current)} -> {Describe(applied)}.{note}"
            : $"Could not apply the requested value. {setting.Key} = {Describe(applied)}.";

        string Describe(string token)
        {
            if (token.Length == 0)
                return "(automatic)";
            if (CopilotAccountSelection.IsQualified(token)
                && windows.FirstOrDefault()?.ModelOptions.FirstOrDefault(o => o.Id == token || o.SelectionAliases.Contains(token))
                    is { ProviderName: { Length: > 0 } provider } option)
                return $"{option.DisplayName} ({provider}) [{token}]";
            if (!ByokConfigHelper.TryParseModelToken(token, out var id) || id is null
                || ByokConfigHelper.FindModel(settings, id) is not { } model)
                return token;
            var endpoint = ByokConfigHelper.FindEndpoint(settings, model.EndpointId);
            var name = ModelOptionCatalog.GetByokDisplayName(model, endpoint);
            return endpoint is null ? $"{name} [{token}]" : $"{name} ({endpoint.Name}) [{token}]";
        }
    }
}
