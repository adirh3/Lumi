using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Lumi.Models;
using Lumi.Services.ImageGeneration;
using Microsoft.Extensions.AI;

namespace Lumi.Services;

public sealed class LightweightSessionOptions
{
    public required string SystemPrompt { get; init; }
    public string? Model { get; init; }

    /// <summary>The AI feature (<see cref="AiFeatureIds"/>) the session serves. Without <see cref="Model"/>, it picks the
    /// feature's model, or the background model when the feature follows it.</summary>
    public string? Feature { get; init; }
    public bool Streaming { get; init; }
    internal Action<string>? OnChunk { get; init; }
    internal Action<AssistantUsageEvent>? OnUsage { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? ConfigDir { get; init; }
    public List<AIFunction>? Tools { get; init; }
    public Microsoft.Copilot.ProviderConfig? Provider { get; init; }
    public string? ProviderModelId { get; init; }
    public ModelCapabilitiesOverride? ModelCapabilities { get; init; }
}

/// <summary>
/// Builds <see cref="CreateSessionOptions"/> and <see cref="ResumeSessionOptions"/>
/// for creating and resuming Copilot sessions with consistent defaults.
    /// </summary>
    public static class SessionConfigBuilder
    {
        private const string ClientName = "lumi";

        /// <summary>
        /// Copilot owns capability discovery. With this on, the runtime finds skills, agents and
        /// MCP servers from every mechanism it supports — project folders, the signed-in user's
        /// profile, plugins and built-ins — so Lumi never has to enumerate the file system for
        /// them. Per-chat opt-outs are expressed with <c>DisabledMcpServers</c> and
        /// <c>DisabledSkills</c> rather than by withholding configuration.
        /// </summary>
        private const bool EnableSdkConfigDiscovery = true;

        /// <summary>Helper sessions stay isolated and cheap: no capability discovery at all.</summary>
        private const bool EnableLightweightConfigDiscovery = false;

        /// <summary>
        /// Lumi is a single-user desktop client (like VS Code), so MCP OAuth tokens must be persisted
        /// in the OS keychain and shared across sessions. The SDK default (<c>null</c>) maps to
        /// <see cref="McpOAuthTokenStorageMode.InMemory"/>, which discards tokens when a session ends —
        /// intended for multitenant hosts. Because Lumi creates and resumes sessions frequently
        /// (reloads, reconnects, per-chat lifecycle), in-memory tokens are lost at every session
        /// boundary, so OAuth MCP servers re-prompt or drop mid-conversation. Persisting them lets the
        /// runtime's browserless fallback silently reuse the cached token on every reconnect.
        /// </summary>
        private const McpOAuthTokenStorageMode McpOAuthTokenStorage = McpOAuthTokenStorageMode.Persistent;

        /// <summary>
        /// Reasoning models (e.g. the GPT-5 family) never expose their raw chain-of-thought — they
        /// only emit it as an opt-in summary that defaults to "none". Without requesting a summary the
        /// model still reasons, but no reasoning text reaches the client, so the transcript shows none.
        /// Request a detailed summary so reasoning stays visible; the CLI ignores this for models that
        /// don't support configurable reasoning summaries.
        /// </summary>
        public static readonly ReasoningSummary DefaultReasoningSummary = ReasoningSummary.Detailed;

    /// <summary>Built-in namespaces that Lumi provides itself and should not be duplicated by the SDK.</summary>
    private static ToolSet ExcludedBuiltInTools()
        => new ToolSet()
            .AddBuiltIn("web_fetch")
            .AddBuiltIn("browser")
            .AddBuiltIn("ask_user");

