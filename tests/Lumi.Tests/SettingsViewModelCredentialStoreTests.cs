using System.Collections.Generic;
using System.Threading.Tasks;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Byok;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// Tests the OS credential store integration in <see cref="SettingsViewModel"/>: mode migration
/// (Stored→CredentialStore moves the plaintext key into the store and clears the field), the
/// save/clear commands, and the IsByokCredentialStoreSupported flag.
/// </summary>
public sealed class SettingsViewModelCredentialStoreTests
{
    private static SettingsViewModel CreateVm(FakeSecureKeyStore? store = null, AppData? data = null)
    {
        var dataStore = new DataStore(data ?? new AppData());
        return new SettingsViewModel(
            dataStore,
            TestCopilot.Shared,
            new BrowserService(),
            new UpdateService(),
            secureKeyStore: store ?? new FakeSecureKeyStore());
    }

    [Fact]
    public void NewEndpoint_DefaultsToCredentialStore_WhenSupported()
    {
        var vm = CreateVm(new FakeSecureKeyStore { IsSupported = true });

        vm.AddByokEndpointCommand.Execute(null);

        Assert.NotNull(vm.SelectedByokEndpoint);
        Assert.Equal(ByokApiKeyMode.CredentialStore, vm.SelectedByokEndpoint!.ApiKeyMode);
        Assert.True(vm.UsesCredentialStoreApiKey);
        Assert.True(vm.IsByokCredentialStoreSupported);
    }

    [Fact]
    public void NewEndpoint_DefaultsToEnvVar_WhenStoreUnsupported()
    {
        var vm = CreateVm(new FakeSecureKeyStore { IsSupported = false });

        vm.AddByokEndpointCommand.Execute(null);

        Assert.NotNull(vm.SelectedByokEndpoint);
        Assert.Equal(ByokApiKeyMode.EnvVar, vm.SelectedByokEndpoint!.ApiKeyMode);
        Assert.False(vm.IsByokCredentialStoreSupported);
    }

    [Fact]
    public async Task SwitchingToCredentialStore_MovesPlaintextKeyIntoStore_AndClearsField()
    {
        var store = new FakeSecureKeyStore();
        var vm = CreateVm(store);
        vm.AddByokEndpointCommand.Execute(null);
        var ep = vm.SelectedByokEndpoint!;
        ep.ApiKeyMode = ByokApiKeyMode.Stored;
        ep.ApiKey = "plaintext-secret-123";

        // Now switch to CredentialStore.
        var option = Assert.Single(vm.ByokApiKeyModeOptions, item => item.Value == ByokApiKeyMode.CredentialStore);
        await vm.ChangeByokApiKeyModeCommand.ExecuteAsync(option);

        // OS store received the key, plaintext field cleared.
        var expectedKey = SecureKeyStoreFactory.EndpointKey(ep.Id);
        Assert.True(store.Contains(expectedKey));
        var stored = await store.GetAsync(expectedKey);
        Assert.Equal("plaintext-secret-123", stored);
        Assert.Null(ep.ApiKey);
    }

    [Fact]
    public void ApiKeyModeOptions_OmitCredentialStore_WhenUnsupported()
    {
        var vm = CreateVm(new FakeSecureKeyStore { IsSupported = false });

        Assert.DoesNotContain(vm.ByokApiKeyModeOptions, option => option.Value == ByokApiKeyMode.CredentialStore);
        Assert.Contains(vm.ByokApiKeyModeOptions, option => option.Value == ByokApiKeyMode.EnvVar);
    }

    [Fact]
    public void UnsupportedPersistedCredentialStoreMode_IsCoercedToEnvVar()
    {
        var data = new AppData();
        data.Settings.ByokEndpoints.Add(new ByokEndpoint
        {
            Id = "unsupported-store",
            ApiKeyMode = ByokApiKeyMode.CredentialStore,
        });

        var vm = CreateVm(new FakeSecureKeyStore { IsSupported = false }, data);

        Assert.Equal(ByokApiKeyMode.EnvVar, data.Settings.ByokEndpoints[0].ApiKeyMode);
        Assert.True(vm.IsByokValidationVisible);
        Assert.False(string.IsNullOrEmpty(vm.ByokValidationMessage));
    }

