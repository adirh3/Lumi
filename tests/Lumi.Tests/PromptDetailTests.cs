using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.ImageGeneration;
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
    public void SystemPrompt_MinimalAdaptsToPlatformAndPartialToolSets()
    {
        var settings = new UserSettings { UserName = "Jeremy", Language = "en" };

        string Minimal(SystemPromptBuilder.PromptPlatform platform, params string[] tools) => SystemPromptBuilder.Build(
            settings, new LumiAgent { Name = "Helper", HasExplicitToolSelection = true, ToolNames = [.. tools] },
            null, [], [], [], platform: platform, promptDetail: PromptDetailLevel.Minimal);

        // Copilot's own web search and shell stay, whatever Lumi tools the agent allows.
        var linux = Minimal(SystemPromptBuilder.PromptPlatform.Linux, "lumi_browser_open", "lumi_browser_do");
        Assert.DoesNotContain("PowerShell", linux);
        Assert.Contains("bash", linux, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("`web_search`", linux);
        Assert.Contains("session cookies are per tab", linux);
        Assert.Contains("`read_form`", linux);

        // Opening pages alone doesn't fill forms in them.
        var windows = Minimal(SystemPromptBuilder.PromptPlatform.Windows, "lumi_browser_open");
        Assert.Contains("PowerShell", windows);
        Assert.Contains("`lumi_browser_open`", windows);
        Assert.DoesNotContain("`read_form`", windows);
        Assert.DoesNotContain("session cookies are per tab", windows);

        Assert.DoesNotContain("- Browser:", Minimal(SystemPromptBuilder.PromptPlatform.Linux));
    }

    [Fact]
    public void SystemPrompt_MinimalNamesEveryToolLumiOffers()
    {
        using var viewModel = new ChatViewModel(new DataStore(new AppData()), TestCopilot.Shared);
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { UserName = "Jeremy", Language = "en" }, null, null, [], [], [],
            promptDetail: PromptDetailLevel.Minimal);

        // Minimal defers most of these tools, so one its index doesn't name is one the model never looks up.
        var unnamed = ChatViewModelAgentRoutingTests.InvokeBuildCustomTools(viewModel)
            .Select(static tool => tool.Name)
            .Where(name => !Regex.IsMatch(prompt, $@"`{Regex.Escape(name)}\b"));
        Assert.Empty(unnamed);
    }

    [Fact]
    public void SystemPrompt_NamesTheSourceToolsTheAgentCanUse()
    {
        static string Prompt(
            LumiAgent? agent, bool offersSources, PromptDetailLevel promptDetail = PromptDetailLevel.Minimal)
            => SystemPromptBuilder.Build(
                new UserSettings { UserName = "Jeremy", Language = "en" }, agent, null, [], [], [],
                platform: SystemPromptBuilder.PromptPlatform.Windows,
                offersSources: offersSources,
                promptDetail: promptDetail);

        var unrestricted = Prompt(agent: null, offersSources: true);
        Assert.Contains("`read_source`", unrestricted);
        Assert.Contains("`act_on_source`", unrestricted);
        Assert.Contains("`manage_sources`", unrestricted);
        Assert.DoesNotContain("## Sources", unrestricted);

        var readOnlyAgent = new LumiAgent { Name = "Reader", HasExplicitToolSelection = true, ToolNames = ["read_source"] };
        var readOnly = Prompt(readOnlyAgent, offersSources: true);
        Assert.Contains("`read_source`", readOnly);
        Assert.DoesNotContain("act_on_source", readOnly);
        Assert.DoesNotContain("manage_sources", readOnly);

        var manageOnlyAgent = new LumiAgent { Name = "Curator", HasExplicitToolSelection = true, ToolNames = ["manage_sources"] };
        var manageOnly = Prompt(manageOnlyAgent, offersSources: true);
        Assert.Contains("`manage_sources`", manageOnly);
        Assert.DoesNotContain("read_source", manageOnly);

        // Full's section is about reading sources, so it still needs the tool that reads them.
        Assert.Contains("## Sources", Prompt(readOnlyAgent, offersSources: true, PromptDetailLevel.Full));
        Assert.DoesNotContain("## Sources", Prompt(manageOnlyAgent, offersSources: true, PromptDetailLevel.Full));

        Assert.DoesNotContain("_source", Prompt(agent: null, offersSources: false));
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
        const string openDescription =
            "Open a URL in the browser. Preserves the complete schema and behavior.";
        var openTool = AIFunctionFactory.Create(
            ([Description("The full URL to open.")] string url) => $"opened:{url}",
            name: "lumi_browser_open",
            description: openDescription);
        var settingsTool = AIFunctionFactory.Create(
            ([Description("Action to run.")] string action) => $"settings:{action}",
            name: "manage_settings",
            description: "Inspect or update Lumi settings.");
        var imageTool = AIFunctionFactory.Create(
            ([Description("What to draw.")] string prompt) => $"image:{prompt}",
            name: GeneratedImageResults.ToolName,
            description: "Create an image.");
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
            tools: [openTool, settingsTool, imageTool],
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
            tools: [openTool, settingsTool, imageTool],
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

            var exposedOpen = Assert.IsAssignableFrom<AIFunction>(cfg.Tools.Definitions!.Single(t => t.Name == "lumi_browser_open"));
            var exposedSettings = Assert.IsAssignableFrom<AIFunction>(cfg.Tools.Definitions!.Single(t => t.Name == "manage_settings"));

            // Full descriptions, schemas, and execution remain completely intact (no truncation).
            Assert.Equal(openDescription, exposedOpen.Description);
            Assert.Equal(openTool.JsonSchema.GetRawText(), exposedOpen.JsonSchema.GetRawText());
            var result = await exposedOpen.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["url"] = "https://example.com"
            }));
            Assert.Equal("opened:https://example.com", result?.ToString());

            // In Minimal, most Lumi custom tools defer behind tool search; in Full, only progressive tools defer.
            var expectedOpenDefer = promptDetail == PromptDetailLevel.Minimal
                ? CopilotToolDefer.Auto
                : CopilotToolDefer.Never;
            Assert.Equal(expectedOpenDefer, Assert.IsType<CopilotToolDefer>(exposedOpen.AdditionalProperties["defer"]));
            Assert.Equal(CopilotToolDefer.Auto, Assert.IsType<CopilotToolDefer>(exposedSettings.AdditionalProperties["defer"]));

            // It replaces Copilot's native tool of that name, which no level defers.
            var exposedImage = Assert.IsAssignableFrom<AIFunction>(cfg.Tools.Definitions!.Single(t => t.Name == GeneratedImageResults.ToolName));
            Assert.Equal(CopilotToolDefer.Never, Assert.IsType<CopilotToolDefer>(exposedImage.AdditionalProperties["defer"]));

            Assert.NotNull(cfg.Tools.Search);
            Assert.True(cfg.Tools.Search!.Enabled);
            Assert.Equal(0, cfg.Tools.Search.DeferThreshold);
        }

        // With nothing of Lumi's to defer, only Minimal enables Tools.Search, for the chat's connectors.
        foreach (var tools in new List<AIFunction>[] { [imageTool], [] })
        {
            var nothingToDeferConfig = SessionConfigBuilder.Build(
                systemPrompt: "sys",
                model: "gpt-6-luna",
                workingDirectory: null,
                mcpPlan: null,
                skillDirectories: [],
                customAgents: [],
                tools: tools,
                reasoningEffort: null,
                userInputHandler: null,
                onPermission: null,
                hooks: null,
                promptDetail: promptDetail);

            if (promptDetail == PromptDetailLevel.Minimal)
            {
                Assert.NotNull(nothingToDeferConfig.Tools.Search);
                Assert.True(nothingToDeferConfig.Tools.Search!.Enabled);
                Assert.Equal(0, nothingToDeferConfig.Tools.Search.DeferThreshold);
            }
            else
            {
                Assert.Null(nothingToDeferConfig.Tools.Search);
            }
        }
    }

    [Fact]
    public void SessionConfigBuilder_MinimalKeepsAFewSmallToolsLoaded()
    {
        using var viewModel = new ChatViewModel(new DataStore(new AppData()), TestCopilot.Shared);
        var config = SessionConfigBuilder.Build(
            systemPrompt: "sys",
            model: "gpt-6-luna",
            workingDirectory: null,
            mcpPlan: null,
            skillDirectories: [],
            customAgents: [],
            tools: ChatViewModelAgentRoutingTests.InvokeBuildCustomTools(viewModel),
            reasoningEffort: null,
            userInputHandler: null,
            onPermission: null,
            hooks: null,
            promptDetail: PromptDetailLevel.Minimal);

        // These are the tools Lumi really offers, so renaming one can't quietly put it back behind tool search.
        var loaded = config.Tools.Definitions!
            .Where(static tool => CopilotToolDefer.Never.Equals(tool.AdditionalProperties["defer"]))
            .Select(static tool => tool.Name)
            .Order(StringComparer.Ordinal);
        Assert.Equal(
            ["announce_file", "ask_input", "ask_question", "lumi_fetch", "read_chat", "recall_memory", "search_chats"],
            loaded);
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

        // So does a local API chat, whose prompt and tools come from its caller.
        var apiChat = new Chat { Title = "API", LocalApiKeyId = Guid.NewGuid(), AgentId = minimalAgent.Id };
        Assert.Equal(PromptDetailLevel.Full, chatVm.ResolveEffectivePromptDetail(apiChat, byokToken));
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