    /// <summary>
    /// Builds a <see cref="CreateSessionOptions"/> for creating a new session.
    /// </summary>
    public static CreateSessionOptions Build(
        string? systemPrompt,
        string? model,
        string? workingDirectory,
        McpSessionPlan? mcpPlan,
        List<string>? skillDirectories,
        List<CustomAgentConfig>? customAgents,
        List<AIFunction>? tools,
        string? reasoningEffort,
        Func<UserInputRequest, UserInputInvocation, Task<UserInputResponse>>? userInputHandler,
        Func<PermissionRequest, PermissionInvocation, Task<PermissionDecision>>? onPermission,
        SessionHooks? hooks,
        string? agentName = null,
        string? contextTier = null,
        Microsoft.Copilot.ProviderConfig? provider = null,
        bool enableCapabilityDiscovery = true,
        ISkillProvider? skillProvider = null,
        ModelCapabilitiesOverride? modelCapabilities = null,
        IReadOnlyList<string>? pluginDirectories = null,
        string? providerModelId = null,
        ByokSessionCatalog? byokCatalog = null,
        bool disableGitHubCapi = false,
        PromptDetailLevel promptDetail = PromptDetailLevel.Full)
    {
        var config = new CreateSessionOptions
        {
            ClientName = ClientName,
            Model = SessionModelId(model, provider, providerModelId),
            WorkingDirectory = workingDirectory,
            ConfigDirectory = GetDefaultConfigDir(),
            EnableConfigDiscovery = enableCapabilityDiscovery && EnableSdkConfigDiscovery,
            Inference = CreateInferenceOptions(model, reasoningEffort, contextTier, provider, providerModelId,
                modelCapabilities, byokCatalog),
            Events = new SessionEventOptions { Streaming = true },
            Filesystem = new CreateSessionFilesystemOptions { TrackFileChanges = true },
            State = new SessionStateOptions
            {
                EnableCrossSessionStore = true,
                InfiniteSessions = new InfiniteSessionConfig { Enabled = true }
            },
            Permissions = new SessionPermissionOptions { OnRequest = onPermission ?? PermissionHandler.ApproveAll },
            GitHub = CreateGitHubOptions(model, provider, disableGitHubCapi, hasCatalog: byokCatalog is not null),
            Skills = new SessionSkillOptions { Provider = skillProvider },
            Tools = new SessionToolOptions { ExcludedTools = ExcludedBuiltInTools() },
            Mcp = new SessionMcpOptions
            {
                OauthTokenStorage = McpOAuthTokenStorage,
                EnableApps = enableCapabilityDiscovery && NativeBrowserLogic.IsEmbeddedBrowserAvailable
            },
            Canvases = new SessionCanvasOptions
            {
                RequestRenderer = enableCapabilityDiscovery && NativeBrowserLogic.IsEmbeddedBrowserAvailable
            },
            Extensions = BuildExtensionOptions(enableCapabilityDiscovery),
            Agents = new SessionAgentOptions(),
            Interaction = new SessionInteractionOptions(),
            Hooks = new SessionHookOptions(),
            Plugins = new SessionPluginOptions(),
            Policy = new SessionPolicyOptions()
        };

        Populate(config, systemPrompt, mcpPlan, skillDirectories,
            customAgents, tools, userInputHandler, hooks, agentName, enableCapabilityDiscovery, promptDetail);
        ApplySessionPluginDirectories(config, enableCapabilityDiscovery, pluginDirectories);

        return config;
    }