    [Fact]
    public async Task SwitchingToCredentialStore_WhenWriteFails_PreservesModeAndPlaintext()
    {
        var store = new FakeSecureKeyStore { SetException = new InvalidOperationException("store unavailable") };
        var vm = CreateVm(store);
        vm.AddByokEndpointCommand.Execute(null);
        var endpoint = vm.SelectedByokEndpoint!;
        endpoint.ApiKeyMode = ByokApiKeyMode.Stored;
        endpoint.ApiKey = "plaintext-secret-123";
        var configurationChangeCount = 0;
        vm.ByokConfigurationChanged += () => configurationChangeCount++;

        var option = Assert.Single(vm.ByokApiKeyModeOptions, item => item.Value == ByokApiKeyMode.CredentialStore);
        await vm.ChangeByokApiKeyModeCommand.ExecuteAsync(option);

        Assert.Equal(ByokApiKeyMode.Stored, endpoint.ApiKeyMode);
        Assert.Equal("plaintext-secret-123", endpoint.ApiKey);
        Assert.Equal(0, configurationChangeCount);
        Assert.True(vm.IsByokValidationVisible);
        Assert.False(string.IsNullOrEmpty(vm.ByokValidationMessage));
    }

    [Fact]
    public async Task SaveByokCredentialStoreKey_WritesToStore_AndClearsEntry()
    {
        var store = new FakeSecureKeyStore();
        var vm = CreateVm(store);
        vm.AddByokEndpointCommand.Execute(null);
        var ep = vm.SelectedByokEndpoint!;
        ep.ApiKeyMode = ByokApiKeyMode.CredentialStore;

        vm.ByokCredentialStoreKeyEntry = "new-secret-from-ui";
        await vm.SaveByokCredentialStoreKeyCommand.ExecuteAsync(null);

        var expectedKey = SecureKeyStoreFactory.EndpointKey(ep.Id);
        var stored = await store.GetAsync(expectedKey);
        Assert.Equal("new-secret-from-ui", stored);
        // Entry box reset to blank after a successful save (never echoes the secret).
        Assert.Null(vm.ByokCredentialStoreKeyEntry);
        Assert.True(vm.HasByokCredentialStoreEntry);
    }

    [Fact]
    public async Task ClearByokCredentialStoreKey_RemovesEntry()
    {
        var store = new FakeSecureKeyStore();
        var vm = CreateVm(store);
        vm.AddByokEndpointCommand.Execute(null);
        var ep = vm.SelectedByokEndpoint!;
        ep.ApiKeyMode = ByokApiKeyMode.CredentialStore;
        var expectedKey = SecureKeyStoreFactory.EndpointKey(ep.Id);
        await store.SetAsync(expectedKey, "to-be-cleared");

        await vm.ClearByokCredentialStoreKeyCommand.ExecuteAsync(null);

        Assert.False(store.Contains(expectedKey));
        Assert.False(vm.HasByokCredentialStoreEntry);
    }

    [Fact]
    public async Task DeleteEndpoint_RemovesOsStoreEntry()
    {
        var store = new FakeSecureKeyStore();
        var vm = CreateVm(store);
        vm.AddByokEndpointCommand.Execute(null);
        var ep = vm.SelectedByokEndpoint!;
        var expectedKey = SecureKeyStoreFactory.EndpointKey(ep.Id);
        await store.SetAsync(expectedKey, "orphan-if-not-cleaned");

        await vm.DeleteByokEndpointCommand.ExecuteAsync(null);

        Assert.False(store.Contains(expectedKey));
    }

    [Fact]
    public async Task DeleteByokEndpoint_WhenCredentialDeleteFails_PreservesEndpointModelsAndSurfacesError()
    {
        var store = new FakeSecureKeyStore { DeleteException = new InvalidOperationException("store locked") };
        var vm = CreateVm(store);
        vm.AddByokEndpointCommand.Execute(null);
        var endpoint = vm.SelectedByokEndpoint!;
        var key = SecureKeyStoreFactory.EndpointKey(endpoint.Id);
        await store.SetAsync(key, "seeded");
        var model = new ByokModel { EndpointId = endpoint.Id, ModelId = "test-model" };
        vm.ByokModels.Add(model);
        var configurationChangeCount = 0;
        vm.ByokConfigurationChanged += () => configurationChangeCount++;

        await vm.DeleteByokEndpointCommand.ExecuteAsync(null);

        Assert.Equal(1, store.DeleteCallCount);
        Assert.True(store.Contains(key));
        Assert.Contains(endpoint, vm.ByokEndpoints);
        Assert.Contains(model, vm.ByokModels);
        Assert.Same(endpoint, vm.SelectedByokEndpoint);
        Assert.Equal(0, configurationChangeCount);
        Assert.True(vm.IsByokValidationVisible);
        Assert.False(string.IsNullOrEmpty(vm.ByokValidationMessage));
    }

