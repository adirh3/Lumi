using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lumi.Tests;

public sealed class PromptDetailTests
{
    private static SettingsViewModel CreateSettingsVm(AppData data) => new(
        new DataStore(data), TestCopilot.Shared, new BrowserService(), new UpdateService());

    [Fact]
    public void PolicyResolve_FollowsAgentOverModelOverGlobalAndCompanionAlwaysFull()
    {
        var globalFull = new UserSettings { PromptDetail = PromptDetailLevel.Full };
        var globalMinimal = new UserSettings { PromptDetail = PromptDetailLevel.Minimal };
        var modelInherit = new ByokModel { Id = "m1", ModelId = "qwen", PromptDetail = null };
        var modelMinimal = new ByokModel { Id = "m2", ModelId = "qwen", PromptDetail = PromptDetailLevel.Minimal };
        var modelFull = new ByokModel { Id = "m3", ModelId = "qwen", PromptDetail = PromptDetailLevel.Full };
        var agentInherit = new LumiAgent { Name = "A1", PromptDetail = null };
        var agentMinimal = new LumiAgent { Name = "A2", PromptDetail = PromptDetailLevel.Minimal };
        var agentFull = new LumiAgent { Name = "A3", PromptDetail = PromptDetailLevel.Full };

        // Defaults to Full when nothing is set.
        Assert.Equal(PromptDetailLevel.Full, PromptDetailPolicy.Resolve(null, null, null));
        Assert.Equal(PromptDetailLevel.Full, PromptDetailPolicy.Resolve(globalFull, agentInherit, modelInherit));

        // Global applies when model and agent inherit.
        Assert.Equal(PromptDetailLevel.Minimal, PromptDetailPolicy.Resolve(globalMinimal, agentInherit, modelInherit));

        // Model overrides global in both directions.
        Assert.Equal(PromptDetailLevel.Minimal, PromptDetailPolicy.Resolve(globalFull, agentInherit, modelMinimal));
        Assert.Equal(PromptDetailLevel.Full, PromptDetailPolicy.Resolve(globalMinimal, agentInherit, modelFull));

        // Agent overrides both model and global in both directions.
        Assert.Equal(PromptDetailLevel.Full, PromptDetailPolicy.Resolve(globalMinimal, agentFull, modelMinimal));
        Assert.Equal(PromptDetailLevel.Minimal, PromptDetailPolicy.Resolve(globalFull, agentMinimal, modelFull));

        // Companion chats always use Full regardless of agent/model/global settings.
        Assert.Equal(PromptDetailLevel.Full, PromptDetailPolicy.Resolve(globalMinimal, agentMinimal, modelMinimal, isCompanion: true));
    }

