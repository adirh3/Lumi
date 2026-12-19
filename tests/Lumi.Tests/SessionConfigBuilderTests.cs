using System.Collections.Generic;
using System.Text.Json;
using Microsoft.Copilot;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lumi.Tests;

[Trait("Category", "CoreQA")]
public sealed class SessionConfigBuilderTests
{
    [Fact]
    public async Task ByokChat_RegistersOnlyEnabledModelsOnItsEndpointWithTheirOwnLimits()
    {
        var endpoint = new ByokEndpoint
        {
            Id = "foundry", Name = "Foundry", ProviderType = "openai", BaseUrl = "https://foundry.example/v1",
            WireApi = "responses", ApiKeyMode = ByokApiKeyMode.None
        };
        var astra = new ByokModel
        {
            Id = "astra", EndpointId = endpoint.Id, ModelId = "astra-deployment",
            DisplayName = "Astra", MaxPromptTokens = 100_000
        };
        var sol = new ByokModel
        {
            Id = "sol", EndpointId = endpoint.Id, ModelId = "sol-deployment", DisplayName = "Sol",
            MaxPromptTokens = 35_000, MaxOutputTokens = 4_000, DefaultContextWindowTokens = 50_000
        };
        var settings = new UserSettings
        {
            ByokEndpoints =
            [
                endpoint,
                new() { Id = "unrelated", Name = "Another account", ProviderType = "openai",
                    BaseUrl = endpoint.BaseUrl, WireApi = "responses", ApiKeyMode = ByokApiKeyMode.None }
            ],
            ByokModels =
            [
                astra, sol,
                new() { Id = "disabled", EndpointId = endpoint.Id, ModelId = "disabled", DisplayName = "Disabled", IsEnabled = false },
                new() { Id = "other", EndpointId = "unrelated", ModelId = "not-ours", DisplayName = "Other" },
                new() { Id = "invalid", EndpointId = endpoint.Id, ModelId = "", DisplayName = "Invalid" }
            ]
        };
        var route = ByokConfigHelper.ResolveSessionModelRoute(settings, ByokConfigHelper.BuildModelToken(astra));
        Assert.True(route.IsByok);
        var catalog = await ByokConfigHelper.BuildSessionCatalogAsync(settings, activeModelToken: route.SelectionToken);
        var config = SessionConfigBuilder.Build(null, route.SessionModelId, null, null, [], [], [], null, null, null, null,
            byokCatalog: catalog, disableGitHubCapi: true);
        Assert.Equal(route.SessionModelId, config.Model);
        Assert.False(config.GitHub.Capi!.Enabled);
        Assert.Equal(2, config.Inference.Providers!.Count);
        var foundryProvider = Assert.Single(config.Inference.Providers!, p => p.Name == ByokConfigHelper.GetSessionProviderName(endpoint.Id));
        Assert.Equal(endpoint.BaseUrl, foundryProvider.BaseUrl);
        Assert.Collection(config.Inference.Models!.Where(m => m.Provider == foundryProvider.Name),
            primary => Assert.Equal(100_000, primary.MaxPromptTokens),
            alternate =>
            {
                Assert.Equal(foundryProvider.Name, alternate.Provider);
                Assert.Equal(sol.Id, alternate.Id);
                Assert.Equal(sol.ModelId, alternate.WireModel);
                Assert.Equal(35_000, alternate.MaxPromptTokens);
                Assert.Equal(4_000, alternate.MaxOutputTokens);
                Assert.Equal(50_000, alternate.Capabilities?.Limits?.MaxContextWindowTokens);
            });
        Assert.Null(ByokConfigHelper.ResolveSubagentModel(catalog.RegisteredModels, "Disabled"));
        Assert.Equal(
            $"{ByokConfigHelper.GetSessionProviderName("unrelated")}/other",
            ByokConfigHelper.ResolveSubagentModel(catalog.RegisteredModels, "Other"));
    }

    [Fact]
    public void ByokSubagentAliases_PreferADeploymentAndDoNotGuessAnAmbiguousDisplayName()
    {
        ByokModel[] models =
        [
            new() { Id = "one", ModelId = "model-one", DisplayName = "Shared" },
            new() { Id = "two", ModelId = "model-two", DisplayName = "Shared" },
            new() { Id = "three", ModelId = "Shared", DisplayName = "Third" }
        ];
        Assert.Null(ByokConfigHelper.ResolveSubagentModel(models[..2], "Shared"));
        Assert.Equal("lumi-byok/three", ByokConfigHelper.ResolveSubagentModel(models, "Shared"));
        Assert.Equal("lumi-byok/two", ByokConfigHelper.ResolveSubagentModel(models, "byok:two"));
    }

    [Theory]
    [InlineData("create")]
    [InlineData("resume")]
    [InlineData("lightweight")]
    public void SessionTelemetry_IsDisabledWithoutDisablingHistory(string sessionKind)
    {
        var config = BuildWithTools(sessionKind, []);

        Assert.False(config.GitHub.TelemetryEnabled);
        Assert.Equal(sessionKind != "lightweight", config.State.EnableCrossSessionStore);
        Assert.Equal(sessionKind != "lightweight", config.State.InfiniteSessions!.Enabled);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("resume")]
    [InlineData("lightweight")]
    public void FileChangeTracking_IsOnForChatSessionsOnly(string sessionKind)
    {
        var config = BuildWithTools(sessionKind, []);

        // A chat's session captures the files its agent changes, so an edit can put them back; a
        // helper session changes no files.
        Assert.Equal(sessionKind != "lightweight", config.Filesystem.TrackFileChanges == true);
    }