    /// <summary>
    /// Builds a <see cref="ResumeSessionOptions"/> for resuming an existing session.
    /// </summary>
    /// <remarks>
    /// File-change tracking (what lets an edit put back the files the agent changed) only starts
    /// with a session's first turn: a session resumed after untracked turns stays untracked, and a
    /// tracked one keeps tracking.
    /// </remarks>
    public static ResumeSessionOptions BuildForResume(
        string? systemPrompt,
        string? model,
        string? workingDirectory,
        McpSessionPlan? mcpPlan,
        List<string>? skillDirectories,
        List<CustomAgentConfig>? customAgents,
        List<AIFunction>? tools,
        string? reasoningEffort,
        Func<UserInputRequest, UserInputInvocation, Task<UserInputResponse>>? userInputHandler,
        Func<PermissionRequest, PermissionInvocation, Task<PermissionDecision>>? onPermission,
        SessionHooks? hooks,
        string? agentName = null,
        string? contextTier = null,
        Microsoft.Copilot.ProviderConfig? provider = null,
        bool enableCapabilityDiscovery = true,
        ISkillProvider? skillProvider = null,
        ModelCapabilitiesOverride? modelCapabilities = null,
        IReadOnlyList<string>? pluginDirectories = null,
        string? providerModelId = null,
        ByokSessionCatalog? byokCatalog = null,
        bool disableGitHubCapi = false,
        PromptDetailLevel promptDetail = PromptDetailLevel.Full)
    {
        var config = new ResumeSessionOptions
        {
            ContinuePendingWork = false,
            ClientName = ClientName,
            Model = SessionModelId(model, provider, providerModelId),
            WorkingDirectory = workingDirectory,
            ConfigDirectory = GetDefaultConfigDir(),
            EnableConfigDiscovery = enableCapabilityDiscovery && EnableSdkConfigDiscovery,
            Inference = CreateInferenceOptions(model, reasoningEffort, contextTier, provider, providerModelId,
                modelCapabilities, byokCatalog),
            Events = new SessionEventOptions { Streaming = true },
            Filesystem = new ResumeSessionFilesystemOptions { TrackFileChanges = true },
            State = new SessionStateOptions
            {
                EnableCrossSessionStore = true,
                InfiniteSessions = new InfiniteSessionConfig { Enabled = true }
            },
            Permissions = new SessionPermissionOptions { OnRequest = onPermission ?? PermissionHandler.ApproveAll },
            GitHub = CreateGitHubOptions(model, provider, disableGitHubCapi, hasCatalog: byokCatalog is not null),
            Skills = new SessionSkillOptions { Provider = skillProvider },
            Tools = new SessionToolOptions { ExcludedTools = ExcludedBuiltInTools() },
            Mcp = new SessionMcpOptions
            {
                OauthTokenStorage = McpOAuthTokenStorage,
                EnableApps = enableCapabilityDiscovery && NativeBrowserLogic.IsEmbeddedBrowserAvailable
            },
            Canvases = new ResumeSessionCanvasOptions
            {
                RequestRenderer = enableCapabilityDiscovery && NativeBrowserLogic.IsEmbeddedBrowserAvailable
            },
            Extensions = BuildExtensionOptions(enableCapabilityDiscovery),
            Agents = new SessionAgentOptions(),
            Interaction = new SessionInteractionOptions(),
            Hooks = new SessionHookOptions(),
            Plugins = new SessionPluginOptions(),
            Policy = new SessionPolicyOptions()
        };

        Populate(config, systemPrompt, mcpPlan, skillDirectories,
            customAgents, tools, userInputHandler, hooks, agentName, enableCapabilityDiscovery, promptDetail);
        ApplySessionPluginDirectories(config, enableCapabilityDiscovery, pluginDirectories);

        return config;
    }

    /// <summary>
    /// Builds the bare <see cref="ResumeSessionOptions"/> of a handle resumed only to read a session (to
    /// fork it, or to see which files an edit can put back): no prompt, tools or connectors, and no
    /// capability discovery, which would start every discovered MCP server for a handle thrown away at once.
    /// The model is left unset so an unavailable model from an older turn cannot block the read.
    /// </summary>
    public static ResumeSessionOptions BuildForReadOnlyResume(
        ByokSessionCatalog? byokCatalog = null,
        bool disableGitHubCapi = false)
        => BuildForResume(
            systemPrompt: null, model: null,
            workingDirectory: null, mcpPlan: null,
            skillDirectories: null, customAgents: null, tools: null, reasoningEffort: null,
            userInputHandler: null, onPermission: null, hooks: null,
            enableCapabilityDiscovery: false,
            byokCatalog: byokCatalog, disableGitHubCapi: disableGitHubCapi);

    /// <summary>
    /// Builds a lightweight single-purpose <see cref="CreateSessionOptions"/> for helper flows.
    /// One-shot callers delete the session after use. A warm helper must use native
    /// transient queries rather than append unrelated requests to its conversation.
    /// </summary>
    public static CreateSessionOptions BuildLightweight(LightweightSessionOptions options)
    {
        var config = new CreateSessionOptions
        {
            ClientName = ClientName,
            Model = SessionModelId(options.Model, options.Provider, options.ProviderModelId),
            WorkingDirectory = options.WorkingDirectory,
            ConfigDirectory = options.ConfigDir ?? GetDefaultConfigDir(),
            EnableConfigDiscovery = EnableLightweightConfigDiscovery,
            Inference = CreateInferenceOptions(
                options.Model, null, null, options.Provider, options.ProviderModelId, options.ModelCapabilities),
            Events = new SessionEventOptions { Streaming = options.Streaming },
            State = new SessionStateOptions
            {
                EnableCrossSessionStore = false,
                InfiniteSessions = new InfiniteSessionConfig { Enabled = false }
            },
            Permissions = new SessionPermissionOptions { OnRequest = PermissionHandler.ApproveAll },
            GitHub = CreateGitHubOptions(options.Model, options.Provider),
            Skills = new SessionSkillOptions { Enabled = false },
            Mcp = new SessionMcpOptions { EnableApps = false },
            Canvases = new SessionCanvasOptions { RequestRenderer = false },
            Extensions = new SessionExtensionOptions { Enabled = false },
            Tools = new SessionToolOptions(),
            Agents = new SessionAgentOptions(),
            Interaction = new SessionInteractionOptions(),
            Hooks = new SessionHookOptions(),
            Plugins = new SessionPluginOptions(),
            Policy = new SessionPolicyOptions(),
            SystemMessage = new SystemMessageConfig
            {
                Content = options.SystemPrompt,
                Mode = SystemMessageMode.Replace
            }
        };

        if (options.Tools is { Count: > 0 })
        {
            config.Tools.Definitions = DescribeLumiTools(options.Tools);
            config.Tools.AvailableTools = options.Tools.Select(t => t.Name).ToList();
        }
        else
        {
            config.Tools.AvailableTools = [];
            config.Tools.ExcludedTools = ExcludeAllToolSources();
        }

        return config;
    }