    [Fact]
    public void EditingByokModel_CancelDiscardsDraftAndClosesEndpointEditor()
    {
        var endpoint = new ByokEndpoint { Id = "endpoint-1", Name = "Test endpoint" };
        var model = new ByokModel
        {
            Id = "model-1",
            EndpointId = endpoint.Id,
            ModelId = "wire-model",
            DisplayName = "Original"
        };
        var data = new AppData();
        data.Settings.ByokEndpoints.Add(endpoint);
        data.Settings.ByokModels.Add(model);
        using var vm = CreateVm(data: data);
        var configurationChangeCount = 0;
        vm.ByokConfigurationChanged += () => configurationChangeCount++;

        vm.SelectedByokEndpoint = endpoint;
        vm.SelectedByokModel = model;
        vm.EditingByokModel!.DisplayName = "Draft";
        vm.EditingByokModel.MaxPromptTokens = 96_000;

        Assert.True(vm.IsByokModelEditorOpen);
        Assert.False(vm.IsByokEndpointSelected);
        Assert.NotSame(model, vm.EditingByokModel);

        vm.CloseByokModelCommand.Execute(null);

        Assert.False(vm.IsByokModelEditorOpen);
        Assert.Equal("Original", model.DisplayName);
        Assert.Null(model.MaxPromptTokens);
        Assert.Equal(0, configurationChangeCount);
    }

    [Fact]
    public void DuplicateByokModel_PreservesUnsavedEffortsWithoutChangingOriginal()
    {
        var data = new AppData();
        var model = new ByokModel
        {
            Id = "original",
            ModelId = "wire-model",
            DisplayName = "Original",
            SupportsReasoningEffort = true,
            SupportedReasoningEfforts = ["low", "high"]
        };
        data.Settings.ByokModels.Add(model);
        using var vm = CreateVm(data: data);
        vm.SelectedByokModel = model;
        vm.EditingByokSupportedReasoningEffortsText = " low, high, max, low ";
        vm.EditingByokModel!.DefaultReasoningEffort = "max";

        vm.DuplicateByokModelCommand.Execute(null);

        Assert.Equal("low, high, max", vm.EditingByokSupportedReasoningEffortsText);
        Assert.Equal("max", vm.EditingByokModel!.DefaultReasoningEffort);
        Assert.NotEqual(model.Id, vm.EditingByokModel.Id);
        Assert.Equal(["low", "high"], model.SupportedReasoningEfforts);
        Assert.Single(data.Settings.ByokModels);

        vm.SaveByokModelCommand.Execute(null);

        var copy = Assert.Single(data.Settings.ByokModels, candidate => candidate.Id != model.Id);
        Assert.Equal(["low", "high", "max"], copy.SupportedReasoningEfforts);
        Assert.Equal("max", copy.DefaultReasoningEffort);
        Assert.Equal(["low", "high"], model.SupportedReasoningEfforts);
        Assert.Null(model.DefaultReasoningEffort);
    }

    [Fact]
    public void DisablingAstraReasoningOverridesDefaultsAndSurvivesPersistence()
    {
        var data = new AppData();
        var endpoint = new ByokEndpoint
        {
            Name = "Foundry", ConnectionProviderId = "foundry", ProviderType = "openai",
            BaseUrl = "https://resource.openai.azure.com/openai/v1", WireApi = "responses"
        };
        var model = new ByokModel { EndpointId = endpoint.Id, ModelId = "gpt-6.2-astra" };
        data.Settings.ByokEndpoints.Add(endpoint);
        data.Settings.ByokModels.Add(model);
        using var vm = CreateVm(data: data);
        vm.SelectedByokModel = model;
        var draft = vm.EditingByokModel!;
        Assert.True(draft.SupportsReasoningEffort);
        draft.SupportsReasoningEffort = false;
        vm.EditingByokSupportedReasoningEffortsText = "";
        vm.SaveByokModelCommand.Execute(null);

        var saved = Assert.Single(AppDataSnapshotFactory.CreateIndexSnapshot(data).Settings.ByokModels);
        Assert.True(saved.ReasoningEffortDisabled);
        Assert.False(EasyConnectViewModel.ApplyDiscoveredReasoning(saved,
            new("gpt-6.2-astra", "Astra", SupportedReasoningEfforts: ["low", "high"])));
        Assert.False(ByokConfigHelper.WithFoundryModelDefaults(saved, endpoint).SupportsReasoningEffort);

        vm.SelectedByokModel = model;
        vm.EditingByokModel!.SupportsReasoningEffort = true;
        vm.SaveByokModelCommand.Execute(null);
        Assert.False(model.ReasoningEffortDisabled);
        Assert.Contains("max", ByokConfigHelper.WithFoundryModelDefaults(model, endpoint).SupportedReasoningEfforts);
    }