    [Fact]
    public async Task ReadOnlyResume_CarriesTheCatalogWithoutSelectingAModelOrLoadingTools()
    {
        var endpoint = new ByokEndpoint
        {
            Id = "fixture-account", Name = "Fixture account", ProviderType = "openai",
            BaseUrl = "https://models.example.test/v1", ApiKeyMode = ByokApiKeyMode.None,
        };
        var settings = new UserSettings
        {
            ByokEndpoints = [endpoint],
            ByokModels = [new() { Id = "fixture", EndpointId = endpoint.Id, ModelId = "provider-model", DisplayName = "Fixture" }],
        };

        var config = SessionConfigBuilder.BuildForReadOnlyResume(
            byokCatalog: await ByokConfigHelper.BuildSessionCatalogAsync(settings), disableGitHubCapi: true);

        var sessionProvider = Assert.Single(config.Inference.Providers!);
        var sessionModel = Assert.Single(config.Inference.Models!);
        Assert.Equal(endpoint.BaseUrl, sessionProvider.BaseUrl);
        Assert.Equal(sessionProvider.Name, sessionModel.Provider);
        Assert.Equal("provider-model", sessionModel.WireModel);
        Assert.Null(config.Model);
        Assert.False(config.GitHub.Capi!.Enabled);
        Assert.Null(config.SystemMessage);
        Assert.True(config.Tools.Definitions is null or { Count: 0 });
        Assert.True(config.Mcp.Servers is null or { Count: 0 });
        Assert.False(config.EnableConfigDiscovery);
        Assert.True(config.Filesystem.TrackFileChanges);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("resume")]
    [InlineData("lightweight")]
    public async Task LumiTools_PreloadWithoutChangingTheirContract(string sessionKind)
    {
        using var cts = new CancellationTokenSource();
        var arguments = new AIFunctionArguments { ["text"] = "receipt" };
        var metadata = new object();
        var original = AIFunctionFactory.Create(
            (string text, AIFunctionArguments actualArguments, CancellationToken cancellationToken, int repeat = 2) =>
            {
                Assert.Same(arguments, actualArguments);
                Assert.Equal(cts.Token, cancellationToken);
                return string.Concat(Enumerable.Repeat(text, repeat));
            },
            new AIFunctionFactoryOptions
            {
                Name = "lumi_test_tool",
                Description = "Return a diagnostic receipt.",
                AdditionalProperties = new Dictionary<string, object?>
                {
                    ["defer"] = CopilotToolDefer.Auto,
                    ["skip_permission"] = true,
                    ["test_metadata"] = metadata
                }
            });

        var config = BuildWithTools(sessionKind, [original]);
        var tool = Assert.IsAssignableFrom<AIFunction>(Assert.Single(config.Tools.Definitions!));

        Assert.Equal(original.Name, tool.Name);
        Assert.Equal(original.Description, tool.Description);
        Assert.Equal(original.JsonSchema.GetRawText(), tool.JsonSchema.GetRawText());
        Assert.Equal(original.ReturnJsonSchema?.GetRawText(), tool.ReturnJsonSchema?.GetRawText());
        Assert.Same(original.JsonSerializerOptions, tool.JsonSerializerOptions);
        Assert.Same(original.UnderlyingMethod, tool.UnderlyingMethod);
        Assert.Equal(CopilotToolDefer.Never,
            Assert.IsType<CopilotToolDefer>(tool.AdditionalProperties["defer"]));
        Assert.True(Assert.IsType<bool>(tool.AdditionalProperties["skip_permission"]));
        Assert.Same(metadata, tool.AdditionalProperties["test_metadata"]);
        Assert.Equal(CopilotToolDefer.Auto,
            Assert.IsType<CopilotToolDefer>(original.AdditionalProperties["defer"]));
        Assert.Null(config.Tools.Search);

        var result = await tool.InvokeAsync(arguments, cts.Token);
        Assert.Equal("receiptreceipt", Assert.IsType<JsonElement>(result).GetString());
    }