    /// <summary>
    /// A session that only holds a chat's connectors. Nothing is ever asked of a model, but the runtime wants one: this one
    /// leads nowhere, so the session asks nothing of Copilot either.
    /// </summary>
    /// <param name="servers">Those of the chat's <paramref name="connectors"/> to open.</param>
    internal static CreateSessionOptions BuildForConnectors(
        SessionMcpOptions connectors, IDictionary<string, McpServerConfig>? servers, string? workingDirectory)
    {
        var config = BuildLightweight(new()
        {
            SystemPrompt = "", WorkingDirectory = workingDirectory, Model = "none", ProviderModelId = "none",
            Provider = new() { Type = "openai", BaseUrl = "http://127.0.0.1:9" }
        });
        config.Tools = new SessionToolOptions();
        (config.Mcp.Servers, config.Mcp.DisabledServers, config.Mcp.OauthTokenStorage) = (servers, connectors.DisabledServers, connectors.OauthTokenStorage);
        return config;
    }

    internal static void ApplyProviderRouting(
        SessionOptionsBase config,
        string? wireModel,
        ProviderConfig provider,
        string? providerModelId,
        ModelCapabilitiesOverride? capabilities,
        string? providerEndpointId = null)
    {
        var providerName = ByokConfigHelper.GetSessionProviderName(providerEndpointId);
        config.Inference ??= new SessionInferenceOptions();
        config.GitHub ??= new SessionGitHubOptions();
        config.Model = SessionModelId(wireModel, provider, providerModelId, providerName);
        config.Inference.Providers = [CreateNamedProvider(provider, providerName)];
        config.Inference.Models = [CreateProviderModel(provider, wireModel, providerModelId, capabilities, providerName)];
        config.Inference.Capabilities = null;
        config.GitHub.Capi = new Microsoft.Copilot.CapiSessionOptions { Enabled = false };
    }

    internal static SetModelOptions CreateSetModelOptions(
        string? selection,
        string? reasoningEffort,
        string? contextTier,
        ModelCapabilitiesOverride? capabilities = null,
        ByokModel? byokModel = null)
    {
#pragma warning disable GHCP001 // Switch the Auto model and its advertised routing preference atomically.
        return new SetModelOptions
        {
            ReasoningEffort = string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort,
            ReasoningSummary = DefaultReasoningSummary,
            ContextTier = CreateContextTier(contextTier),
            ModelCapabilities = CreateSessionLimits(capabilities, byokModel),
            AutoTier = CopilotModelCatalog.GetAutoTier(selection),
            ResetAutoTier = CopilotAccountSelection.ModelOf(selection) == "auto"
        };
#pragma warning restore GHCP001
    }

    /// <summary>
    /// The token limits that go with the context size chosen for a session. Everything else is left out: the
    /// runtime applies this to the session's sub-agents too, and the session's catalog already has what each model
    /// supports and its own prompt limit.
    /// </summary>
    private static ModelCapabilitiesOverride? CreateSessionLimits(
        ModelCapabilitiesOverride? capabilities,
        ByokModel? byokModel)
    {
        if (capabilities?.Limits is not { } limits || byokModel is null)
            return null;

        return new ModelCapabilitiesOverride
        {
            Limits = new ModelCapabilitiesOverrideLimits
            {
                MaxContextWindowTokens = limits.MaxContextWindowTokens,
                MaxPromptTokens = ResolveEffectiveMaxPromptTokens(
                    byokModel.MaxPromptTokens,
                    ResolveMaxContextWindowTokens(capabilities),
                    byokModel.MaxOutputTokens),
                MaxOutputTokens = limits.MaxOutputTokens,
                Vision = limits.Vision
            }
        };
    }