    [Fact]
    public void AddByokModel_IsPersistedOnlyAfterSaveWithNormalizedCapabilities()
    {
        var data = new AppData();
        data.Settings.ByokEndpoints.Add(new ByokEndpoint { Id = "endpoint-1", Name = "Test endpoint" });
        using var vm = CreateVm(data: data);
        var configurationChangeCount = 0;
        vm.ByokConfigurationChanged += () => configurationChangeCount++;

        vm.AddByokModelCommand.Execute(null);
        var draft = vm.EditingByokModel!;
        Assert.Empty(data.Settings.ByokModels);

        draft.ModelId = " wire-model ";
        draft.DisplayName = " Test model ";
        draft.SupportsReasoningEffort = true;
        draft.DefaultReasoningEffort = "HIGH";
        draft.DefaultContextWindowTokens = 128_000;
        draft.LongContextWindowTokens = 256_000;
        vm.EditingByokSupportedReasoningEffortsText = " low, high, low ";

        vm.SaveByokModelCommand.Execute(null);

        var saved = Assert.Single(data.Settings.ByokModels);
        Assert.Equal("wire-model", saved.ModelId);
        Assert.Equal("Test model", saved.DisplayName);
        Assert.True(saved.SupportsReasoningEffort);
        Assert.Equal(["low", "high"], saved.SupportedReasoningEfforts);
        Assert.Equal("high", saved.DefaultReasoningEffort);
        Assert.Equal(128_000, saved.DefaultContextWindowTokens);
        Assert.Equal(256_000, saved.LongContextWindowTokens);
        Assert.False(vm.IsByokModelEditorOpen);
        Assert.Equal(1, configurationChangeCount);
    }

    [Fact]
    public void SettingsModelCapabilities_ByokMergePreservesNativeCatalogAndUsesByokDefault()
    {
        var data = new AppData();
        data.Settings.ReasoningEffort = "high";
        data.Settings.PreferredModel = "native:model";
        using var vm = CreateVm(data: data);

        vm.UpdateModelCapabilities(
            [new ModelInfo
            {
                Id = "native:model",
                SupportedReasoningEfforts = ["low", "medium", "high"],
                DefaultReasoningEffort = "medium"
            }],
            new HashSet<string> { "native:model" });
        vm.UpdateModelCapabilities(
            [new ModelInfo
            {
                Id = "byok:model-1",
                SupportedReasoningEfforts = ["low", "high"],
                DefaultReasoningEffort = "low"
            }],
            new HashSet<string> { "byok:model-1" },
            merge: true);

        vm.PreferredModel = "byok:model-1";
        Assert.Equal("high", data.Settings.ReasoningEffort);
        vm.SyncDefaultModelSelectionFromChat("byok:model-1", "high", "long");
        Assert.Equal("high", data.Settings.ReasoningEffort);
        Assert.Equal(["Low", "High"], vm.QualityLevels!);
        Assert.Equal("Low", vm.SelectedQuality);
        Assert.Equal(["Default", "Long"], vm.ContextWindowTiers!);

        vm.PreferredModel = "native:model";

        Assert.Equal(["Low", "Medium", "High"], vm.QualityLevels!);
        Assert.Equal("High", vm.SelectedQuality);
        Assert.Equal(["Default", "Long"], vm.ContextWindowTiers!);
    }

    [Fact]
    public async Task DeleteByokEndpoint_WhenCredentialStoreUnsupported_DeletesAnyway()
    {
        var store = new FakeSecureKeyStore { IsSupported = false };
        var vm = CreateVm(store);
        vm.AddByokEndpointCommand.Execute(null);
        var endpoint = vm.SelectedByokEndpoint!;
        var model = new ByokModel { EndpointId = endpoint.Id, ModelId = "test-model" };
        vm.ByokModels.Add(model);

        await vm.DeleteByokEndpointCommand.ExecuteAsync(null);

        Assert.Equal(0, store.DeleteCallCount);
        Assert.DoesNotContain(endpoint, vm.ByokEndpoints);
        Assert.DoesNotContain(model, vm.ByokModels);
        Assert.Null(vm.SelectedByokEndpoint);
    }

