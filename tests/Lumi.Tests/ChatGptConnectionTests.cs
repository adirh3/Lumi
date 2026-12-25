using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Copilot;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Byok;
using Xunit;

namespace Lumi.Tests;

public sealed class ChatGptConnectionTests
{
    [Fact]
    public void Catalog_OffersChatGptAtTheTopAsASignInOnlyPlan()
    {
        var recommended = ProviderCatalog.All.Where(profile => profile.Category == ProviderCategory.Recommended).ToList();
        Assert.Equal(["copilot", "chatgpt"], recommended.Select(profile => profile.Id));
        var chatGpt = ProviderCatalog.Find(ProviderCatalog.ChatGptId)!;
        Assert.True(chatGpt.IsChatGpt);
        Assert.True(chatGpt.HasBrowserSignIn);
        Assert.Equal(ProviderOAuthKind.ChatGpt, chatGpt.OAuth);
        Assert.Equal("responses", chatGpt.WireApi);
        Assert.Equal(ChatGptAuthService.UsageUrl, chatGpt.UsageUrl);
    }

    [Fact]
    public void Catalog_NeverMistakesAnOpenAiApiKeyEndpointForChatGpt()
        => Assert.Equal("openai", ProviderCatalog.FromUrl("https://api.openai.com/v1")?.Id);

    [Fact]
    public async Task ProviderConfig_RoutesChatGptThroughTheBridgeWithoutItsStoredToken()
    {
        var keys = new FakeSecureKeyStore();
        var endpoint = ChatGptEndpoint("routed");
        var model = new ByokModel { MaxPromptTokens = 9000 };
        await keys.SetAsync(SecureKeyStoreFactory.EndpointKey(endpoint.Id), "stored-refresh-token");

        var provider = ByokConfigHelper.BuildProviderConfig(endpoint, model, keys);

        Assert.StartsWith("http://127.0.0.1:", provider.BaseUrl);
        Assert.EndsWith("/chatgpt/routed/v1", provider.BaseUrl);
        Assert.Equal("responses", provider.WireApi);
        Assert.Equal("openai", provider.Type);
        Assert.Equal(9000, provider.MaxPromptTokens);
        Assert.NotEqual("stored-refresh-token", provider.ApiKey);
        Assert.Null(provider.Headers);
    }