    /// <summary>
    /// The host's answer to a native permission request. In Full access the runtime's allow-all mode
    /// normally answers first, and this approves anything still routed here. Every other request waits
    /// for Lumi: a person on an approval card, or, in Auto-review, the reviewer's recommendation.
    /// </summary>
    internal static Func<PermissionRequest, PermissionInvocation, Task<PermissionDecision>> BuildPermissionHandler(
        Func<ApprovalMode> mode) => (request, _) =>
        Task.FromResult(NeedsPerson(mode(), request) ? PermissionDecision.NoResult() : PermissionDecision.ApproveOnce());

    /// <summary>
    /// True when Lumi must not approve a request on its own: stricter modes, an Always-ask rule or
    /// managed policy (which forbids host auto-approval), a request kind this SDK doesn't know, or a
    /// request to leave the command sandbox. A job run reporting its outcome only tells Lumi how the run
    /// shows, so it never waits for anyone but such a rule or policy.
    /// </summary>
    internal static bool NeedsPerson(ApprovalMode mode, PermissionRequest request)
    {
        if (request.ManagedApprovalRequired == true)
            return true;
        if (IsJobOutcomeReport(request))
            return false;
        return mode != ApprovalMode.FullAccess
               || request.GetType() == typeof(PermissionRequest)
               || request is PermissionRequestShell { RequestSandboxBypass: true }
               || request is PermissionRequestWrite { RequestSandboxBypass: true }
               || request is PermissionRequestRead { RequestSandboxBypass: true }
               || request is PermissionRequestUrl { RequestSandboxBypass: true };
    }

    private static bool IsJobOutcomeReport(PermissionRequest request)
        => request is PermissionRequestCustomTool { ToolName: "manage_jobs", Args: { ValueKind: System.Text.Json.JsonValueKind.Object } args }
           && args.TryGetProperty("action", out var action)
           && action.ValueKind == System.Text.Json.JsonValueKind.String
           && string.Equals(action.GetString()?.Trim(), "report_outcome", StringComparison.OrdinalIgnoreCase);

    // Keep everyday tools available across lookups and resumes in Full mode; only infrequent,
    // explicitly requested operations go through Copilot's native tool search.
    private static bool IsProgressive(string name) => name is "manage_settings" or "manage_plugins";

    // Minimal defers Lumi's other tools too, so their full schemas load on demand without shrinking or
    // disabling them, except a few small ones: a local model that must look announce_file up often ends its
    // reply without it, and every lookup changes the tool list, so the whole prompt is read again.
    // image_generation stands in for Copilot's native tool, which stays loaded at both levels. A tool can also
    // declare that it never defers, as a Factory's do.
    private static bool ShouldDeferTool(AIFunction tool, PromptDetailLevel promptDetail)
        => IsProgressive(tool.Name) || (promptDetail == PromptDetailLevel.Minimal
            && tool.Name is not ("announce_file" or "ask_question" or "ask_input" or "lumi_fetch"
                or "search_chats" or "read_chat" or "recall_memory" or GeneratedImageResults.ToolName)
            && !CopilotToolDefer.Never.Equals(tool.AdditionalProperties.GetValueOrDefault("defer")));

    private static List<AIFunctionDeclaration> DescribeLumiTools(
        List<AIFunction> tools,
        PromptDetailLevel promptDetail = PromptDetailLevel.Full)
        => tools.ConvertAll<AIFunctionDeclaration>(tool => new LumiTool(tool, ShouldDeferTool(tool, promptDetail)));

    private sealed class LumiTool(AIFunction innerFunction, bool defer) : DelegatingAIFunction(innerFunction)
    {
        public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; } = Describe(innerFunction, defer);

        private static Dictionary<string, object?> Describe(AIFunction function, bool defer)
        {
            var properties = new Dictionary<string, object?>(function.AdditionalProperties, StringComparer.Ordinal)
            {
                ["defer"] = defer ? CopilotToolDefer.Auto : CopilotToolDefer.Never
            };
            // Tools that only read or talk to the user run without approval in every mode.
            if (Permissions.ApprovalPolicy.SkipsApproval(function.Name))
                properties["skip_permission"] = true;
            return properties;
        }
    }