    [Fact]
    public async Task DeleteByokEndpoint_MissingKey_IsSuccess()
    {
        var store = new FakeSecureKeyStore();
        var vm = CreateVm(store);
        vm.AddByokEndpointCommand.Execute(null);
        var endpoint = vm.SelectedByokEndpoint!;
        var model = new ByokModel { EndpointId = endpoint.Id, ModelId = "test-model" };
        vm.ByokModels.Add(model);
        var configurationChangeCount = 0;
        vm.ByokConfigurationChanged += () => configurationChangeCount++;

        await vm.DeleteByokEndpointCommand.ExecuteAsync(null);

        Assert.Equal(1, store.DeleteCallCount);
        Assert.DoesNotContain(endpoint, vm.ByokEndpoints);
        Assert.DoesNotContain(model, vm.ByokModels);
        Assert.Null(vm.SelectedByokEndpoint);
        Assert.Equal(1, configurationChangeCount);
    }

    [Fact]
    public async Task SaveByokCredentialStoreKey_WhenWriteFails_PreservesEntryAndShowsNoSuccess()
    {
        // A failed OS write must not look successful: the entry is preserved, a localized
        // validation message is shown, and no configuration-change event fires.
        var store = new FakeSecureKeyStore { SetException = new InvalidOperationException("store unavailable") };
        var vm = CreateVm(store);
        vm.AddByokEndpointCommand.Execute(null);
        var ep = vm.SelectedByokEndpoint!;
        ep.ApiKeyMode = ByokApiKeyMode.CredentialStore;
        vm.ByokCredentialStoreKeyEntry = "secret-that-will-not-persist";
        var configurationChangeCount = 0;
        vm.ByokConfigurationChanged += () => configurationChangeCount++;

        await vm.SaveByokCredentialStoreKeyCommand.ExecuteAsync(null);

        // Entry preserved so the user can retry without retyping.
        Assert.Equal("secret-that-will-not-persist", vm.ByokCredentialStoreKeyEntry);
        Assert.False(vm.HasByokCredentialStoreEntry);
        Assert.Equal(0, configurationChangeCount);
        Assert.True(vm.IsByokValidationVisible);
        Assert.False(string.IsNullOrEmpty(vm.ByokValidationMessage));
    }

    [Fact]
    public async Task ClearByokCredentialStoreKey_WhenDeleteFails_ShowsErrorAndDoesNotReportCleared()
    {
        // A failed OS delete must surface an error and must not report the entry as cleared or
        // fire a configuration-change event (which would make the failure look like success).
        var store = new FakeSecureKeyStore { DeleteException = new InvalidOperationException("store locked") };
        var vm = CreateVm(store);
        vm.AddByokEndpointCommand.Execute(null);
        var ep = vm.SelectedByokEndpoint!;
        ep.ApiKeyMode = ByokApiKeyMode.CredentialStore;
        var expectedKey = SecureKeyStoreFactory.EndpointKey(ep.Id);
        // Seed an entry so the "clear" path has something that should have been removed.
        await store.SetAsync(expectedKey, "seeded");
        var configurationChangeCount = 0;
        vm.ByokConfigurationChanged += () => configurationChangeCount++;

        await vm.ClearByokCredentialStoreKeyCommand.ExecuteAsync(null);

        Assert.Equal(0, configurationChangeCount);
        Assert.True(vm.IsByokValidationVisible);
        Assert.False(string.IsNullOrEmpty(vm.ByokValidationMessage));
    }

    [Fact]
    public async Task ClearByokCredentialStoreKey_MissingKey_IsIdempotentSuccess()
    {
        // Deleting an absent key is the one tolerated failure: no error, normal success path.
        var store = new FakeSecureKeyStore();
        var vm = CreateVm(store);
        vm.AddByokEndpointCommand.Execute(null);
        var ep = vm.SelectedByokEndpoint!;
        ep.ApiKeyMode = ByokApiKeyMode.CredentialStore;
        var expectedKey = SecureKeyStoreFactory.EndpointKey(ep.Id);
        Assert.False(store.Contains(expectedKey));
        var configurationChangeCount = 0;
        vm.ByokConfigurationChanged += () => configurationChangeCount++;

        await vm.ClearByokCredentialStoreKeyCommand.ExecuteAsync(null);

        Assert.Equal(1, configurationChangeCount);
        Assert.False(vm.HasByokCredentialStoreEntry);
        Assert.False(vm.IsByokValidationVisible);
    }