    [Fact]
    public async Task ResolveSessionModelRoute_DoesNotThrowOrStartBridgeForExpiredChatGptEndpoint()
    {
        var endpoint = ChatGptEndpoint("expired-plan");
        endpoint.CredentialExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var model = new ByokModel { Id = "gpt-plan", EndpointId = endpoint.Id, ModelId = "gpt-5.4", DisplayName = "GPT-5.4" };
        var settings = new UserSettings { ByokEndpoints = [endpoint], ByokModels = [model] };

        // Pure metadata resolution succeeds without starting the loopback bridge or throwing on expiry.
        var route = ByokConfigHelper.ResolveSessionModelRoute(settings, ByokConfigHelper.BuildModelToken(model));
        Assert.True(route.IsByok);
        Assert.False(route.IsInvalidByok);
        Assert.Equal("lumi-byok-expired-plan/gpt-plan", route.SessionModelId);

        // Building an actual provider config still rejects the expired sign-in cleanly.
        var keys = new FakeSecureKeyStore();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => route.BuildProviderConfigAsync(keys));
        Assert.Empty((await ByokConfigHelper.BuildSessionCatalogAsync(settings, keys)).Providers);
        var selectedError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ByokConfigHelper.BuildSessionCatalogAsync(settings, keys, activeModelToken: route.SelectionToken));
        Assert.Equal(error.Message, selectedError.Message);
    }

    [Fact]
    public void ProviderConfig_AsksToSignInAgainOnceChatGptSignInExpired()
    {
        Loc.Load("en");
        var endpoint = ChatGptEndpoint("expired");
        endpoint.CredentialExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);

        var error = Assert.Throws<InvalidOperationException>(() => ByokConfigHelper.BuildProviderConfig(endpoint));
        Assert.Equal(Loc.Get("ChatGpt_SignInExpired"), error.Message);
    }

    [Fact]
    public void Snapshot_KeepsTheHostIdAndTheSignedInAccount()
    {
        var source = new AppData();
        source.Settings.ChatGptHostId = "urn:uuid:host";
        source.Settings.ByokEndpoints.Add(ChatGptEndpoint("saved"));

        var snapshot = AppDataSnapshotFactory.CreateIndexSnapshot(source);

        Assert.Equal("urn:uuid:host", snapshot.Settings.ChatGptHostId);
        var account = Assert.Single(snapshot.Settings.ByokEndpoints).Account!;
        Assert.NotSame(source.Settings.ByokEndpoints[0].Account, account);
        Assert.Equal(("oaiapp_test", "user-123", "ada@example.com"), (account.ClientId, account.Subject, account.Email));
    }

    [Fact]
    public async Task Catalog_ReadsVisionModalitiesAndDefaultsSavedChatGptModelsToVisionAndFullContext()
    {
        using var json = System.Text.Json.JsonDocument.Parse("""
            {"models":[
              {"slug":"gpt-6.2-sol","display_name":"GPT-6.2-Sol","visibility":"list","context_window":500000,"input_modalities":["text","image"]},
              {"slug":"text-only","display_name":"Text Only","visibility":"list","context_window":128000,"input_modalities":["text"]},
              {"slug":"legacy","display_name":"Legacy","visibility":"list","context_window":272000}
            ]}
            """);
        var parsed = ChatGptAuthService.ParseModels(json.RootElement);
        Assert.Equal([true, false, null], parsed.Select(m => m.SupportsVision));

        var endpoint = ChatGptEndpoint("plan-cap");
        var saved = new ByokModel
        {
            Id = "m1", EndpointId = endpoint.Id, ModelId = "gpt-6.2-sol", DisplayName = "GPT-6.2-Sol",
            DefaultContextWindowTokens = 500_000, SupportsReasoningEffort = true
        };
        var textOnly = new ByokModel
        {
            Id = "m2", EndpointId = endpoint.Id, ModelId = "text-only", DisplayName = "Text Only",
            DefaultContextWindowTokens = 128_000, SupportsVision = false
        };
        var settings = new UserSettings { ByokEndpoints = [endpoint], ByokModels = [saved, textOnly] };
        var keys = new FakeSecureKeyStore();

        var route = ByokConfigHelper.ResolveSessionModelRoute(settings, ByokConfigHelper.BuildModelToken(saved));
        Assert.True(route.ByokModel!.SupportsVision);
        var caps = ByokConfigHelper.BuildModelCapabilitiesOverride(route.ByokModel, null);
        Assert.True(caps?.Supports?.Vision);
        Assert.Equal(500_000, caps?.Limits?.MaxContextWindowTokens);

        var catalog = await ByokConfigHelper.BuildSessionCatalogAsync(settings, keys, activeModelToken: route.SelectionToken);
        var config = SessionConfigBuilder.Build(null, route.SessionModelId, null, null, [], [], [], null, null, null, null,
            byokCatalog: catalog, disableGitHubCapi: true);
        var primary = Assert.Single(config.Inference.Models!, m => m.Id == saved.Id);
        Assert.Equal(500_000, primary.MaxContextWindowTokens);
        Assert.Equal(500_000, primary.MaxPromptTokens);
        Assert.True(primary.Capabilities?.Supports?.Vision);

        var sibling = Assert.Single(config.Inference.Models!, m => m.Id == textOnly.Id);
        Assert.Equal(128_000, sibling.MaxContextWindowTokens);
        Assert.Equal(128_000, sibling.MaxPromptTokens);
        Assert.False(sibling.Capabilities?.Supports?.Vision);

        var snapshot = AppDataSnapshotFactory.CreateIndexSnapshot(new AppData { Settings = settings });
        Assert.Equal(false, snapshot.Settings.ByokModels.Single(m => m.Id == textOnly.Id).SupportsVision);
    }

    [Fact]
    public void SetModelOptions_UpdatesEffectiveMaxPromptTokensAcrossByokContextTiers()
    {
        var model = new ByokModel
        {
            Id = "astra",
            ModelId = "gpt-6.2-astra",
            DisplayName = "Astra",
            DefaultContextWindowTokens = 272_000,
            LongContextWindowTokens = 922_000,
            SupportsReasoningEffort = true,
            SupportsVision = true
        };

        var defaultOpts = SessionConfigBuilder.CreateSetModelOptions(
            ByokConfigHelper.BuildModelToken(model), "high", ModelContextWindowTiers.Default,
            ByokConfigHelper.BuildModelCapabilitiesOverride(model, ModelContextWindowTiers.Default), model);
        var longOpts = SessionConfigBuilder.CreateSetModelOptions(
            ByokConfigHelper.BuildModelToken(model), "high", ModelContextWindowTiers.LongContext,
            ByokConfigHelper.BuildModelCapabilitiesOverride(model, ModelContextWindowTiers.LongContext), model);

        Assert.Equal(272_000, defaultOpts.ModelCapabilities?.Limits?.MaxPromptTokens);
        Assert.Equal(272_000, defaultOpts.ModelCapabilities?.Limits?.MaxContextWindowTokens);
        Assert.Equal(922_000, longOpts.ModelCapabilities?.Limits?.MaxPromptTokens);
        Assert.Equal(922_000, longOpts.ModelCapabilities?.Limits?.MaxContextWindowTokens);
        // The runtime would apply this model's answers to the session's sub-agents, whatever their own model.
        Assert.Null(longOpts.ModelCapabilities?.Supports);

        // Explicit MaxPromptTokens still wins over the derived context window.
        model.MaxPromptTokens = 100_000;
        var capped = SessionConfigBuilder.CreateSetModelOptions(
            ByokConfigHelper.BuildModelToken(model), "high", ModelContextWindowTiers.LongContext,
            ByokConfigHelper.BuildModelCapabilitiesOverride(model, ModelContextWindowTiers.LongContext), model);
        Assert.Equal(100_000, capped.ModelCapabilities?.Limits?.MaxPromptTokens);

        // Without a context size, that limit stays in the session's catalog, so sub-agents keep their own.
        model.DefaultContextWindowTokens = model.LongContextWindowTokens = null;
        var promptLimitOnly = SessionConfigBuilder.CreateSetModelOptions(
            ByokConfigHelper.BuildModelToken(model), "high", null,
            ByokConfigHelper.BuildModelCapabilitiesOverride(model, null), model);
        Assert.Null(promptLimitOnly.ModelCapabilities);
    }

    internal static ByokEndpoint ChatGptEndpoint(string id) => new()
    {
        Id = id,
        Name = "ChatGPT",
        ConnectionProviderId = ProviderCatalog.ChatGptId,
        ProviderType = "openai",
        BaseUrl = ChatGptAuthService.ApiBaseUrl,
        WireApi = "responses",
        ApiKeyMode = ByokApiKeyMode.CredentialStore,
        Account = new ByokAccount { ClientId = "oaiapp_test", Subject = "user-123", Email = "ada@example.com" },
    };
}