    private static string GetDefaultConfigDir()
    {
        var configDir = DataStore.CopilotConfigDir;
        if (!Directory.Exists(configDir))
            Directory.CreateDirectory(configDir);
        return configDir;
    }

    private static ToolSet ExcludeAllToolSources()
        => new ToolSet()
            .AddBuiltIn("*")
            .AddMcp("*")
            .AddCustom("*");

    internal static void ApplyLocalApiScope(SessionOptionsBase config, Chat chat)
    {
        if (chat.LocalApiKeyId is null)
            return;

        config.State.EnableCrossSessionStore = false;
        if (chat.ProjectId is null && config.Mcp.Servers is { Count: > 0 })
            config.Tools.ExcludedTools = new ToolSet().AddBuiltIn("*").AddCustom("*");
        else if (chat.ProjectId is null)
        {
            config.Tools.AvailableTools = [];
            config.Tools.ExcludedTools = ExcludeAllToolSources();
        }
    }

    /// <summary>
    /// Hands a session the skill roots its own configuration would not reach.
    /// </summary>
    /// <remarks>
    /// Config discovery resolves a session's "personal" skill scope from its config directory, and
    /// Lumi points that at its own folder to keep Lumi's Copilot configuration isolated. Without
    /// this the user's <c>~/.copilot</c> skills are discovered and offered but fail to activate.
    /// Runtime discovery paths and configured personal skill folders add to config discovery
    /// rather than replacing it, so project, plugin and built-in skills keep loading normally.
    /// </remarks>
    private static void ApplySessionSkillRoots(
        SessionOptionsBase config,
        bool enableCapabilityDiscovery,
        List<string>? skillDirectories)
    {
        if (!enableCapabilityDiscovery || skillDirectories is not { Count: > 0 })
            return;

        config.Skills.Directories = skillDirectories;
    }

    /// <summary>
    /// Loads the user's installed Copilot plugins into a session.
    /// </summary>
    /// <remarks>
    /// The runtime installs plugins into its own home and only loads them for sessions configured
    /// from there; Lumi's sessions use Lumi's folder. Like discovery itself this needs a resolved
    /// snapshot: a plugin's MCP servers start unless named in DisabledMcpServers, which is derived
    /// from that snapshot.
    /// </remarks>
    private static void ApplySessionPluginDirectories(
        SessionOptionsBase config,
        bool enableCapabilityDiscovery,
        IReadOnlyList<string>? pluginDirectories)
    {
        if (!enableCapabilityDiscovery || pluginDirectories is not { Count: > 0 })
            return;

        config.Plugins.Directories = pluginDirectories.ToList();
    }

    // A warm attachment replaces the SDK handle, not the native session. Register all of
    // its callbacks again without continuing pending work or recording an extra resume.
    internal static ResumeSessionOptions ForExtensionAttachment(SessionOptionsBase source)
    {
        var resume = source is ResumeSessionOptions existing ? existing.Clone() : new ResumeSessionOptions
        {
            ClientName = source.ClientName,
            WorkingDirectory = source.WorkingDirectory,
            ConfigDirectory = source.ConfigDirectory,
            EnableConfigDiscovery = source.EnableConfigDiscovery,
            SystemMessage = source.SystemMessage,
            Inference = source.Inference,
            Events = source.Events,
            Filesystem = new()
            {
                TrackFileChanges = source.Filesystem.TrackFileChanges,
                AdditionalDirectories = source.Filesystem.AdditionalDirectories
            },
            State = source.State,
            Permissions = source.Permissions,
            GitHub = source.GitHub,
            Skills = source.Skills,
            Tools = source.Tools,
            Mcp = source.Mcp,
            Canvases = new() { RequestRenderer = source.Canvases.RequestRenderer },
            Extensions = source.Extensions,
            Agents = source.Agents,
            Interaction = source.Interaction,
            Hooks = source.Hooks,
            Plugins = source.Plugins,
            Policy = source.Policy
        };
        resume.Model = null;
        resume.SuppressResumeEvent = true;
        resume.ContinuePendingWork = false;
        return resume;
    }

    private static SessionExtensionOptions BuildExtensionOptions(bool enableCapabilityDiscovery)
    {
        var enabled = enableCapabilityDiscovery && NativeBrowserLogic.IsEmbeddedBrowserAvailable
            && CopilotExtensionLaunchProvider.NodePath is not null;
        return new()
        {
            Enabled = enabled,
            SdkPath = enabled ? CopilotService.BundledExtensionSdkPath : null
        };
    }