    [Fact]
    public void EditingByokModel_ExposesThreeVisionModes_AppliesDefaultsAndRestoresInheritance()
    {
        Loc.Load("en");
        var chatGpt = new ByokEndpoint
        {
            Id = "chatgpt-1",
            Name = "ChatGPT",
            ConnectionProviderId = ProviderCatalog.ChatGptId,
            ProviderType = "openai",
            BaseUrl = "https://chatgpt.com/backend-api/codex",
            WireApi = "responses",
            ApiKeyMode = ByokApiKeyMode.None
        };
        var custom = new ByokEndpoint
        {
            Id = "custom-1",
            Name = "LM Studio",
            ProviderType = "openai",
            BaseUrl = "http://localhost:1234/v1",
            WireApi = "completions",
            ApiKeyMode = ByokApiKeyMode.None
        };
        var chatGptModel = new ByokModel { Id = "m-chatgpt", EndpointId = chatGpt.Id, ModelId = "gpt-5.4", DisplayName = "GPT-5.4" };
        var customModel = new ByokModel { Id = "m-custom", EndpointId = custom.Id, ModelId = "qwen-vl", DisplayName = "Qwen VL" };
        var data = new AppData();
        data.Settings.ByokEndpoints.Add(chatGpt);
        data.Settings.ByokEndpoints.Add(custom);
        data.Settings.ByokModels.Add(chatGptModel);
        data.Settings.ByokModels.Add(customModel);
        using var vm = CreateVm(data: data);

        var defaultOption = vm.ByokVisionModeOptions.Single(option => option.Value is null);
        var onOption = vm.ByokVisionModeOptions.Single(option => option.Value == true);
        var offOption = vm.ByokVisionModeOptions.Single(option => option.Value == false);

        // A ChatGPT model with no choice selects Use default (On), distinct from explicit On, without recording one.
        vm.SelectedByokModel = chatGptModel;
        Assert.Same(defaultOption, vm.SelectedByokVisionModeOption);
        Assert.Equal("Use default (On)", defaultOption.DisplayName);
        Assert.Equal("On", onOption.DisplayName);
        Assert.Equal("Off", offOption.DisplayName);
        Assert.Null(vm.EditingByokModel!.SupportsVisionOverride);

        // Explicitly disabling vision on a ChatGPT model persists false and overrides the provider default.
        vm.SelectedByokVisionModeOption = offOption;
        vm.SaveByokModelCommand.Execute(null);
        Assert.False(chatGptModel.SupportsVisionOverride);
        Assert.False(ByokConfigHelper.WithProviderModelDefaults(chatGptModel, chatGpt).SupportsVision);

        // Re-opening preserves explicit Off; switching to explicit On persists true (distinct from Use default (On)).
        vm.SelectedByokModel = chatGptModel;
        Assert.Same(offOption, vm.SelectedByokVisionModeOption);
        vm.SelectedByokVisionModeOption = onOption;
        vm.SaveByokModelCommand.Execute(null);
        Assert.True(chatGptModel.SupportsVisionOverride);

        // Re-opening explicit On shows On (not Use default), and choosing Use default restores null inheritance.
        vm.SelectedByokModel = chatGptModel;
        Assert.Same(onOption, vm.SelectedByokVisionModeOption);
        Assert.Equal("Use default (On)", defaultOption.DisplayName);
        vm.SelectedByokVisionModeOption = defaultOption;
        vm.SaveByokModelCommand.Execute(null);
        Assert.Null(chatGptModel.SupportsVisionOverride);
        Assert.True(ByokConfigHelper.WithProviderModelDefaults(chatGptModel, chatGpt).SupportsVision);

        // A custom model with no choice shows Use default without an answer nobody gave, and keeps none if untouched.
        vm.SelectedByokModel = customModel;
        Assert.Same(defaultOption, vm.SelectedByokVisionModeOption);
        Assert.Equal("Use default", defaultOption.DisplayName);
        Assert.Null(vm.EditingByokModel!.SupportsVisionOverride);
        vm.EditingByokModel.DisplayName = "Qwen VL Renamed";
        vm.SaveByokModelCommand.Execute(null);
        Assert.Null(customModel.SupportsVisionOverride);

        // Enabling vision on a custom model persists true and advertises Vision in SDK capabilities.
        vm.SelectedByokModel = customModel;
        vm.SelectedByokVisionModeOption = onOption;
        vm.SaveByokModelCommand.Execute(null);
        Assert.True(customModel.SupportsVisionOverride);
        var capabilities = ByokConfigHelper.BuildModelCapabilitiesOverride(
            ByokConfigHelper.WithProviderModelDefaults(customModel, custom), contextTier: null);
        Assert.True(capabilities?.Supports?.Vision);

        // Explicitly setting Off persists false (distinct from Use default), and Use default restores null.
        vm.SelectedByokModel = customModel;
        vm.SelectedByokVisionModeOption = offOption;
        vm.SaveByokModelCommand.Execute(null);
        Assert.False(customModel.SupportsVisionOverride);

        vm.SelectedByokModel = customModel;
        Assert.Same(offOption, vm.SelectedByokVisionModeOption);
        vm.SelectedByokVisionModeOption = defaultOption;
        vm.SaveByokModelCommand.Execute(null);
        Assert.Null(customModel.SupportsVisionOverride);
    }