    [Fact]
    public void SystemPrompt_MinimalIsDramaticallySmallerAndPreservesEssentialContext()
    {
        var settings = new UserSettings
        {
            UserName = "Jeremy",
            Language = "en",
            GlobalCustomInstructions = "Always explain trade-offs clearly."
        };
        var project = new Project
        {
            Name = "LocalLLM",
            WorkingDirectory = @"C:\work\demo",
            Instructions = "Keep answers crisp and verify with unit tests."
        };
        var agent = new LumiAgent
        {
            Name = "Compact Coder",
            SystemPrompt = "You are a focused coding assistant."
        };
        var memories = new List<Memory>
        {
            new() { Category = "Preferences", Key = "Editor", Content = "Jeremy prefers concise diffs." }
        };
        var skills = new List<Skill>
        {
            new() { Name = "code-review", Description = "Reviews diffs carefully." }
        };

        var jobs = new List<BackgroundJob>
        {
            new() { Name = "Morning Digest", IsEnabled = true, ScheduleType = BackgroundJobScheduleTypes.Daily, DailyTime = "08:00" }
        };

        var defaultPrompt = SystemPromptBuilder.Build(
            settings, agent, project, skills, skills, memories,
            backgroundJobs: jobs,
            platform: SystemPromptBuilder.PromptPlatform.Windows);
        var explicitFullPrompt = SystemPromptBuilder.Build(
            settings, agent, project, skills, skills, memories,
            backgroundJobs: jobs,
            platform: SystemPromptBuilder.PromptPlatform.Windows,
            promptDetail: PromptDetailLevel.Full);
        var minimalPrompt = SystemPromptBuilder.Build(
            settings, agent, project, skills, skills, memories,
            backgroundJobs: jobs,
            platform: SystemPromptBuilder.PromptPlatform.Windows,
            promptDetail: PromptDetailLevel.Minimal);

        Assert.Equal(defaultPrompt, explicitFullPrompt);
        Assert.True(
            minimalPrompt.Length < defaultPrompt.Length / 4,
            $"Expected Minimal prompt ({minimalPrompt.Length} chars) to be < 25% of Full prompt ({defaultPrompt.Length} chars).");

        // Shared core sections and essential context come from the single shared prompt.
        Assert.Contains("## Your PC Environment", minimalPrompt);
        Assert.Contains("## Core Principle", minimalPrompt);
        Assert.Contains("## Safety", minimalPrompt);
        Assert.Contains("## Subagent Model Selection", minimalPrompt);
        Assert.Contains("Jeremy", minimalPrompt);
        Assert.Contains("Always explain trade-offs clearly.", minimalPrompt);
        Assert.Contains("LocalLLM", minimalPrompt);
        Assert.Contains("Keep answers crisp and verify with unit tests.", minimalPrompt);
        Assert.Contains("code-review", minimalPrompt);
        Assert.Contains("Jeremy prefers concise diffs.", minimalPrompt);
        Assert.Contains("Morning Digest", minimalPrompt);

        // Compact tool index names deferred tools so tool search loads full schemas on demand.
        Assert.Contains("lumi_browser_open", minimalPrompt);
        Assert.Contains("ui_inspect", minimalPrompt);
        Assert.Contains("manage_jobs", minimalPrompt);
        Assert.Contains("tool search", minimalPrompt, StringComparison.OrdinalIgnoreCase);

        // Optional long-form manuals are omitted in Minimal mode.
        Assert.DoesNotContain("## Visualizations", minimalPrompt);
        Assert.DoesNotContain("## Interactive responses", minimalPrompt);
        Assert.DoesNotContain("## Browser Automation", minimalPrompt);
        Assert.DoesNotContain("## Window Automation", minimalPrompt);
    }