    internal static Verbosity CreateResponseVerbosity(ResponseDetailLevel detail) => detail switch
    {
        ResponseDetailLevel.Concise => Verbosity.Low,
        ResponseDetailLevel.Balanced => Verbosity.Medium,
        ResponseDetailLevel.Detailed => Verbosity.High,
        _ => throw new ArgumentOutOfRangeException(nameof(detail), detail, "Unknown response detail.")
    };

    internal static ContextTier? CreateContextTier(string? contextTier)
    {
        if (string.IsNullOrWhiteSpace(contextTier))
            return null;

        return contextTier.Trim().ToLowerInvariant() switch
        {
            ModelContextWindowTiers.Default => ContextTier.Default,
            ModelContextWindowTiers.LongContext => ContextTier.LongContext,
            var tier => new ContextTier(tier)
        };
    }

    /// <summary>Sets the optional properties shared by full chat creation and resume.</summary>
    private static void Populate(
        SessionOptionsBase config,
        string? systemPrompt,
        McpSessionPlan? mcpPlan,
        List<string>? skillDirectories,
        List<CustomAgentConfig>? customAgents,
        List<AIFunction>? tools,
        Func<UserInputRequest, UserInputInvocation, Task<UserInputResponse>>? userInputHandler,
        SessionHooks? hooks,
        string? agentName,
        bool enableCapabilityDiscovery = true,
        PromptDetailLevel promptDetail = PromptDetailLevel.Full)
    {
        config.Inference.ReasoningSummary = DefaultReasoningSummary;

        if (!string.IsNullOrWhiteSpace(systemPrompt))
            config.SystemMessage = new SystemMessageConfig
            {
                Content = systemPrompt,
                Mode = SystemMessageMode.Append
            };

        config.Skills.Enabled = enableCapabilityDiscovery || config.Skills.Provider is not null;
        if (!enableCapabilityDiscovery)
            config.Skills.IncludedBuiltinSkills = [];

        ApplySessionSkillRoots(config, enableCapabilityDiscovery, skillDirectories);

        if (customAgents is { Count: > 0 })
            config.Agents.Definitions = customAgents;

        if (tools is { Count: > 0 })
            config.Tools.Definitions = DescribeLumiTools(tools, promptDetail);

        // Auto alone still sends schemas below the runtime's default 30-tool threshold. Minimal always lowers
        // it: a chat with no Lumi tool to defer can still have connectors whose tools should wait.
        if (promptDetail == PromptDetailLevel.Minimal || tools?.Any(static tool => IsProgressive(tool.Name)) == true)
            config.Tools.Search = new ToolSearchConfig { Enabled = true, DeferThreshold = 0 };

        if (mcpPlan is not null)
        {
            config.Mcp.Servers = mcpPlan.Servers;
            if (mcpPlan.DisabledServerNames.Count > 0)
                config.Mcp.DisabledServers = mcpPlan.DisabledServerNames.ToList();
        }

        if (userInputHandler is not null)
            config.Interaction.OnUserInputRequest = userInputHandler;

        if (hooks is not null)
            config.Hooks.Handlers = hooks;

        if (!string.IsNullOrWhiteSpace(agentName))
            config.Agents.Selected = agentName;
    }

    private static SessionInferenceOptions CreateInferenceOptions(
        string? model,
        string? reasoningEffort,
        string? contextTier,
        ProviderConfig? provider,
        string? providerModelId,
        ModelCapabilitiesOverride? modelCapabilities,
        ByokSessionCatalog? byokCatalog = null)
    {
        var inference = new SessionInferenceOptions
        {
            ReasoningEffort = string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort,
            ContextTier = CreateContextTier(contextTier),
            Capabilities = provider is null && byokCatalog is null ? modelCapabilities : null
        };

        if (byokCatalog is not null)
        {
            if (byokCatalog.Providers.Count > 0)
                inference.Providers = byokCatalog.Providers.ToList();
            if (byokCatalog.Models.Count > 0)
                inference.Models = byokCatalog.Models.ToList();
            return inference;
        }

        if (provider is not null)
        {
            var providerName = ByokConfigHelper.SessionProviderName;
            inference.Providers = [CreateNamedProvider(provider, providerName)];
            inference.Models = [CreateProviderModel(provider, model, providerModelId, modelCapabilities, providerName)];
        }

        return inference;
    }