    [Fact]
    public void EditingByokModel_UseDefaultReturnsToTheCatalogAnswer_ForThatModelOnly()
    {
        Loc.Load("en");
        var chatGpt = ChatGptConnectionTests.ChatGptEndpoint("chatgpt-1");
        var textOnly = new ByokModel
        {
            Id = "m-text-only", EndpointId = chatGpt.Id, ModelId = "text-only", DisplayName = "Text only", SupportsVision = false
        };
        var data = new AppData();
        data.Settings.ByokEndpoints.Add(chatGpt);
        data.Settings.ByokModels.Add(textOnly);
        using var vm = CreateVm(data: data);
        var defaultOption = vm.ByokVisionModeOptions.Single(option => option.Value is null);
        var onOption = vm.ByokVisionModeOptions.Single(option => option.Value == true);

        // What the catalog reported is the default, not a choice the person made.
        vm.SelectedByokModel = textOnly;
        Assert.Same(defaultOption, vm.SelectedByokVisionModeOption);
        Assert.Equal("Use default (Off)", defaultOption.DisplayName);
        vm.SelectedByokVisionModeOption = onOption;
        Assert.Equal("Use default (Off)", defaultOption.DisplayName);
        vm.SaveByokModelCommand.Execute(null);
        Assert.True(ByokConfigHelper.WithProviderModelDefaults(textOnly, chatGpt).SupportsVision);

        // Use default goes back to that answer instead of the connection's On.
        vm.SelectedByokModel = textOnly;
        Assert.Same(onOption, vm.SelectedByokVisionModeOption);
        vm.SelectedByokVisionModeOption = defaultOption;
        Assert.Equal("Use default (Off)", defaultOption.DisplayName);
        vm.SaveByokModelCommand.Execute(null);
        Assert.False(ByokConfigHelper.WithProviderModelDefaults(textOnly, chatGpt).SupportsVision);

        // The answer describes one model: another ID loses it, and typing the original back restores it.
        vm.SelectedByokModel = textOnly;
        vm.DuplicateByokModelCommand.Execute(null);
        Assert.Equal("Use default (Off)", defaultOption.DisplayName);
        vm.EditingByokModel!.ModelId = "another-model";
        Assert.Equal("Use default (On)", defaultOption.DisplayName);
        vm.EditingByokModel.ModelId = "text-only";
        Assert.Equal("Use default (Off)", defaultOption.DisplayName);
        vm.EditingByokModel.ModelId = "another-model";
        vm.SaveByokModelCommand.Execute(null);
        var copy = data.Settings.ByokModels.Single(model => model.ModelId == "another-model");
        Assert.True(ByokConfigHelper.WithProviderModelDefaults(copy, chatGpt).SupportsVision);
        Assert.False(ByokConfigHelper.WithProviderModelDefaults(textOnly, chatGpt).SupportsVision);
    }