    [Fact]
    public void SystemPrompt_MinimalRespectsPlatformAndToolRestrictionsOrthogonally()
    {
        var settings = new UserSettings { UserName = "Jeremy", Language = "en" };

        var restrictedAskOnlyAgent = new LumiAgent
        {
            Name = "Ask Only",
            HasExplicitToolSelection = true,
            ToolNames = ["ask_question"]
        };
        var linuxMinimalNoTools = SystemPromptBuilder.Build(
            settings, restrictedAskOnlyAgent, null, [], [], [],
            platform: SystemPromptBuilder.PromptPlatform.Linux,
            promptDetail: PromptDetailLevel.Minimal);

        Assert.DoesNotContain("PowerShell", linuxMinimalNoTools);
        Assert.Contains("bash", linuxMinimalNoTools, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("web_search", linuxMinimalNoTools);
        Assert.DoesNotContain("lumi_browser_open", linuxMinimalNoTools);
        Assert.DoesNotContain("ui_inspect", linuxMinimalNoTools);

        var restrictedWebSearchOnlyAgent = new LumiAgent
        {
            Name = "Web Search Only",
            HasExplicitToolSelection = true,
            ToolNames = ["web_search"]
        };
        var windowsMinimalWithWebSearchOnly = SystemPromptBuilder.Build(
            settings, restrictedWebSearchOnlyAgent, null, [], [], [],
            platform: SystemPromptBuilder.PromptPlatform.Windows,
            promptDetail: PromptDetailLevel.Minimal);

        Assert.Contains("PowerShell", windowsMinimalWithWebSearchOnly);
        Assert.Contains("web_search", windowsMinimalWithWebSearchOnly);
        Assert.DoesNotContain("lumi_fetch", windowsMinimalWithWebSearchOnly);
        Assert.DoesNotContain("lumi_browser_open", windowsMinimalWithWebSearchOnly);
        Assert.DoesNotContain("ui_inspect", windowsMinimalWithWebSearchOnly);
    }

    [Fact]
    public void SystemPrompt_CompanionModeIgnoresMinimalOverride()
    {
        var settings = new UserSettings { UserName = "Jeremy", Language = "en" };
        var companionFull = SystemPromptBuilder.Build(
            settings, null, null, [], [], [],
            isCompanion: true,
            promptDetail: PromptDetailLevel.Full);
        var companionMinimal = SystemPromptBuilder.Build(
            settings, null, null, [], [], [],
            isCompanion: true,
            promptDetail: PromptDetailLevel.Minimal);

        Assert.Equal(companionFull, companionMinimal);
    }

    [Theory]
    [InlineData(PromptDetailLevel.Full)]
    [InlineData(PromptDetailLevel.Minimal)]
    public async Task SessionConfigBuilder_MinimalDefersLumiToolsWithoutDisablingCapabilitiesOrAlteringSchemas(
        PromptDetailLevel promptDetail)
    {
        const string fetchDescription =
            "Fetch a webpage and return its text content. Preserves the complete schema and behavior.";
        var fetchTool = AIFunctionFactory.Create(
            ([Description("The full URL to fetch.")] string url) => $"fetched:{url}",
            name: "lumi_fetch",
            description: fetchDescription);
        var settingsTool = AIFunctionFactory.Create(
            ([Description("Action to run.")] string action) => $"settings:{action}",
            name: "manage_settings",
            description: "Inspect or update Lumi settings.");
        var pluginDirs = new List<string> { @"C:\plugins\demo" };
        var customAgents = new List<CustomAgentConfig>
        {
            new() { Name = "Reviewer", Prompt = "Review code carefully." }
        };

        var createConfig = SessionConfigBuilder.Build(
            systemPrompt: "sys",
            model: "gpt-6-luna",
            workingDirectory: null,
            mcpPlan: null,
            skillDirectories: [],
            customAgents: customAgents,
            tools: [fetchTool, settingsTool],
            reasoningEffort: null,
            userInputHandler: null,
            onPermission: null,
            hooks: null,
            pluginDirectories: pluginDirs,
            promptDetail: promptDetail);

        var resumeConfig = SessionConfigBuilder.BuildForResume(
            systemPrompt: "sys",
            model: "gpt-6-luna",
            workingDirectory: null,
            mcpPlan: null,
            skillDirectories: [],
            customAgents: customAgents,
            tools: [fetchTool, settingsTool],
            reasoningEffort: null,
            userInputHandler: null,
            onPermission: null,
            hooks: null,
            pluginDirectories: pluginDirs,
            promptDetail: promptDetail);

        foreach (var cfg in new SessionOptionsBase[] { createConfig, resumeConfig })
        {
            // All session capabilities stay enabled in both Full and Minimal modes.
            Assert.True(cfg.State.EnableCrossSessionStore);
            Assert.Equal(NativeBrowserLogic.IsEmbeddedBrowserAvailable, cfg.Mcp.EnableApps);
            Assert.Equal(NativeBrowserLogic.IsEmbeddedBrowserAvailable, cfg.Canvases.RequestRenderer);
            Assert.Equal(pluginDirs, cfg.Plugins.Directories);
            Assert.Same(customAgents, cfg.Agents.Definitions);

            var exposedFetch = Assert.IsAssignableFrom<AIFunction>(cfg.Tools.Definitions!.Single(t => t.Name == "lumi_fetch"));
            var exposedSettings = Assert.IsAssignableFrom<AIFunction>(cfg.Tools.Definitions!.Single(t => t.Name == "manage_settings"));

            // Full descriptions, schemas, and execution remain completely intact (no truncation).
            Assert.Equal(fetchDescription, exposedFetch.Description);
            Assert.Equal(fetchTool.JsonSchema.GetRawText(), exposedFetch.JsonSchema.GetRawText());
            var result = await exposedFetch.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["url"] = "https://example.com"
            }));
            Assert.Equal("fetched:https://example.com", result?.ToString());

            // In Minimal, all Lumi custom tools defer behind tool search; in Full, only progressive tools defer.
            var expectedFetchDefer = promptDetail == PromptDetailLevel.Minimal
                ? CopilotToolDefer.Auto
                : CopilotToolDefer.Never;
            Assert.Equal(expectedFetchDefer, Assert.IsType<CopilotToolDefer>(exposedFetch.AdditionalProperties["defer"]));
            Assert.Equal(CopilotToolDefer.Auto, Assert.IsType<CopilotToolDefer>(exposedSettings.AdditionalProperties["defer"]));