    private static SessionGitHubOptions CreateGitHubOptions(
        string? model,
        ProviderConfig? provider,
        bool disableGitHubCapi = false,
        bool hasCatalog = false)
    {
        Microsoft.Copilot.CapiSessionOptions? capi;
        if (disableGitHubCapi || (provider is not null && !hasCatalog))
        {
            capi = new Microsoft.Copilot.CapiSessionOptions { Enabled = false };
        }
        else if (hasCatalog)
        {
            // Explicitly set Enabled=true on multi-provider chat sessions so resuming a session
            // originally created with UseBYOKOnly=true re-enables CAPI once the toggle is turned off.
            var copilotSelection = provider is null
                && !ByokConfigHelper.TryParseSessionModelId(model, out _, out _)
                && !CopilotAccountSelection.IsQualified(model)
                ? model
                : null;
            capi = CopilotModelCatalog.CreateCapiOptions(copilotSelection)
                ?? new Microsoft.Copilot.CapiSessionOptions();
            capi.Enabled = true;
        }
        else
        {
            capi = CopilotAccountSelection.IsQualified(model) ? null : CopilotModelCatalog.CreateCapiOptions(model);
        }

        return new()
        {
            Capi = capi,
            TelemetryEnabled = false
        };
    }

    private static string? SessionModelId(
        string? model,
        ProviderConfig? provider,
        string? providerModelId,
        string? providerName = null)
    {
        if (provider is null)
            return CopilotAccountSelection.IsQualified(model) ? model : CopilotModelCatalog.GetWireModelId(model);

        return $"{providerName ?? ByokConfigHelper.SessionProviderName}/{GetProviderModelId(provider, model, providerModelId)}";
    }

    private static string GetProviderModelId(ProviderConfig provider, string? model, string? providerModelId)
    {
        var id = string.IsNullOrWhiteSpace(providerModelId)
            ? string.IsNullOrWhiteSpace(provider.ModelId) ? model : provider.ModelId
            : providerModelId;
        return string.IsNullOrWhiteSpace(id) || id.Contains('/') ? "selected" : id;
    }

    internal static Microsoft.Copilot.NamedProviderConfig CreateNamedProvider(
        ProviderConfig provider,
        string providerName)
        => new()
        {
            Name = providerName,
            Type = provider.Type,
            WireApi = provider.WireApi,
            BaseUrl = provider.BaseUrl,
            ApiKey = provider.ApiKey,
            BearerToken = provider.BearerToken,
            BearerTokenProvider = provider.BearerTokenProvider,
            Azure = provider.Azure,
            Headers = provider.Headers
        };

    private static Microsoft.Copilot.ProviderModelConfig CreateProviderModel(
        ProviderConfig provider,
        string? model,
        string? providerModelId,
        ModelCapabilitiesOverride? capabilities,
        string providerName)
    {
        var contextWindow = ResolveMaxContextWindowTokens(capabilities);
        return new()
        {
            Provider = providerName,
            Id = GetProviderModelId(provider, model, providerModelId),
            ModelId = provider.ModelId ?? model,
            WireModel = provider.WireModel ?? model,
            Name = model,
            MaxPromptTokens = ResolveEffectiveMaxPromptTokens(
                provider.MaxPromptTokens, contextWindow, provider.MaxOutputTokens),
            MaxContextWindowTokens = contextWindow,
            MaxOutputTokens = provider.MaxOutputTokens,
            Capabilities = capabilities
        };
    }

    internal static int? ResolveMaxContextWindowTokens(ModelCapabilitiesOverride? capabilities)
        => capabilities?.Limits?.MaxContextWindowTokens is > 0 and <= int.MaxValue and var limit
            ? (int)limit
            : null;

    // Without an explicit MaxPromptTokens, the runtime defaults BYOK models to 128K even when a
    // larger MaxContextWindowTokens is declared, triggering premature compaction.
    internal static int? ResolveEffectiveMaxPromptTokens(
        int? explicitMaxPromptTokens,
        int? maxContextWindowTokens,
        int? maxOutputTokens)
    {
        if (explicitMaxPromptTokens is > 0)
            return explicitMaxPromptTokens;
        if (maxContextWindowTokens is not > 0)
            return null;
        return maxOutputTokens is > 0 && maxOutputTokens.Value < maxContextWindowTokens.Value
            ? maxContextWindowTokens.Value - maxOutputTokens.Value
            : maxContextWindowTokens.Value;
    }
}