    [Fact]
    public async Task PreloadedLumiTools_PropagateErrorsAndCancellation()
    {
        var failure = new InvalidOperationException("Tool failed.");
        string Invoke(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw failure;
        }

        var original = AIFunctionFactory.Create(Invoke, "failing_tool", "Diagnostic failure.");
        var config = BuildWithTools("create", [original]);
        var tool = Assert.IsAssignableFrom<AIFunction>(Assert.Single(config.Tools.Definitions!));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => tool.InvokeAsync().AsTask());
        Assert.Same(failure, error);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => tool.InvokeAsync(cancellationToken: cts.Token).AsTask());
        Assert.Equal(cts.Token, cancelled.CancellationToken);
    }

    private static SessionOptionsBase BuildWithTools(string sessionKind, List<AIFunction> tools) =>
        sessionKind switch
        {
            "create" => SessionConfigBuilder.Build(
                "prompt", null, null, null, [], [], tools, null, null, null, null),
            "resume" => SessionConfigBuilder.BuildForResume(
                "prompt", null, null, null, [], [], tools, null, null, null, null),
            "lightweight" => SessionConfigBuilder.BuildLightweight(new LightweightSessionOptions
            {
                SystemPrompt = "prompt",
                Tools = tools
            }),
            _ => throw new ArgumentOutOfRangeException(nameof(sessionKind))
        };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InstalledPlugins_ReachSessionsOnlyOnceDiscoveryIsResolved(bool resume)
    {
        List<string> plugins = [@"C:\copilot-home\installed-plugins\awesome-copilot\azure"];
        SessionOptionsBase Build(bool discovery) => resume
            ? SessionConfigBuilder.BuildForResume(
                "prompt", null, null, null, [], [], [], null, null, null, null,
                enableCapabilityDiscovery: discovery, pluginDirectories: plugins)
            : SessionConfigBuilder.Build(
                "prompt", null, null, null, [], [], [], null, null, null, null,
                enableCapabilityDiscovery: discovery, pluginDirectories: plugins);

        // Lumi's sessions use their own config folder, so the runtime only loads what plugins
        // install when it is told where they are.
        Assert.Equal(plugins, Build(discovery: true).Plugins.Directories);
        // Plugin MCP servers start on load; until discovery is resolved they must stay out.
        Assert.Null(Build(discovery: false).Plugins.Directories);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnresolvedExternalDiscovery_DoesNotDisableTheLumiProvider(bool resume)
    {
        var provider = new LumiSkillProvider(_ =>
            System.Threading.Tasks.Task.FromResult<IReadOnlyList<Skill>>([]));
        SessionOptionsBase config = resume
            ? SessionConfigBuilder.BuildForResume(
                "prompt", null, null, null, [@"C:\external-skills"], [], [], null, null, null, null,
                enableCapabilityDiscovery: false, skillProvider: provider)
            : SessionConfigBuilder.Build(
                "prompt", null, null, null, [@"C:\external-skills"], [], [], null, null, null, null,
                enableCapabilityDiscovery: false, skillProvider: provider);

        Assert.True(config.Skills.Enabled);
        Assert.False(config.EnableConfigDiscovery);
        Assert.Null(config.Skills.Directories);
        Assert.Empty(config.Skills.IncludedBuiltinSkills!);
    }

    [Fact]
    public void SkillProvider_ReachesCreateAndResumeWithoutReplacingNativeSkillRoots()
    {
        var provider = new LumiSkillProvider(_ =>
            System.Threading.Tasks.Task.FromResult<IReadOnlyList<Skill>>([]));
        var roots = new List<string> { @"C:\native-skills" };
        var created = SessionConfigBuilder.Build(
            "prompt", null, null, null, roots, [], [], null, null, null, null,
            skillProvider: provider);
        var resumed = SessionConfigBuilder.BuildForResume(
            "prompt", null, null, null, roots, [], [], null, null, null, null,
            skillProvider: provider);

#pragma warning disable GHCP001 // The trial intentionally exercises the SDK's experimental provider binding.
        Assert.IsAssignableFrom<ISkillProvider>(provider);
        Assert.Same(provider, created.Skills.Provider);
        Assert.Same(provider, resumed.Skills.Provider);
#pragma warning restore GHCP001
        Assert.Equal(roots, created.Skills.Directories);
        Assert.Equal(roots, resumed.Skills.Directories);
        Assert.DoesNotContain("builtin:skill", created.Tools.ExcludedTools!);
        Assert.DoesNotContain("builtin:skill", resumed.Tools.ExcludedTools!);
    }

    [Fact]
    public void McpToolTimeout_ReachesBothCreateAndResumeConfigurations()
    {
        var data = new AppData
        {
            Settings = new UserSettings { McpToolTimeoutSeconds = 600 },
            McpServers = [new McpServer { Name = "local", Command = "node" }]
        };
        using var plan = McpSessionPlanner.Build(
            data, @"C:\repo", Lumi.Services.Capabilities.CapabilitySnapshot.Empty, new Chat(), null, null);

        var created = SessionConfigBuilder.Build(
            systemPrompt: "prompt", model: null, workingDirectory: @"C:\repo", mcpPlan: plan,
            skillDirectories: null, customAgents: [], tools: [], reasoningEffort: null,
            userInputHandler: null, onPermission: null, hooks: null);
        var resumed = SessionConfigBuilder.BuildForResume(
            systemPrompt: "prompt", model: null, workingDirectory: @"C:\repo", mcpPlan: plan,
            skillDirectories: null, customAgents: [], tools: [], reasoningEffort: null,
            userInputHandler: null, onPermission: null, hooks: null);

        Assert.Equal(600_000, created.Mcp.Servers!["local"].Timeout);
        Assert.Equal(600_000, resumed.Mcp.Servers!["local"].Timeout);
        Assert.Same(plan.Servers, created.Mcp.Servers);
        Assert.Same(plan.Servers, resumed.Mcp.Servers);
        Assert.Null(created.Tools.Search);
        Assert.Null(resumed.Tools.Search);
    }

    [Fact]
    public void Build_UsesLumiCopilotConfigDir()
    {
        const string workDir = @"C:\Repo";

        var config = SessionConfigBuilder.Build(
            systemPrompt: "prompt",
            model: "gpt-5.4",
            workingDirectory: workDir,
            mcpPlan: new McpSessionPlan([], []),
           skillDirectories: null,
            customAgents: [],
            tools: [],
            reasoningEffort: null,
            userInputHandler: null,
            onPermission: null,
            hooks: null);

        Assert.Equal(workDir, config.WorkingDirectory);
        Assert.Equal(DataStore.CopilotConfigDir, config.ConfigDirectory);
        Assert.NotEqual(workDir, config.ConfigDirectory);
        // Capability discovery is delegated to the Copilot runtime.
        Assert.True(config.EnableConfigDiscovery);
        Assert.True(config.Skills.Enabled);
#pragma warning disable GHCP001
        Assert.Equal(NativeBrowserLogic.IsEmbeddedBrowserAvailable
            && CopilotExtensionLaunchProvider.NodePath is not null, config.Extensions.Enabled);
        Assert.Equal(config.Extensions.Enabled == true ? CopilotService.BundledExtensionSdkPath : null,
            config.Extensions.SdkPath);
        Assert.Equal(NativeBrowserLogic.IsEmbeddedBrowserAvailable, config.Mcp.EnableApps);
        Assert.Equal(NativeBrowserLogic.IsEmbeddedBrowserAvailable, config.Canvases.RequestRenderer);
#pragma warning restore GHCP001
        Assert.Null(config.Skills.Directories);
        Assert.NotNull(config.Mcp.Servers);
        Assert.Empty(config.Mcp.Servers!);
        Assert.Contains("builtin:web_fetch", config.Tools.ExcludedTools!);
        Assert.Contains("builtin:browser", config.Tools.ExcludedTools!);
        Assert.Contains("builtin:ask_user", config.Tools.ExcludedTools!);
        Assert.DoesNotContain("builtin:web_search", config.Tools.ExcludedTools!);
    }

    [Fact]
    public void Build_WithUnresolvedCapabilities_DisablesRuntimeDiscovery()
    {
        // Config discovery starts every MCP server not named in DisabledMcpServers, and that list
        // is derived from the capability snapshot. Building from an unresolved snapshot would
        // therefore start the servers the user deselected, so discovery must fail closed.
        var config = SessionConfigBuilder.Build(
            systemPrompt: "prompt",
            model: "gpt-5.4",
            workingDirectory: @"C:\Repo",
            mcpPlan: new McpSessionPlan([], []),
            skillDirectories: [@"C:\Users\me\.copilot\skills"],
            customAgents: [],
            tools: [],
            reasoningEffort: null,
            userInputHandler: null,
            onPermission: null,
            hooks: null,
            enableCapabilityDiscovery: false);

        Assert.False(config.EnableConfigDiscovery);
        Assert.False(config.Skills.Enabled);
        Assert.Null(config.Skills.Directories);
        Assert.False(config.Extensions.Enabled);
        Assert.Null(config.Extensions.SdkPath);
    }

    [Fact]
    public void BuildForResume_WithUnresolvedCapabilities_DisablesRuntimeDiscovery()
    {
        var config = SessionConfigBuilder.BuildForResume(
            systemPrompt: "prompt",
            model: "gpt-5.4",
            workingDirectory: @"C:\Repo",
            mcpPlan: new McpSessionPlan([], []),
            skillDirectories: [@"C:\Users\me\.copilot\skills"],
            customAgents: [],
            tools: [],
            reasoningEffort: null,
            userInputHandler: null,
            onPermission: null,
            hooks: null,
            enableCapabilityDiscovery: false);

        Assert.False(config.EnableConfigDiscovery);
        Assert.False(config.Skills.Enabled);
        Assert.Null(config.Skills.Directories);
        Assert.False(config.Extensions.Enabled);
        Assert.Null(config.Extensions.SdkPath);
    }

    [Fact]
    public void BuildForResume_UsesLumiCopilotConfigDir()
    {
        const string workDir = @"C:\Repo";

        var config = SessionConfigBuilder.BuildForResume(
            systemPrompt: "prompt",
            model: "gpt-5.4",
            workingDirectory: workDir,
            mcpPlan: new McpSessionPlan([], []),
           skillDirectories: null,
            customAgents: [],
            tools: [],
            reasoningEffort: null,
            userInputHandler: null,
            onPermission: null,
            hooks: null);

        Assert.Equal(workDir, config.WorkingDirectory);
        Assert.Equal(DataStore.CopilotConfigDir, config.ConfigDirectory);
        Assert.NotEqual(workDir, config.ConfigDirectory);
        // Capability discovery is delegated to the Copilot runtime.
        Assert.True(config.EnableConfigDiscovery);
        Assert.True(config.Skills.Enabled);
#pragma warning disable GHCP001
        Assert.Equal(NativeBrowserLogic.IsEmbeddedBrowserAvailable
            && CopilotExtensionLaunchProvider.NodePath is not null, config.Extensions.Enabled);
        Assert.Equal(config.Extensions.Enabled == true ? CopilotService.BundledExtensionSdkPath : null,
            config.Extensions.SdkPath);
        Assert.Equal(NativeBrowserLogic.IsEmbeddedBrowserAvailable, config.Mcp.EnableApps);
        Assert.Equal(NativeBrowserLogic.IsEmbeddedBrowserAvailable, config.Canvases.RequestRenderer);
#pragma warning restore GHCP001
        Assert.Null(config.Skills.Directories);
        Assert.NotNull(config.Mcp.Servers);
        Assert.Empty(config.Mcp.Servers!);
        Assert.Contains("builtin:web_fetch", config.Tools.ExcludedTools!);
        Assert.Contains("builtin:browser", config.Tools.ExcludedTools!);
        Assert.Contains("builtin:ask_user", config.Tools.ExcludedTools!);
        Assert.DoesNotContain("builtin:web_search", config.Tools.ExcludedTools!);
    }

    [Fact]
    public void Build_UsesPersistentMcpOAuthTokenStorage()
    {
        var config = SessionConfigBuilder.Build(
            systemPrompt: "prompt",
            model: "gpt-5.4",
            workingDirectory: @"C:\Repo",
            mcpPlan: new McpSessionPlan([], []),
           skillDirectories: null,
            customAgents: [],
            tools: [],
            reasoningEffort: null,
            userInputHandler: null,
            onPermission: null,
            hooks: null);

        // The SDK default is InMemory ("discarded when the session ends"), which is meant for
        // multitenant hosts. Lumi is a single-user desktop client, so MCP OAuth tokens must be
        // stored in the OS keychain and reused across sessions — otherwise OAuth MCP servers
        // re-prompt / drop every time a session is created or resumed.
        Assert.Equal(McpOAuthTokenStorageMode.Persistent, config.Mcp.OauthTokenStorage);
    }

    [Fact]
    public void BuildForResume_UsesPersistentMcpOAuthTokenStorage()
    {
        var config = SessionConfigBuilder.BuildForResume(
            systemPrompt: "prompt",
            model: "gpt-5.4",
            workingDirectory: @"C:\Repo",
            mcpPlan: new McpSessionPlan([], []),
           skillDirectories: null,
            customAgents: [],
            tools: [],
            reasoningEffort: null,
            userInputHandler: null,
            onPermission: null,
            hooks: null);

        Assert.Equal(McpOAuthTokenStorageMode.Persistent, config.Mcp.OauthTokenStorage);
    }

    [Fact]
    public void Build_RequestsReasoningSummary_SoReasoningStaysVisible()
    {
        var config = SessionConfigBuilder.Build(
            systemPrompt: "prompt",
            model: "gpt-5.5",
            workingDirectory: @"C:\Repo",
            mcpPlan: new McpSessionPlan([], []),
           skillDirectories: null,
            customAgents: [],
            tools: [],
            reasoningEffort: "high",
            userInputHandler: null,
            onPermission: null,
            hooks: null);

        Assert.Equal(ReasoningSummary.Detailed, config.Inference.ReasoningSummary);
    }

    [Theory]
    [InlineData("gpt-6.1-sol")]
    [InlineData("gpt-5.6-sol")]
    [InlineData("claude-opus-5.5")]
    [InlineData("gemini-3-pro")]
    [InlineData(null)]
    public void MainSessions_AppendSharedPromptWithoutModelSpecificOverrides(string? model)
    {
        const string prompt = "Lumi's shared writing and visualization guidance.";
        SessionOptionsBase[] configs =
        [
            SessionConfigBuilder.Build(
                prompt, model, null, null, null, null, null, "high", null, null, null),
            SessionConfigBuilder.BuildForResume(
                prompt, model, null, null, null, null, null, "high", null, null, null)
        ];

        foreach (var config in configs)
        {
            Assert.NotNull(config.SystemMessage);
            Assert.Equal(SystemMessageMode.Append, config.SystemMessage!.Mode);
            Assert.Equal(prompt, config.SystemMessage.Content);
            Assert.Null(config.SystemMessage.Sections);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \r\n\t ")]
    public void MainSessions_OmitBlankSystemPrompt(string? prompt)
    {
        var created = SessionConfigBuilder.Build(
            prompt, "gpt-6.1-sol", null, null, null, null, null, null, null, null, null);
        var resumed = SessionConfigBuilder.BuildForResume(
            prompt, "gpt-6.1-sol", null, null, null, null, null, null, null, null, null);

        Assert.Null(created.SystemMessage);
        Assert.Null(resumed.SystemMessage);
    }

    [Fact]
    public void Build_AppliesContextTier()
    {
        var config = SessionConfigBuilder.Build(
            systemPrompt: "prompt",
            model: "gpt-5.5",
            workingDirectory: @"C:\Repo",
            mcpPlan: new McpSessionPlan([], []),
           skillDirectories: null,
            customAgents: [],
            tools: [],
            reasoningEffort: "high",
            userInputHandler: null,
            onPermission: null,
            hooks: null,
            contextTier: ModelContextWindowTiers.LongContext);

        Assert.Equal(ModelContextWindowTiers.LongContext, config.Inference.ContextTier?.Value);
    }

    [Fact]
    public void BuildForResume_RequestsReasoningSummary_SoReasoningStaysVisible()
    {
        var config = SessionConfigBuilder.BuildForResume(
            systemPrompt: "prompt",
            model: "gpt-5.5",
            workingDirectory: @"C:\Repo",
            mcpPlan: new McpSessionPlan([], []),
           skillDirectories: null,
            customAgents: [],
            tools: [],
            reasoningEffort: "high",
            userInputHandler: null,
            onPermission: null,
            hooks: null);

        Assert.Equal(ReasoningSummary.Detailed, config.Inference.ReasoningSummary);
    }

    [Fact]
    public void BuildForResume_AppliesContextTier()
    {
        var config = SessionConfigBuilder.BuildForResume(
            systemPrompt: "prompt",
            model: "gpt-5.5",
            workingDirectory: @"C:\Repo",
            mcpPlan: new McpSessionPlan([], []),
           skillDirectories: null,
            customAgents: [],
            tools: [],
            reasoningEffort: "high",
            userInputHandler: null,
            onPermission: null,
            hooks: null,
            contextTier: ModelContextWindowTiers.Default);

        Assert.Equal(ModelContextWindowTiers.Default, config.Inference.ContextTier?.Value);
    }

#pragma warning disable GHCP001
    [Theory]
    [InlineData(false, "default", 256_000)]
    [InlineData(true, "default", 256_000)]
    [InlineData(false, "long_context", 640_000)]
    [InlineData(true, "long_context", 640_000)]
    public void SessionConfigs_ApplyModelCapabilitiesOverride(bool resume, string contextTier, long expectedLimit)
    {
        var modelCapabilities = ByokConfigHelper.BuildModelCapabilitiesOverride(new ByokModel
        {
            SupportsReasoningEffort = true,
            SupportedReasoningEfforts = ["low", "high", "max"],
            DefaultContextWindowTokens = 256_000,
            LongContextWindowTokens = 640_000
        }, contextTier);
        SessionOptionsBase config = resume
            ? SessionConfigBuilder.BuildForResume(
                systemPrompt: "prompt",
                model: "gpt-6-luna",
                workingDirectory: null,
                mcpPlan: null,
                skillDirectories: null,
                customAgents: [],
                tools: [],
                reasoningEffort: "max",
                userInputHandler: null,
                onPermission: null,
                hooks: null,
                contextTier: contextTier,
                modelCapabilities: modelCapabilities)
            : SessionConfigBuilder.Build(
                systemPrompt: "prompt",
                model: "gpt-6-luna",
                workingDirectory: null,
                mcpPlan: null,
                skillDirectories: null,
                customAgents: [],
                tools: [],
                reasoningEffort: "max",
                userInputHandler: null,
                onPermission: null,
                hooks: null,
                contextTier: contextTier,
                modelCapabilities: modelCapabilities);

        Assert.Same(modelCapabilities, config.Inference.Capabilities);
            Assert.Equal("gpt-6-luna", config.Model);
            Assert.Equal("max", config.Inference.ReasoningEffort);
            Assert.Equal(contextTier, config.Inference.ContextTier?.Value);
            Assert.True(config.Inference.Capabilities?.Supports?.ReasoningEffort);
            Assert.Equal(expectedLimit, config.Inference.Capabilities?.Limits?.MaxContextWindowTokens);
    }
#pragma warning restore GHCP001

    [Fact]
    public void BuildLightweight_UsesLumiCopilotConfigDirAndDoesNotRequestReasoningByDefault()
    {
        var config = SessionConfigBuilder.BuildLightweight(new LightweightSessionOptions
        {
            SystemPrompt = "prompt"
        });

        Assert.Equal(DataStore.CopilotConfigDir, config.ConfigDirectory);
        // Helper sessions stay isolated: no capability discovery at all.
        Assert.False(config.EnableConfigDiscovery);
        Assert.Null(config.Inference.ReasoningSummary);
        Assert.Equal(SystemMessageMode.Replace, config.SystemMessage!.Mode);
        Assert.Equal("prompt", config.SystemMessage.Content);
        Assert.Null(config.SystemMessage.Sections);
    }

    [Fact]
    public void BuildLightweight_HonorsExplicitConfigDir()
    {
        const string configDir = @"C:\CustomCopilotConfig";

        var config = SessionConfigBuilder.BuildLightweight(new LightweightSessionOptions
        {
            SystemPrompt = "prompt",
            ConfigDir = configDir
        });

        Assert.Equal(configDir, config.ConfigDirectory);
        Assert.False(config.EnableConfigDiscovery);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultiProviderCatalog_RegistersAllValidEndpointsAndAppliesSingleCapiSwitch(bool disableGitHubCapi)
    {
        var openAi = new ByokEndpoint
        {
            Id = "openai-ep", Name = "OpenAI", ProviderType = "openai", BaseUrl = "https://openai.example/v1",
            WireApi = "responses", ApiKeyMode = ByokApiKeyMode.Stored, ApiKey = "key-a", IsEnabled = true
        };
        var anthropic = new ByokEndpoint
        {
            Id = "anthropic-ep", Name = "Anthropic", ProviderType = "anthropic", BaseUrl = "https://anthropic.example",
            ApiKeyMode = ByokApiKeyMode.Stored, ApiKey = "key-b", IsEnabled = true
        };
        var disabled = new ByokEndpoint
        {
            Id = "disabled-ep", Name = "Disabled", ProviderType = "openai", BaseUrl = "https://disabled.example/v1",
            ApiKeyMode = ByokApiKeyMode.None, IsEnabled = false
        };
        var broken = new ByokEndpoint
        {
            Id = "broken-ep", Name = "Broken", ProviderType = "openai", BaseUrl = "",
            ApiKeyMode = ByokApiKeyMode.None, IsEnabled = true
        };
        var modelA = new ByokModel { Id = "m-a", EndpointId = openAi.Id, ModelId = "gpt-wire", DisplayName = "GPT Wire" };
        var modelB = new ByokModel { Id = "m-b", EndpointId = anthropic.Id, ModelId = "claude-wire", DisplayName = "Claude Wire" };
        var modelDisabled = new ByokModel { Id = "m-off", EndpointId = disabled.Id, ModelId = "off-wire", DisplayName = "Off" };
        var modelBroken = new ByokModel { Id = "m-bad", EndpointId = broken.Id, ModelId = "bad-wire", DisplayName = "Bad" };
        var settings = new UserSettings
        {
            UseBYOKOnly = disableGitHubCapi,
            ByokEndpoints = [openAi, anthropic, disabled, broken],
            ByokModels = [modelA, modelB, modelDisabled, modelBroken]
        };

        var route = ByokConfigHelper.ResolveSessionModelRoute(settings, ByokConfigHelper.BuildModelToken(modelA));
        var catalog = await ByokConfigHelper.BuildSessionCatalogAsync(settings, activeModelToken: route.SelectionToken);

        Assert.Equal(2, catalog.Providers.Count);
        Assert.Equal(2, catalog.Models.Count);
        Assert.Equal(
            ByokConfigHelper.GetSessionModelId(modelB),
            ByokConfigHelper.ResolveSubagentModel(catalog.RegisteredModels, "Claude Wire", allowBareAliases: true));

        SessionOptionsBase[] configs =
        [
            SessionConfigBuilder.Build(
                "prompt", route.SessionModelId, null, null, null, [], [], null, null, null, null,
                byokCatalog: catalog, disableGitHubCapi: disableGitHubCapi),
            SessionConfigBuilder.BuildForResume(
                "prompt", route.SessionModelId, null, null, null, [], [], null, null, null, null,
                byokCatalog: catalog, disableGitHubCapi: disableGitHubCapi)
        ];

        foreach (var config in configs)
        {
            Assert.Equal(ByokConfigHelper.GetSessionModelId(modelA), config.Model);
            Assert.Equal(
                [ByokConfigHelper.GetSessionProviderName(anthropic.Id), ByokConfigHelper.GetSessionProviderName(openAi.Id)],
                config.Inference.Providers!.Select(static p => p.Name).OrderBy(static n => n, StringComparer.Ordinal).ToArray());
            Assert.Equal(
                [modelA.Id, modelB.Id],
                config.Inference.Models!.Select(static m => m.Id).OrderBy(static id => id, StringComparer.Ordinal).ToArray());
            if (disableGitHubCapi)
                Assert.Equal(false, config.GitHub.Capi?.Enabled);
            else
                Assert.Equal(true, config.GitHub.Capi?.Enabled);
        }
    }

    [Fact]
    public void SessionStartAndResume_WithCollidingWireModelId_RespectProviderId()
    {
        var ep = new ByokEndpoint
        {
            Id = "openai", Name = "OpenAI", ProviderType = "openai", BaseUrl = "https://openai.example/v1",
            ApiKeyMode = ByokApiKeyMode.None, IsEnabled = true
        };
        var byok = new ByokModel
        {
            Id = "oa-54", EndpointId = ep.Id, ModelId = "gpt-5.4", DisplayName = "OpenAI GPT-5.4", IsEnabled = true
        };
        var settings = new UserSettings { ByokEndpoints = [ep], ByokModels = [byok] };

        Assert.Null(ByokConfigHelper.TryResolveByokTokenFromRuntime(settings, "gpt-5.4", reportedProviderId: null));
        Assert.Null(ByokConfigHelper.TryResolveByokTokenFromRuntime(settings, "gpt-5.4", reportedProviderId: "copilot"));
        Assert.Equal("byok:oa-54", ByokConfigHelper.TryResolveByokTokenFromRuntime(settings, "gpt-5.4", reportedProviderId: "lumi-byok-openai"));
        Assert.Equal("byok:oa-54", ByokConfigHelper.TryResolveByokTokenFromRuntime(settings, "lumi-byok-openai/oa-54", reportedProviderId: null));
    }

    [Fact]
    public async Task CopilotService_UseByokOnly_BlocksCopilotModelEvenWhenByokProvidersAreRegistered()
    {
        var endpoint = new ByokEndpoint
        {
            Id = "ep1", Name = "One", ProviderType = "openai", BaseUrl = "https://one.example/v1",
            WireApi = "responses", ApiKeyMode = ByokApiKeyMode.None, IsEnabled = true
        };
        var model = new ByokModel { Id = "m1", EndpointId = endpoint.Id, ModelId = "wire-1", DisplayName = "Model 1" };
        var settings = new UserSettings
        {
            UseBYOKOnly = true,
            ByokEndpoints = [endpoint],
            ByokModels = [model]
        };
        var catalog = await ByokConfigHelper.BuildSessionCatalogAsync(settings);
        var configWithCopilotModel = SessionConfigBuilder.Build(
            "prompt", "gpt-5.4", null, null, null, [], [], null, null, null, null,
            byokCatalog: catalog, disableGitHubCapi: false);

        var hasValid = (bool)typeof(CopilotService)
            .GetMethod("HasValidByokOnlyConfig", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic, [typeof(CreateSessionOptions)])!
            .Invoke(null, [configWithCopilotModel])!;
        Assert.False(hasValid);

        var route = ByokConfigHelper.ResolveSessionModelRoute(settings, ByokConfigHelper.BuildModelToken(model));
        var validByokConfig = SessionConfigBuilder.Build(
            "prompt", route.SessionModelId, null, null, null, [], [], null, null, null, null,
            byokCatalog: catalog, disableGitHubCapi: true);
        var isValid = (bool)typeof(CopilotService)
            .GetMethod("HasValidByokOnlyConfig", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic, [typeof(CreateSessionOptions)])!
            .Invoke(null, [validByokConfig])!;
        Assert.True(isValid);
    }

    [Fact]
    public void SubagentResolution_DoesNotHijackCopilotModelsWhenCapiIsEnabled()
    {
        var ep = new ByokEndpoint { Id = "openai", Name = "OpenAI", ProviderType = "openai", BaseUrl = "https://openai.example/v1" };
        ByokModel[] models =
        [
            new() { Id = "openai-gpt54", EndpointId = ep.Id, ModelId = "gpt-5.4", DisplayName = "GPT-5.4" },
            new() { Id = "synth", EndpointId = ep.Id, ModelId = "wire-synth", DisplayName = "SynthSub" }
        ];

        // Without a Copilot catalog, leave bare names alone rather than guessing.
        Assert.Null(ByokConfigHelper.ResolveSubagentModel(models, "gpt-5.4", allowBareAliases: false));
        Assert.Null(ByokConfigHelper.ResolveSubagentModel(models, "SynthSub", allowBareAliases: false));
        Assert.Equal("lumi-byok-openai/openai-gpt54", ByokConfigHelper.ResolveSubagentModel(models, "byok:openai-gpt54", allowBareAliases: false));
        Assert.Equal("lumi-byok-openai/synth", ByokConfigHelper.ResolveSubagentModel(models, "byok:synth", allowBareAliases: false));

        var copilotNames = ChatViewModel.CollectCopilotSubagentModelNames(
        [
            new ModelInfo { Id = "gpt-5.4", Name = "GPT-5.4" },
            new ModelInfo { Id = CopilotAccountSelection.For("github:work", "gpt-5.5"), Name = "GPT-5.5" }
        ]);
        Assert.Null(ByokConfigHelper.ResolveSubagentModel(models, "gpt-5.4", false, copilotNames));
        Assert.Contains("gpt-5.5", copilotNames);
        Assert.Equal("lumi-byok-openai/synth", ByokConfigHelper.ResolveSubagentModel(models, "SynthSub", false, copilotNames));

        // When CAPI is disabled (allowBareAliases: true), bare wire/display aliases resolve against BYOK.
        Assert.Equal("lumi-byok-openai/openai-gpt54", ByokConfigHelper.ResolveSubagentModel(models, "gpt-5.4", allowBareAliases: true));
        Assert.Equal("lumi-byok-openai/synth", ByokConfigHelper.ResolveSubagentModel(models, "SynthSub", allowBareAliases: true));
    }

    [Fact]
    public void MatchesSessionModel_DisambiguatesCollidingWireIdsAcrossProviders()
    {
        var ep1 = new ByokEndpoint { Id = "openai", Name = "OpenAI", ProviderType = "openai", BaseUrl = "https://openai.example/v1", ApiKeyMode = ByokApiKeyMode.None };
        var ep2 = new ByokEndpoint { Id = "foundry", Name = "Foundry", ProviderType = "openai", BaseUrl = "https://foundry.example/v1", ApiKeyMode = ByokApiKeyMode.None };
        var m1 = new ByokModel { Id = "oa-gpt54", EndpointId = ep1.Id, ModelId = "gpt-5.4", DisplayName = "OpenAI GPT-5.4" };
        var m2 = new ByokModel { Id = "az-gpt54", EndpointId = ep2.Id, ModelId = "gpt-5.4", DisplayName = "Foundry GPT-5.4" };
        var settings = new UserSettings { ByokEndpoints = [ep1, ep2], ByokModels = [m1, m2] };

        var copilotRoute = ByokConfigHelper.ResolveSessionModelRoute(settings, "gpt-5.4");
        var openaiRoute = ByokConfigHelper.ResolveSessionModelRoute(settings, ByokConfigHelper.BuildModelToken(m1));
        var foundryRoute = ByokConfigHelper.ResolveSessionModelRoute(settings, ByokConfigHelper.BuildModelToken(m2));

        // Copilot's bare "gpt-5.4" must NOT match BYOK routes.
        Assert.True(copilotRoute.MatchesRuntimeModel("gpt-5.4", reportedProviderId: null));
        Assert.False(openaiRoute.MatchesRuntimeModel("gpt-5.4", reportedProviderId: null));
        Assert.False(openaiRoute.MatchesRuntimeModel("gpt-5.4", reportedProviderId: "copilot"));

        // BYOK provider-qualified or provider-attributed "gpt-5.4" matches only its own endpoint, never Copilot or another endpoint.
        Assert.True(openaiRoute.MatchesRuntimeModel("lumi-byok-openai/oa-gpt54", reportedProviderId: null));
        Assert.True(openaiRoute.MatchesRuntimeModel("gpt-5.4", reportedProviderId: "lumi-byok-openai"));
        Assert.False(copilotRoute.MatchesRuntimeModel("gpt-5.4", reportedProviderId: "lumi-byok-openai"));
        Assert.False(foundryRoute.MatchesRuntimeModel("gpt-5.4", reportedProviderId: "lumi-byok-openai"));

        Assert.True(openaiRoute.HasSameProviderAs(openaiRoute));
        Assert.False(openaiRoute.HasSameProviderAs(foundryRoute));
        Assert.False(openaiRoute.HasSameProviderAs(copilotRoute));
    }
}