            Assert.NotNull(cfg.Tools.Search);
            Assert.True(cfg.Tools.Search!.Enabled);
            Assert.Equal(0, cfg.Tools.Search.DeferThreshold);
        }

        // With only everyday tools, Full does not enable Tools.Search while Minimal does.
        var everydayOnlyConfig = SessionConfigBuilder.Build(
            systemPrompt: "sys",
            model: "gpt-6-luna",
            workingDirectory: null,
            mcpPlan: null,
            skillDirectories: [],
            customAgents: [],
            tools: [fetchTool],
            reasoningEffort: null,
            userInputHandler: null,
            onPermission: null,
            hooks: null,
            promptDetail: promptDetail);

        if (promptDetail == PromptDetailLevel.Minimal)
        {
            Assert.NotNull(everydayOnlyConfig.Tools.Search);
            Assert.True(everydayOnlyConfig.Tools.Search!.Enabled);
            Assert.Equal(0, everydayOnlyConfig.Tools.Search.DeferThreshold);
        }
        else
        {
            Assert.Null(everydayOnlyConfig.Tools.Search);
        }
    }

    [Fact]
    public async Task SettingsTool_ExposesAndUpdatesPromptDetail()
    {
        var data = new AppData();
        using var vm = CreateSettingsVm(data);

        var chatList = await SettingsTool.RunAsync(data.Settings, [vm], "list", "chat", null);
        Assert.Contains("PromptDetail=Full", chatList);

        var search = await SettingsTool.RunAsync(data.Settings, [vm], "search", "minimal context", null);
        Assert.Contains("PromptDetail", search);

        var updated = await SettingsTool.RunAsync(data.Settings, [vm], "set", "PromptDetail", "Minimal");
        Assert.Contains("Full -> Minimal", updated);
        Assert.Equal(PromptDetailLevel.Minimal, data.Settings.PromptDetail);
        Assert.Equal(PromptDetailLevel.Minimal, vm.PromptDetail);

        var reset = await SettingsTool.RunAsync(data.Settings, [vm], "reset", "PromptDetail", null);
        Assert.Contains("Minimal -> Full", reset);
        Assert.Equal(PromptDetailLevel.Full, data.Settings.PromptDetail);
        Assert.Equal(PromptDetailLevel.Full, vm.PromptDetail);
    }

    [Fact]
    public void PersistenceAndSnapshots_RoundTripPromptDetailAcrossSettingsModelsAndAgents()
    {
        var data = new AppData
        {
            Settings = new UserSettings
            {
                PromptDetail = PromptDetailLevel.Minimal,
                ByokEndpoints =
                [
                    new ByokEndpoint
                    {
                        Id = "lmstudio",
                        Name = "LM Studio",
                        ProviderType = "openai",
                        BaseUrl = "http://localhost:1234/v1",
                        WireApi = "responses",
                        ApiKeyMode = ByokApiKeyMode.None
                    }
                ],
                ByokModels =
                [
                    new ByokModel
                    {
                        Id = "local-qwen",
                        EndpointId = "lmstudio",
                        ModelId = "qwen-4",
                        DisplayName = "Qwen 4",
                        PromptDetail = PromptDetailLevel.Minimal
                    }
                ]
            },
            Agents =
            [
                new LumiAgent
                {
                    Name = "Tiny Helper",
                    PromptDetail = PromptDetailLevel.Full
                }
            ]
        };

        var resolvedRoute = ByokConfigHelper.ResolveSessionModelRoute(
            data.Settings,
            ByokConfigHelper.BuildModelToken(data.Settings.ByokModels[0]));
        Assert.NotNull(resolvedRoute.ByokModel);
        Assert.Equal(PromptDetailLevel.Minimal, resolvedRoute.ByokModel!.PromptDetail);

        var snapshot = AppDataSnapshotFactory.CreateIndexSnapshot(data);
        var json = JsonSerializer.Serialize(snapshot, AppDataJsonContext.Default.AppData);
        var restored = JsonSerializer.Deserialize(json, AppDataJsonContext.Default.AppData)!;

        Assert.Equal(PromptDetailLevel.Minimal, restored.Settings.PromptDetail);
        Assert.Equal(PromptDetailLevel.Minimal, restored.Settings.ByokModels[0].PromptDetail);
        Assert.Equal(PromptDetailLevel.Full, restored.Agents[0].PromptDetail);

        // Profiles saved before this feature default cleanly to Full / inherit.
        const string legacyJson = """{"settings":{"reasoningEffort":"high"},"agents":[{"name":"Old"}]}""";
        var legacy = JsonSerializer.Deserialize(legacyJson, AppDataJsonContext.Default.AppData)!;
        Assert.Equal(PromptDetailLevel.Full, legacy.Settings.PromptDetail);
        Assert.Null(legacy.Agents[0].PromptDetail);
    }

    [Fact]
    public void SettingsViewModel_GlobalAndByokPromptDetailSaveRevertAndReset()
    {
        var endpoint = new ByokEndpoint { Id = "ep1", Name = "Local", BaseUrl = "http://localhost:1234/v1" };
        var model = new ByokModel { Id = "m1", EndpointId = "ep1", ModelId = "qwen-local", DisplayName = "Qwen Local" };
        var data = new AppData
        {
            Settings = new UserSettings
            {
                ByokEndpoints = [endpoint],
                ByokModels = [model]
            }
        };

        using var vm = CreateSettingsVm(data);
        Assert.Equal(PromptDetailLevel.Full, vm.PromptDetail);
        Assert.False(vm.IsPromptDetailModified);

        vm.SelectedPromptDetailOption = vm.PromptDetailOptions.Single(o => o.Value == PromptDetailLevel.Minimal);
        Assert.Equal(PromptDetailLevel.Minimal, vm.PromptDetail);
        Assert.Equal(PromptDetailLevel.Minimal, data.Settings.PromptDetail);
        Assert.True(vm.IsPromptDetailModified);

        vm.RevertPromptDetailCommand.Execute(null);
        Assert.Equal(PromptDetailLevel.Full, vm.PromptDetail);
        Assert.False(vm.IsPromptDetailModified);

        // BYOK model editor round-trip
        vm.SelectedByokModel = model;
        Assert.Null(vm.SelectedEditingByokPromptDetailOption!.Value);

        vm.SelectedEditingByokPromptDetailOption = vm.PromptDetailOverrideOptions.Single(o => o.Value == PromptDetailLevel.Minimal);
        vm.SaveByokModelCommand.Execute(null);
        Assert.Equal(PromptDetailLevel.Minimal, data.Settings.ByokModels.Single(m => m.Id == "m1").PromptDetail);

        // Global ResetSettings resets PromptDetail back to Full.
        vm.PromptDetail = PromptDetailLevel.Minimal;
        vm.ResetSettingsCommand.Execute(null);
        Assert.Equal(PromptDetailLevel.Full, vm.PromptDetail);
        Assert.Equal(PromptDetailLevel.Full, data.Settings.PromptDetail);
    }

    [Fact]
    public void AgentsViewModel_EditPromptDetailTracksDirtyStateAndSaves()
    {
        var agent = new LumiAgent { Name = "Research", Description = "Desc", SystemPrompt = "Prompt" };
        var data = new AppData { Agents = [agent] };
        var store = new DataStore(data);
        var vm = new AgentsViewModel(store);

        vm.EditAgentCommand.Execute(agent);
        Assert.Null(vm.EditPromptDetail);
        Assert.False(vm.HasUnsavedChanges);

        vm.SelectedEditPromptDetailOption = vm.PromptDetailOptions.Single(o => o.Value == PromptDetailLevel.Minimal);
        Assert.Equal(PromptDetailLevel.Minimal, vm.EditPromptDetail);
        Assert.True(vm.HasUnsavedChanges);

        vm.SaveAgentCommand.Execute(null);
        Assert.Equal(PromptDetailLevel.Minimal, agent.PromptDetail);
        Assert.False(vm.HasUnsavedChanges);

        // Switching back to inherit clears the override.
        vm.SelectedEditPromptDetailOption = vm.PromptDetailOptions.Single(o => o.Value is null);
        Assert.True(vm.HasUnsavedChanges);
        vm.SaveAgentCommand.Execute(null);
        Assert.Null(agent.PromptDetail);

        // New agent starts with inherit (null).
        vm.NewAgentCommand.Execute(null);
        Assert.Null(vm.EditPromptDetail);
    }

    [Fact]
    public void ChatViewModel_ResolvesEffectivePromptDetailAcrossAgentByokModelAndGlobal()
    {
        var endpoint = new ByokEndpoint
        {
            Id = "ep1",
            Name = "LM Studio",
            ProviderType = "openai",
            BaseUrl = "http://localhost:1234/v1",
            WireApi = "responses",
            ApiKeyMode = ByokApiKeyMode.None
        };
        var minimalModel = new ByokModel
        {
            Id = "qwen-small",
            EndpointId = "ep1",
            ModelId = "qwen-small",
            DisplayName = "Qwen Small",
            PromptDetail = PromptDetailLevel.Minimal
        };
        var fullAgent = new LumiAgent { Name = "Full Agent", PromptDetail = PromptDetailLevel.Full };
        var minimalAgent = new LumiAgent { Name = "Min Agent", PromptDetail = PromptDetailLevel.Minimal };
        var data = new AppData
        {
            Settings = new UserSettings
            {
                PromptDetail = PromptDetailLevel.Full,
                ByokEndpoints = [endpoint],
                ByokModels = [minimalModel]
            },
            Agents = [fullAgent, minimalAgent]
        };

        var store = new DataStore(data);
        using var chatVm = new ChatViewModel(store, TestCopilot.Shared);
        var byokToken = ByokConfigHelper.BuildModelToken(minimalModel);

        // Standard Copilot model inherits global (Full).
        var chat = new Chat { Title = "Test" };
        Assert.Equal(PromptDetailLevel.Full, chatVm.ResolveEffectivePromptDetail(chat, "gpt-6-luna"));

        // BYOK model with Minimal override resolves to Minimal.
        Assert.Equal(PromptDetailLevel.Minimal, chatVm.ResolveEffectivePromptDetail(chat, byokToken));

        // Agent with Full override wins over BYOK model's Minimal.
        chat.AgentId = fullAgent.Id;
        Assert.Equal(PromptDetailLevel.Full, chatVm.ResolveEffectivePromptDetail(chat, byokToken));

        // Agent with Minimal override applies to any Copilot model too (provider-agnostic).
        chat.AgentId = minimalAgent.Id;
        Assert.Equal(PromptDetailLevel.Minimal, chatVm.ResolveEffectivePromptDetail(chat, "gpt-6-luna"));

        // Companion chat always resolves to Full.
        chat.IsCompanion = true;
        Assert.Equal(PromptDetailLevel.Full, chatVm.ResolveEffectivePromptDetail(chat, byokToken));
    }

    [Theory]
    [InlineData("en", "Full", "Minimal", "Default (inherit)")]
    [InlineData("he", "מלא", "מינימלי", "ברירת מחדל (ירושה)")]
    public void DisplayLanguage_LocalizesLabelsWithoutChangingCanonicalValues(
        string language, string expectedFull, string expectedMinimal, string expectedInherit)
    {
        try
        {
            Loc.Load(language);
            var data = new AppData();
            using var vm = CreateSettingsVm(data);

            Assert.Equal(expectedFull, vm.PromptDetailOptions.Single(o => o.Value == PromptDetailLevel.Full).DisplayName);
            Assert.Equal(expectedMinimal, vm.PromptDetailOptions.Single(o => o.Value == PromptDetailLevel.Minimal).DisplayName);
            Assert.Equal(expectedInherit, vm.PromptDetailOverrideOptions.Single(o => o.Value is null).DisplayName);

            vm.SelectedPromptDetailOption = vm.PromptDetailOptions.Single(o => o.Value == PromptDetailLevel.Minimal);
            var json = JsonSerializer.Serialize(data.Settings, AppDataJsonContext.Default.UserSettings);
            using var doc = JsonDocument.Parse(json);
            Assert.Equal((int)PromptDetailLevel.Minimal, doc.RootElement.GetProperty("promptDetail").GetInt32());
        }
        finally
        {
            Loc.Load("en");
        }
    }
}