    [Fact]
    public void EditingByokModel_SwitchingEndpointUpdatesDefaultLabel_WithoutOverridingExplicitChoice()
    {
        Loc.Load("en");
        var custom = new ByokEndpoint { Id = "custom-1", Name = "Local", BaseUrl = "http://localhost:1234/v1" };
        var chatGpt = new ByokEndpoint
        {
            Id = "chatgpt-1",
            Name = "ChatGPT",
            ConnectionProviderId = ProviderCatalog.ChatGptId,
            ProviderType = "openai",
            BaseUrl = "https://chatgpt.com/backend-api/codex",
            WireApi = "responses",
            ApiKeyMode = ByokApiKeyMode.None
        };
        var data = new AppData();
        data.Settings.ByokEndpoints.Add(custom);
        data.Settings.ByokEndpoints.Add(chatGpt);
        using var vm = CreateVm(data: data);

        var defaultOption = vm.ByokVisionModeOptions.Single(option => option.Value is null);
        var onOption = vm.ByokVisionModeOptions.Single(option => option.Value == true);
        var offOption = vm.ByokVisionModeOptions.Single(option => option.Value == false);

        vm.AddByokModelCommand.Execute(null);
        Assert.Equal(custom.Id, vm.EditingByokModel!.EndpointId);
        Assert.Same(defaultOption, vm.SelectedByokVisionModeOption);
        Assert.Equal("Use default", defaultOption.DisplayName);
        Assert.Null(vm.EditingByokModel.SupportsVisionOverride);

        // Switching to ChatGPT updates the Use default label while remaining unset (null).
        vm.EditingByokModel.EndpointId = chatGpt.Id;
        Assert.Same(defaultOption, vm.SelectedByokVisionModeOption);
        Assert.Equal("Use default (On)", defaultOption.DisplayName);
        Assert.Null(vm.EditingByokModel.SupportsVisionOverride);

        // Switching back to custom takes that answer out of the Use default label.
        vm.EditingByokModel.EndpointId = custom.Id;
        Assert.Same(defaultOption, vm.SelectedByokVisionModeOption);
        Assert.Equal("Use default", defaultOption.DisplayName);
        Assert.Null(vm.EditingByokModel.SupportsVisionOverride);

        // Explicit On carries across endpoint changes and duplication while the default label still tracks the endpoint.
        vm.SelectedByokVisionModeOption = onOption;
        Assert.True(vm.EditingByokModel.SupportsVisionOverride);
        vm.EditingByokModel.EndpointId = chatGpt.Id;
        Assert.Same(onOption, vm.SelectedByokVisionModeOption);
        Assert.Equal("Use default (On)", defaultOption.DisplayName);
        Assert.True(vm.EditingByokModel.SupportsVisionOverride);
        vm.EditingByokModel.EndpointId = custom.Id;
        Assert.Same(onOption, vm.SelectedByokVisionModeOption);
        Assert.Equal("Use default", defaultOption.DisplayName);
        Assert.True(vm.EditingByokModel.SupportsVisionOverride);
        vm.DuplicateByokModelCommand.Execute(null);
        Assert.Same(onOption, vm.SelectedByokVisionModeOption);
        Assert.True(vm.EditingByokModel!.SupportsVisionOverride);

        // Explicit Off carries across endpoint changes too, and selecting Use default restores inheritance.
        vm.SelectedByokVisionModeOption = offOption;
        vm.EditingByokModel.EndpointId = chatGpt.Id;
        Assert.Same(offOption, vm.SelectedByokVisionModeOption);
        Assert.False(vm.EditingByokModel.SupportsVisionOverride);
        vm.SelectedByokVisionModeOption = defaultOption;
        Assert.Same(defaultOption, vm.SelectedByokVisionModeOption);
        Assert.Equal("Use default (On)", defaultOption.DisplayName);
        Assert.Null(vm.EditingByokModel.SupportsVisionOverride);

        // Starting AddByokModel when ChatGPT is the default endpoint starts at Use default (On) and tracks endpoint switches.
        vm.CloseByokModelCommand.Execute(null);
        var chatGptFirstData = new AppData();
        chatGptFirstData.Settings.ByokEndpoints.Add(chatGpt);
        chatGptFirstData.Settings.ByokEndpoints.Add(custom);
        using var chatGptFirstVm = CreateVm(data: chatGptFirstData);
        var chatGptDefaultOption = chatGptFirstVm.ByokVisionModeOptions.Single(option => option.Value is null);
        chatGptFirstVm.AddByokModelCommand.Execute(null);
        Assert.Equal(chatGpt.Id, chatGptFirstVm.EditingByokModel!.EndpointId);
        Assert.Same(chatGptDefaultOption, chatGptFirstVm.SelectedByokVisionModeOption);
        Assert.Equal("Use default (On)", chatGptDefaultOption.DisplayName);
        Assert.Null(chatGptFirstVm.EditingByokModel.SupportsVisionOverride);

        chatGptFirstVm.EditingByokModel.EndpointId = custom.Id;
        Assert.Same(chatGptDefaultOption, chatGptFirstVm.SelectedByokVisionModeOption);
        Assert.Equal("Use default", chatGptDefaultOption.DisplayName);
        Assert.Null(chatGptFirstVm.EditingByokModel.SupportsVisionOverride);
    }
}
