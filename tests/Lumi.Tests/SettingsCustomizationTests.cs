using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Appearance;
using Lumi.ViewModels;
using Lumi.Views;
using Lumi.Views.Settings;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class SettingsCustomizationTests
{
    private static SettingsViewModel CreateViewModel(DataStore dataStore)
        => new(
            dataStore,
            TestCopilot.Shared,
            new BrowserService(),
            new UpdateService(),
            new FakeSecureKeyStore());

    [Fact]
    public async Task SettingsTool_OnlyDisclosesRequestedPreferencesAndUsesLiveSettings()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var data = new AppData();
            data.Settings.GlobalCustomInstructions = "private instructions";
            data.Settings.PreferredModel = "fixture-model";
            var store = new DataStore(data);
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry);
            MainViewModel Window() => new(store, TestCopilot.Shared, new UpdateService(),
                chatSessionStore: sessions, chatSurfaceRegistry: registry, startBackgroundJobs: false);
            using var first = Window();
            using var second = Window();
            var tool = Assert.Single(ChatViewModelAgentRoutingTests.InvokeBuildCustomTools(first.ChatVM,
                new LumiAgent { ToolNames = ["manage_settings"] }));
            async Task<string> Run(string action, string? key = null, string? value = null)
            {
                var result = await tool.InvokeAsync(new() { ["action"] = action, ["key"] = key, ["value"] = value });
                return Assert.IsType<System.Text.Json.JsonElement>(result).GetString()!;
            }

            var index = await Run("list");
            Assert.Contains("PreferredModel", index);
            Assert.DoesNotContain("fixture-model", index);
            Assert.DoesNotContain("Byok", index);
            Assert.DoesNotContain("private instructions", await Run("get", "GlobalCustomInstructions"));
            Assert.DoesNotContain("PreferredModel", await Run("list", "appearance"));
            Assert.Contains("ShowToolCalls=true", await Run("list", "tool calls"));
            Assert.Contains("UiScalePercent=", await Run("search", "font size"));
            Assert.Contains("SuggestFollowUps=", await Run("list", "follow-up suggestions"));
            Assert.Contains("supported key", await Run("reset", "font size"));
            Assert.Contains("ocean", await Run("get", "AccentColor"));
            Assert.Contains("Invalid value", await Run("set", "AccentColor", "invented"));
            Assert.Contains("Invalid value", await Run("set", "PreferredModel", "made-up"));
            Assert.Equal("fixture-model", data.Settings.PreferredModel);
            Assert.Contains("supported key", await Run("set", "DefaultApprovalMode", "FullAccess"));
            Assert.Contains("Invalid value", await Run("set", "SendWithEnter", "maybe"));
            Assert.True(data.Settings.SendWithEnter);

            Assert.Contains("true -> false", await Run("set", "sendWithEnter", "false"));
            Assert.False(data.Settings.SendWithEnter);
            Assert.False(first.SettingsVM.SendWithEnter);
            Assert.False(second.SettingsVM.SendWithEnter);
            Assert.False(second.ChatVM.SendWithEnter);
            Assert.Contains("false -> true", await Run("reset", "SendWithEnter"));
            Assert.True(second.ChatVM.SendWithEnter);
            // Motion stops in the chats that are open, too.
            var heard = false;
            second.ChatVM.PropertyChanged += (_, e) => heard |= e.PropertyName == nameof(ChatViewModel.AreAnimationsEnabled);
            Assert.Contains("true -> false", await Run("set", "ShowAnimations", "false"));
            Assert.True(heard);
            Assert.False(second.ChatVM.AreAnimationsEnabled);
            Assert.Equal("fixture-model", data.Settings.PreferredModel);
            Assert.Contains("system", await Run("set", "Theme", "system"));
            Assert.True(data.Settings.FollowSystemTheme);
            Assert.Contains("Restart", await Run("set", "Language", "he"));
            Assert.Equal("he", data.Settings.Language);
            Assert.True(first.SettingsVM.NeedsRestart);

            second.SettingsVM.SendWithEnter = false;
            second.Dispose();
            Assert.False(data.Settings.SendWithEnter);
            Assert.Contains("false -> true", await Run("reset", "SendWithEnter"));
            Assert.True(data.Settings.SendWithEnter);
            Assert.True(first.ChatVM.SendWithEnter);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SettingsTool_AcceptsAutoAndTheIndividualCopilotFusionTiers()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var data = new AppData();
            using var vm = CreateViewModel(new DataStore(data));
            var models = CopilotModelCatalog.BuildModels(CopilotModelCatalogTests.NativeCatalog());
            vm.UpdateModelCapabilities(models);
            vm.UpdateAvailableModels([.. models.Select(model => model.Id)]);

            var choices = await SettingsTool.RunAsync(data.Settings, [vm], "get", "PreferredModel", null);
            Assert.Contains("auto:hydrafusion-max", choices);
            foreach (var model in new[] { "auto:hydrafusion", "auto:hydrafusion-max", "auto" })
            {
                await SettingsTool.RunAsync(data.Settings, [vm], "set", "PreferredModel", model);
                Assert.Equal(model, data.Settings.NewChatModel);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SettingsTool_ResetsToAUsableOwnModelAndDistinguishesCopilotAccounts()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var endpoint = new ByokEndpoint { Id = "test", Name = "Local", ProviderType = "openai",
                BaseUrl = "http://127.0.0.1:11434/v1", ApiKeyMode = ByokApiKeyMode.None };
            var model = new ByokModel { EndpointId = endpoint.Id, ModelId = "fixture", DisplayName = "Fixture" };
            var settings = new UserSettings { ByokEndpoints = [endpoint], ByokModels = [model] };
            var store = new DataStore(new AppData { Settings = settings });
            using var vm = CreateViewModel(store);
            var personal = new CopilotAccountInfo("opaque-1", "personal", "https://github.com");
            var work = new CopilotAccountInfo("opaque-2", "work", "https://github.com");
            var a = CopilotAccountSelection.For(personal.Id, "gpt-6-luna");
            var b = CopilotAccountSelection.For(work.Id, "gpt-6-luna");
            var own = ByokConfigHelper.BuildModelToken(model);
            vm.UpdateModelCapabilities([new() { Id = a }, new() { Id = b }], accounts: [personal, work]);
            vm.UpdateAvailableModels([a, b, own]);
            foreach (var key in new[] { "PreferredModel", "BackgroundModel" })
            {
                var choices = await SettingsTool.RunAsync(settings, [vm], "get", key, null);
                Assert.Contains($"@personal) [{a}]", choices);
                Assert.Contains($"@work) [{b}]", choices);
            }

            vm.PreferredModel = a;
            settings.UseBYOKOnly = true;
            await SettingsTool.RunAsync(settings, [vm], "reset", "PreferredModel", null);
            using var draft = new ChatViewModel(store, TestCopilot.Shared);
            Assert.Equal(own, draft.SelectedModel);
            settings.ByokModels.Clear();
            Assert.Contains("No change", await SettingsTool.RunAsync(settings, [vm], "reset", "PreferredModel", null));
            Assert.Equal(own, settings.PreferredModel);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SettingsTool_ModelChoicesPairNamesWithTokensWithoutExposingAccountDetails()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var endpoint = new ByokEndpoint { Id = "local", Name = "Studio", BaseUrl = "https://private.test/v1",
                ApiKey = "hidden-key", ApiKeyMode = ByokApiKeyMode.Stored };
            var model = new ByokModel { EndpointId = endpoint.Id, ModelId = "test", DisplayName = "Studio · Helper" };
            var settings = new UserSettings { ByokEndpoints = [endpoint], ByokModels = [model] };
            using var vm = CreateViewModel(new DataStore(new AppData { Settings = settings }));
            var token = ByokConfigHelper.BuildModelToken(model);
            vm.UpdateAvailableModels([token]);
            foreach (var key in new[] { "PreferredModel", "BackgroundModel" })
            {
                var choices = await SettingsTool.RunAsync(settings, [vm], "get", key, null);
                Assert.Contains($"Helper (Studio) [{token}]", choices);
                Assert.DoesNotContain("private.test", choices);
                Assert.DoesNotContain("hidden-key", choices);
            }
            await SettingsTool.RunAsync(settings, [vm], "set", "BackgroundModel", token);
            Assert.Equal(token, settings.BackgroundModel);
            await SettingsTool.RunAsync(settings, [vm], "reset", "BackgroundModel", null);
            Assert.Equal(UserSettings.AutomaticBackgroundModel, settings.BackgroundModel);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AccentPalette_IsOneMergedDictionarySwappedWhole()
    {
        using var session = HeadlessTestSession.Start();
        var results = new List<object?>();

        await session.Dispatch(() =>
        {
            var resources = new ResourceDictionary();

            AccentPalettes.Apply(resources, "ocean");
            results.Add(resources.MergedDictionaries.Count);
            results.Add(AccentPalettes.AppliedId(resources));
            resources.TryGetResource("Color.AccentDefault", ThemeVariant.Dark, out var dark);
            resources.TryGetResource("Color.AccentDefault", ThemeVariant.Light, out var light);
            results.Add(dark);
            results.Add(light);

            AccentPalettes.Apply(resources, "sunset");
            results.Add(resources.MergedDictionaries.Count);
            results.Add(AccentPalettes.AppliedId(resources));

            AccentPalettes.Apply(resources, AccentPalettes.DefaultId);
            results.Add(resources.MergedDictionaries.Count);
            results.Add(AccentPalettes.AppliedId(resources));
        }, CancellationToken.None);

        var ocean = AccentPalettes.Find("ocean");
        Assert.Equal<object?>(
            [1, "ocean", ocean.Dark.Accent, ocean.Light.Accent, 1, "sunset", 0, AccentPalettes.DefaultId],
            results);
    }

    [Theory]
    [InlineData(null, "lumi")]
    [InlineData("", "lumi")]
    [InlineData("OCEAN", "ocean")]
    [InlineData("neon", "lumi")]
    public void AccentIds_NormalizeToAKnownPalette(string? id, string expected)
        => Assert.Equal(expected, AccentPalettes.Normalize(id));

    /// <summary>
    /// Lumi's palette writes nothing, so the user's bubble fill the other palettes derive must, for Lumi's
    /// indigo, be exactly the one Strata draws by default.
    /// </summary>
    [Fact]
    public async Task BubbleFill_DerivedForLumi_IsStratasOwn()
    {
        using var session = HeadlessTestSession.Start();
        var strata = new List<string>();
        var derived = new List<string>();

        await session.Dispatch(() =>
        {
            var lumi = AccentPalettes.Find(AccentPalettes.DefaultId);
            foreach (var dark in new[] { true, false })
            {
                Application.Current!.TryGetResource(
                    "Brush.ChatUserBubbleFill", dark ? ThemeVariant.Dark : ThemeVariant.Light, out var own);
                strata.Add(Stops(own as Avalonia.Media.IGradientBrush));
                derived.Add(Stops(AccentPalettes.BubbleFill(lumi.For(dark), dark)));
            }
        }, CancellationToken.None);

        Assert.Equal(strata, derived);
        Assert.DoesNotContain("", strata);

        static string Stops(Avalonia.Media.IGradientBrush? brush) =>
            brush is null ? "" : string.Join(",", brush.GradientStops.Select(stop => $"{stop.Offset}:{stop.Color}"));
    }

    /// <summary>
    /// The phone offers the desktop's palettes: the same ids, in the same order, under the same names and with
    /// every tone the same, so a palette looks alike on the PC and the phone.
    /// </summary>
    [Fact]
    public void PhonePalettes_MatchTheDesktops()
    {
        var phone = Lumi.Mobile.Appearance.MobileAccentPalettes.All;
        Assert.Equal(AccentPalettes.All.Select(palette => (palette.Id, palette.NameKey)),
            phone.Select(palette => (palette.Id, palette.NameKey)));
        Assert.Equal(AccentPalettes.DefaultId, Lumi.Mobile.Appearance.MobileAccentPalettes.DefaultId);

        foreach (var (desktop, mobile) in AccentPalettes.All.Zip(phone))
        {
            Assert.Equal(Tones(desktop.Dark), Tones(mobile.Dark));
            Assert.Equal(Tones(desktop.Light), Tones(mobile.Light));
        }

        static IEnumerable<(string, object?)> Tones(object tones) =>
            tones.GetType().GetProperties()
                .Where(property => property.PropertyType == typeof(Avalonia.Media.Color))
                .Select(property => (property.Name, property.GetValue(tones)))
                .OrderBy(tone => tone.Name, StringComparer.Ordinal);
    }

    /// <summary>The phone's glow choices brighten and quieten Lumi's glow exactly as the desktop's do.</summary>
    [Theory]
    [InlineData(UserSettings.PresenceBrightnessSubtle, Lumi.Mobile.ViewModels.MobileShellViewModel.GlowPreference.Subtle)]
    [InlineData(UserSettings.PresenceBrightnessBalanced, Lumi.Mobile.ViewModels.MobileShellViewModel.GlowPreference.Balanced)]
    [InlineData(UserSettings.PresenceBrightnessVivid, Lumi.Mobile.ViewModels.MobileShellViewModel.GlowPreference.Vivid)]
    public void PhoneGlow_MatchesTheDesktopsPresenceBrightness(
        string desktop, Lumi.Mobile.ViewModels.MobileShellViewModel.GlowPreference phone)
        => Assert.Equal(
            SettingsViewModel.PresenceBrightnessMultiplier(desktop),
            Lumi.Mobile.ViewModels.MobileShellViewModel.GlowMultiplierFor(phone));

    [Fact]
    public async Task AccentColor_RecolorsTheAppAndRevertsToLumi()
    {
        using var session = HeadlessTestSession.Start();
        string? appliedAfterChange = null, savedAfterChange = null, selectedAfterChange = null;
        string? appliedAfterRevert = null, normalizedUnknown = null;
        bool modifiedAfterChange = false, customizedAfterChange = false, modifiedAfterRevert = true;

        await session.Dispatch(() =>
        {
            var data = new AppData();
            using var viewModel = CreateViewModel(new DataStore(data));
            var resources = Application.Current!.Resources;
            try
            {
                viewModel.AccentOptions.Single(option => option.Id == "forest").SelectCommand.Execute(null);
                appliedAfterChange = AccentPalettes.AppliedId(resources);
                savedAfterChange = data.Settings.AccentColor;
                selectedAfterChange = string.Join(",", viewModel.AccentOptions.Where(o => o.IsSelected).Select(o => o.Id));
                modifiedAfterChange = viewModel.IsAccentColorModified;
                customizedAfterChange = viewModel.IsAppearanceCustomized;

                viewModel.RevertAccentColorCommand.Execute(null);
                appliedAfterRevert = AccentPalettes.AppliedId(resources);
                modifiedAfterRevert = viewModel.IsAccentColorModified;

                viewModel.AccentColor = "neon";
                normalizedUnknown = viewModel.AccentColor;
            }
            finally
            {
                AccentPalettes.Apply(resources, AccentPalettes.DefaultId);
            }
        }, CancellationToken.None);

        Assert.Equal("forest", appliedAfterChange);
        Assert.Equal("forest", savedAfterChange);
        Assert.Equal("forest", selectedAfterChange);
        Assert.True(modifiedAfterChange);
        Assert.True(customizedAfterChange);
        Assert.Equal(AccentPalettes.DefaultId, appliedAfterRevert);
        Assert.False(modifiedAfterRevert);
        Assert.Equal(AccentPalettes.DefaultId, normalizedUnknown);
    }

    [Fact]
    public async Task SystemTheme_FollowsTheComputerUntilLightOrDarkIsChosen()
    {
        using var session = HeadlessTestSession.Start();
        var steps = new List<string>();

        await session.Dispatch(() =>
        {
            var data = new AppData();
            using var viewModel = CreateViewModel(new DataStore(data));
            viewModel.SystemPrefersDark = () => false;
            string State() => $"{(viewModel.IsSystemThemeSelected ? "system" : viewModel.IsDarkThemeSelected ? "dark" : "light")}" +
                              $":{(viewModel.IsDarkTheme ? "dark" : "light")}:{data.Settings.FollowSystemTheme}";

            viewModel.SelectThemeCommand.Execute("system");
            steps.Add(State());

            viewModel.ApplySystemTheme(true);
            steps.Add(State());

            viewModel.SelectThemeCommand.Execute("light");
            viewModel.ApplySystemTheme(true);
            steps.Add(State());

            viewModel.SelectThemeCommand.Execute("system");
            viewModel.IsDarkTheme = true;
            steps.Add(State());
        }, CancellationToken.None);

        Assert.Equal(
            ["system:light:True", "system:dark:True", "light:light:False", "dark:dark:False"],
            steps);
    }

    [Fact]
    public async Task SystemTheme_FollowsTheSavedModeAcrossSettingsWindows()
    {
        using var session = HeadlessTestSession.Start();
        bool followsAfterOtherWindowLeft = false, darkAfterOtherWindowLeft = false;
        bool followsAfterLightElsewhere = true, darkAfterLightElsewhere = true;

        await session.Dispatch(() =>
        {
            var store = new DataStore(new AppData());
            using var stays = CreateViewModel(store);
            using (var leaves = CreateViewModel(store))
            {
                leaves.SystemPrefersDark = () => false;
                leaves.SelectThemeCommand.Execute("system");
            }

            // The window that chose System is gone; the computer turns dark.
            stays.ApplySystemTheme(true);
            followsAfterOtherWindowLeft = store.Data.Settings.FollowSystemTheme;
            darkAfterOtherWindowLeft = store.Data.Settings.IsDarkTheme;

            // This window never saw System chosen, but light here still stops following it.
            stays.SelectThemeCommand.Execute("light");
            stays.ApplySystemTheme(true);
            followsAfterLightElsewhere = store.Data.Settings.FollowSystemTheme;
            darkAfterLightElsewhere = store.Data.Settings.IsDarkTheme;
        }, CancellationToken.None);

        Assert.True(followsAfterOtherWindowLeft);
        Assert.True(darkAfterOtherWindowLeft);
        Assert.False(followsAfterLightElsewhere);
        Assert.False(darkAfterLightElsewhere);
    }

    [Theory]
    [InlineData(UserSettings.PresenceBrightnessSubtle, 0.6)]
    [InlineData(UserSettings.PresenceBrightnessBalanced, 1.0)]
    [InlineData(UserSettings.PresenceBrightnessVivid, 1.45)]
    [InlineData("blinding", 1.0)]
    public void PresenceBrightness_ScalesTheTunedGlow(string brightness, double expected)
        => Assert.Equal(expected, SettingsViewModel.PresenceBrightnessMultiplier(brightness));

    [Fact]
    public async Task PresenceBrightness_RaisesItsMultiplierAndSynchronizesSettingsWindows()
    {
        using var session = HeadlessTestSession.Start();
        var raised = new List<double>();
        string? secondBrightness = null, secondSelected = null, saved = null, normalized = null;

        await session.Dispatch(() =>
        {
            var store = new DataStore(new AppData());
            using var first = CreateViewModel(store);
            using var second = CreateViewModel(store);
            first.PresenceBrightnessChanged += raised.Add;
            second.PresenceBrightnessChanged += raised.Add;

            first.PresenceBrightness = UserSettings.PresenceBrightnessVivid;
            secondBrightness = second.PresenceBrightness;
            secondSelected = string.Join(",", second.PresenceBrightnessOptions.Where(o => o.IsSelected).Select(o => o.Id));
            saved = store.Data.Settings.PresenceBrightness;

            first.PresenceBrightness = "blinding";
            normalized = first.PresenceBrightness;
        }, CancellationToken.None);

        // Chat surfaces are shared by every window, so only the window that changed it applies it.
        Assert.Equal([1.45, 1.0], raised);
        Assert.Equal(UserSettings.PresenceBrightnessVivid, secondBrightness);
        Assert.Equal(UserSettings.PresenceBrightnessVivid, secondSelected);
        Assert.Equal(UserSettings.PresenceBrightnessVivid, saved);
        Assert.Equal(UserSettings.PresenceBrightnessBalanced, normalized);
    }

    [Fact]
    public async Task RestoreDefaultLook_ResetsAppearanceButNotChatBehavior()
    {
        using var session = HeadlessTestSession.Start();
        var after = new Dictionary<string, object?>();

        await session.Dispatch(() =>
        {
            var data = new AppData();
            using var viewModel = CreateViewModel(new DataStore(data));
            try
            {
                viewModel.SelectThemeCommand.Execute("light");
                viewModel.AccentColor = "grape";
                viewModel.WindowMaterial = UserSettings.WindowMaterialSolid;
                viewModel.IsCompactDensity = true;
                viewModel.PresenceBrightness = UserSettings.PresenceBrightnessSubtle;
                viewModel.SendWithEnter = false;
                after["customized"] = viewModel.IsAppearanceCustomized;

                viewModel.ResetAppearanceCommand.Execute(null);

                after["dark"] = viewModel.IsDarkTheme;
                after["accent"] = data.Settings.AccentColor;
                after["material"] = data.Settings.WindowMaterial;
                after["compact"] = data.Settings.IsCompactDensity;
                after["brightness"] = data.Settings.PresenceBrightness;
                after["sendWithEnter"] = data.Settings.SendWithEnter;
                after["customizedAfter"] = viewModel.IsAppearanceCustomized;
            }
            finally
            {
                AccentPalettes.Apply(Application.Current!.Resources, AccentPalettes.DefaultId);
            }
        }, CancellationToken.None);

        var defaults = new UserSettings();
        Assert.Equal(true, after["customized"]);
        Assert.Equal(defaults.IsDarkTheme, after["dark"]);
        Assert.Equal(defaults.AccentColor, after["accent"]);
        Assert.Equal(defaults.WindowMaterial, after["material"]);
        Assert.Equal(defaults.IsCompactDensity, after["compact"]);
        Assert.Equal(defaults.PresenceBrightness, after["brightness"]);
        Assert.Equal(false, after["sendWithEnter"]);
        Assert.Equal(false, after["customizedAfter"]);
    }

    [Fact]
    public async Task DangerZone_ActsOnlyAfterConfirmation()
    {
        using var session = HeadlessTestSession.Start();
        int memoriesAfterRequest = 0, memoriesAfterCancel = 0, memoriesAfterConfirm = -1;
        bool confirmingAfterRequest = false, confirmingAfterPageChange = true, confirmingAfterConfirm = true;
        string? confirmText = null, ignored = "unset";

        await session.Dispatch(() =>
        {
            var data = new AppData
            {
                Memories = [new Memory { Key = "a", Content = "1" }, new Memory { Key = "b", Content = "2" }],
            };
            using var viewModel = CreateViewModel(new DataStore(data));

            viewModel.RequestDangerActionCommand.Execute(SettingsViewModel.DangerClearMemories);
            confirmingAfterRequest = viewModel.IsConfirmingDanger;
            confirmText = viewModel.DangerConfirmText;
            memoriesAfterRequest = data.Memories.Count;

            viewModel.CancelDangerActionCommand.Execute(null);
            memoriesAfterCancel = data.Memories.Count;

            viewModel.RequestDangerActionCommand.Execute(SettingsViewModel.DangerClearMemories);
            viewModel.SelectedPageIndex = 1;
            confirmingAfterPageChange = viewModel.IsConfirmingDanger;

            viewModel.RequestDangerActionCommand.Execute("format-disk");
            ignored = viewModel.PendingDangerAction;

            viewModel.RequestDangerActionCommand.Execute(SettingsViewModel.DangerClearMemories);
            viewModel.ConfirmDangerActionCommand.Execute(null);
            confirmingAfterConfirm = viewModel.IsConfirmingDanger;
            memoriesAfterConfirm = data.Memories.Count;
        }, CancellationToken.None);

        Assert.True(confirmingAfterRequest);
        Assert.False(string.IsNullOrWhiteSpace(confirmText));
        Assert.Equal(2, memoriesAfterRequest);
        Assert.Equal(2, memoriesAfterCancel);
        Assert.False(confirmingAfterPageChange);
        Assert.Null(ignored);
        Assert.False(confirmingAfterConfirm);
        Assert.Equal(0, memoriesAfterConfirm);
    }

    [Theory]
    [InlineData("notif", "Enable Notifications", null, true)]
    [InlineData("notifcations", "Enable Notifications", null, true)]
    [InlineData("fontsize", "Font Size", null, true)]
    [InlineData("dark mode", "Dark Mode", null, true)]
    [InlineData("font", "Fast Connector Initialization", null, false)]
    [InlineData("delete", "Expand Reasoning While Streaming", null, false)]
    [InlineData("port", "Import Browser Cookies", null, false)]
    [InlineData("model", "Mode", null, false)]
    [InlineData("theme", "Show Timestamps", null, false)]
    [InlineData("glow", "Ambient Presence", "Lumi's glow behind the conversation", true)]
    [InlineData("low", "Ambient Presence", "Lumi's glow behind the conversation", false)]
    [InlineData("phone glow", "Ambient Presence", "Lumi's glow behind the conversation", false)]
    [InlineData("presence glow", "Ambient Presence", "Lumi's glow behind the conversation", true)]
    [InlineData("  ", "Ambient Presence", null, false)]
    public void SettingsSearch_MatchesNamesLooselyAndSentencesByWordStart(
        string query, string name, string? description, bool expected)
        => Assert.Equal(expected, SettingsSearch.Matches(query, name, description));

    [Fact]
    public async Task SettingsSearch_FindsRowsByTheirChoicesAndKeepsProviderMatchesOffTheRows()
    {
        using var session = HeadlessTestSession.Start();
        bool accentShown = false, accentHighlighted = false, accountsShown = false;
        bool byokOnlyShown = true, byokOnlyHighlighted = true;

        await session.Dispatch(() =>
        {
            Loc.Load("en");
            using var viewModel = CreateViewModel(new DataStore(new AppData()));
            viewModel.LoginVM = new GitHubLoginViewModel(TestCopilot.Shared);
            // Typed before the page is built, as a search started on Memories opens it.
            viewModel.SearchQuery = "ocean";
            var view = new SettingsView { DataContext = viewModel };
            var window = new Window { Width = 900, Height = 760, Content = view };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var accent = view.GetLogicalDescendants().OfType<StrataSetting>()
                    .Single(setting => setting.Header == Loc.Setting_AccentColor);
                accentShown = accent.IsEffectivelyVisible;
                accentHighlighted = accent.IsHighlighted;

                viewModel.SearchQuery = "OpenRouter";
                window.UpdateLayout();
                accountsShown = view.FindSettingsControl<StrataSettingGroup>("AiAccountsGroup")!.IsEffectivelyVisible;
                var byokOnly = view.FindSettingsControl<StrataSetting>("ByokOnlySetting")!;
                byokOnlyShown = byokOnly.IsEffectivelyVisible;
                byokOnlyHighlighted = byokOnly.IsHighlighted;
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);

        Assert.True(accentShown);
        Assert.True(accentHighlighted);
        Assert.True(accountsShown);
        Assert.False(byokOnlyShown);
        Assert.False(byokOnlyHighlighted);
    }

    [Theory]
    [InlineData("en", "Response detail", "Detailed")]
    [InlineData("he", "רמת פירוט התשובות", "מפורט")]
    public async Task ResponseDetail_RendersSelectsRevertsAndIsSearchable(
        string language, string header, string detailedLabel)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Loc.Load(language);
            var data = new AppData();
            using var viewModel = CreateViewModel(new DataStore(data));
            viewModel.LoginVM = new GitHubLoginViewModel(TestCopilot.Shared);
            viewModel.SelectedPageIndex = SettingsViewModel.AiModelsPageIndex;
            var view = new SettingsView { DataContext = viewModel };
            var window = new Window { Width = 1000, Height = 800, Content = view };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var row = view.FindSettingsControl<StrataSetting>("ResponseDetailSetting")!;
                var picker = view.FindSettingsControl<ComboBox>("ResponseDetailPicker")!;
                Assert.Equal(header, row.Header);
                Assert.Equal(3, picker.Items.Count);
                Assert.Equal(ResponseDetailLevel.Balanced,
                    Assert.IsType<ResponseDetailOption>(picker.SelectedItem).Value);

                picker.SelectedItem = viewModel.ResponseDetailOptions.Single(
                    option => option.Value == ResponseDetailLevel.Detailed);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(detailedLabel,
                    Assert.IsType<ResponseDetailOption>(picker.SelectedItem).DisplayName);
                Assert.Equal(ResponseDetailLevel.Detailed, data.Settings.ResponseDetail);
                Assert.True(row.IsModified);

                row.RaiseEvent(new RoutedEventArgs(StrataSetting.RevertedEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(ResponseDetailLevel.Balanced,
                    Assert.IsType<ResponseDetailOption>(picker.SelectedItem).Value);
                Assert.False(row.IsModified);

                viewModel.SearchQuery = "verbosity";
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                row = view.FindSettingsControl<StrataSetting>("ResponseDetailSetting")!;
                Assert.True(row.IsEffectivelyVisible);
                Assert.True(row.IsHighlighted);
            }
            finally
            {
                window.Close();
                Loc.Load("en");
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SettingsSearch_FromMemoriesShowsResultsOnTheSettingsPage()
    {
        using var session = HeadlessTestSession.Start();
        var steps = new List<string>();

        await session.Dispatch(() =>
        {
            var data = new AppData
            {
                Settings = new UserSettings { IsOnboarded = true, AutoSaveChats = false, EnableMemoryAutoSave = false },
            };
            using var main = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            void Step(string name) => steps.Add($"{name}:{main.SelectedNavIndex}:{main.SettingsVM.IsSearching}");

            main.SelectedNavIndex = MainViewModel.MemoriesNavIndex;
            Step("memories");
            main.SettingsVM.SearchQuery = "theme";
            Step("typed");
            main.OpenSettingsCommand.Execute(null);
            Step("settings place");
            main.SettingsVM.SearchQuery = "";
            Step("cleared");
            main.SettingsVM.SearchQuery = "theme";
            main.SelectedNavIndex = MainViewModel.MemoriesNavIndex;
            Step("memories again");
        }, CancellationToken.None);

        Assert.Equal(
            ["memories:5:False", "typed:7:True", "settings place:7:True", "cleared:5:False", "memories again:5:False"],
            steps);
    }

    [Fact]
    public async Task AccentAndWindowMaterial_FollowAcrossSettingsWindows()
    {
        using var session = HeadlessTestSession.Start();
        string? secondAccent = null, secondSelected = null, secondMaterial = null;
        string? firstAccentAfterReset = null, savedAfterReset = null;
        bool secondModified = false;

        await session.Dispatch(() =>
        {
            var store = new DataStore(new AppData());
            using var first = CreateViewModel(store);
            using var second = CreateViewModel(store);
            try
            {
                first.AccentColor = "ocean";
                first.WindowMaterial = UserSettings.WindowMaterialSolid;
                secondAccent = second.AccentColor;
                secondSelected = string.Join(",", second.AccentOptions.Where(o => o.IsSelected).Select(o => o.Id));
                secondMaterial = second.WindowMaterial;
                secondModified = second.IsAccentColorModified;

                // A reset in the other window resets what the first one chose.
                second.ResetAppearanceCommand.Execute(null);
                firstAccentAfterReset = first.AccentColor;
                savedAfterReset = store.Data.Settings.AccentColor;
            }
            finally
            {
                AccentPalettes.Apply(Application.Current!.Resources, AccentPalettes.DefaultId);
            }
        }, CancellationToken.None);

        Assert.Equal("ocean", secondAccent);
        Assert.Equal("ocean", secondSelected);
        Assert.Equal(UserSettings.WindowMaterialSolid, secondMaterial);
        Assert.True(secondModified);
        Assert.Equal(AccentPalettes.DefaultId, firstAccentAfterReset);
        Assert.Equal(AccentPalettes.DefaultId, savedAfterReset);
    }

    [Theory]
    [InlineData("en", "Supports vision (images)", "Use default", "Use default (On)", "On", "Off")]
    [InlineData("he", "תומך בראייה (תמונות)", "השתמש בברירת מחדל", "השתמש בברירת מחדל (פועל)", "פועל", "כבוי")]
    public async Task ByokModelEditorDialog_RendersAndBindsThreeStateSupportsVisionPicker(
        string language,
        string expectedLabel,
        string expectedDefault,
        string expectedDefaultOn,
        string expectedOn,
        string expectedOff)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Loc.Load(language);
            var custom = new ByokEndpoint { Id = "ep-1", Name = "Local", BaseUrl = "http://localhost:1234/v1" };
            var chatGpt = new ByokEndpoint
            {
                Id = "ep-chatgpt",
                Name = "ChatGPT",
                ConnectionProviderId = Lumi.Services.Byok.ProviderCatalog.ChatGptId,
                ProviderType = "openai",
                BaseUrl = "https://chatgpt.com/backend-api/codex",
                WireApi = "responses",
                ApiKeyMode = ByokApiKeyMode.None
            };
            var model = new ByokModel { Id = "m-1", EndpointId = custom.Id, ModelId = "qwen-vl", DisplayName = "Qwen VL" };
            var data = new AppData();
            data.Settings.ByokEndpoints.Add(custom);
            data.Settings.ByokEndpoints.Add(chatGpt);
            data.Settings.ByokModels.Add(model);
            using var viewModel = CreateViewModel(new DataStore(data));
            viewModel.LoginVM = new GitHubLoginViewModel(TestCopilot.Shared);
            viewModel.SelectedPageIndex = SettingsViewModel.AiModelsPageIndex;
            var view = new SettingsView { DataContext = viewModel };
            var window = new Window { Width = 1000, Height = 800, Content = view };
            window.Show();
            try
            {
                viewModel.SelectedByokModel = model;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                var picker = view.FindControl<ComboBox>("ByokSupportsVisionPicker");
                Assert.NotNull(picker);
                Assert.True(picker!.IsEffectivelyVisible);
                Assert.Equal(expectedLabel, Avalonia.Automation.AutomationProperties.GetName(picker));
                Assert.Equal(3, viewModel.ByokVisionModeOptions.Count);

                var defaultOption = Assert.IsType<ByokVisionModeOption>(picker.SelectedItem);
                Assert.Null(defaultOption.Value);
                Assert.Equal(expectedDefault, defaultOption.DisplayName);
                Assert.Equal(expectedOn, viewModel.ByokVisionModeOptions[1].DisplayName);
                Assert.Equal(expectedOff, viewModel.ByokVisionModeOptions[2].DisplayName);

                // Switching endpoint updates the default option's inherited label while staying on Use default.
                viewModel.EditingByokModel!.EndpointId = chatGpt.Id;
                Dispatcher.UIThread.RunJobs();
                Assert.Same(defaultOption, picker.SelectedItem);
                Assert.Equal(expectedDefaultOn, defaultOption.DisplayName);
                Assert.Null(viewModel.EditingByokModel.SupportsVisionOverride);

                // Selecting Off persists explicit false.
                picker.SelectedItem = viewModel.ByokVisionModeOptions[2];
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(false, viewModel.EditingByokModel.SupportsVisionOverride);

                // Selecting On persists explicit true.
                picker.SelectedItem = viewModel.ByokVisionModeOptions[1];
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(true, viewModel.EditingByokModel.SupportsVisionOverride);

                viewModel.SaveByokModelCommand.Execute(null);
                Assert.True(model.SupportsVisionOverride);

                // Re-opening and selecting Use default restores null inheritance.
                viewModel.SelectedByokModel = model;
                Dispatcher.UIThread.RunJobs();
                Assert.Same(viewModel.ByokVisionModeOptions[1], picker.SelectedItem);
                picker.SelectedItem = viewModel.ByokVisionModeOptions[0];
                Dispatcher.UIThread.RunJobs();
                Assert.Null(viewModel.EditingByokModel!.SupportsVisionOverride);

                viewModel.SaveByokModelCommand.Execute(null);
                Assert.Null(model.SupportsVisionOverride);
            }
            finally
            {
                window.Close();
                Loc.Load("en");
            }
        }, CancellationToken.None);
    }
}
