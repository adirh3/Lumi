using System.Collections.Generic;
using System.Linq;
using Lumi.Models;

namespace Lumi.Services;

internal static class AppDataSnapshotFactory
{
    /// <param name="includeChats">False when chats live in the chat database rather than the index file.</param>
    public static AppData CreateIndexSnapshot(AppData source, bool includeChats = true)
    {
        var settings = source.Settings;

        return new AppData
        {
            Settings = new UserSettings
            {
                UserName = settings.UserName,
                UserSex = settings.UserSex,
                IsOnboarded = settings.IsOnboarded,
                HandledSetupSuggestions = settings.HandledSetupSuggestions is null ? [] : [.. settings.HandledSetupSuggestions],
                AllowAppSetupSuggestions = settings.AllowAppSetupSuggestions,
                DefaultsSeeded = settings.DefaultsSeeded,
                CodingLumiSeeded = settings.CodingLumiSeeded,
                CodingLumiBrowserToolsSeeded = settings.CodingLumiBrowserToolsSeeded,
                CodeReviewerIndependenceSeeded = settings.CodeReviewerIndependenceSeeded,
                CurrentChatManagementToolSeeded = settings.CurrentChatManagementToolSeeded,
                Language = settings.Language,
                LaunchAtStartup = settings.LaunchAtStartup,
                StartMinimized = settings.StartMinimized,
                MinimizeToTray = settings.MinimizeToTray,
                GlobalHotkey = settings.GlobalHotkey,
                NotificationsEnabled = settings.NotificationsEnabled,
                OfferCopiedCapabilities = settings.OfferCopiedCapabilities,
                DismissedUpdateBannerToken = settings.DismissedUpdateBannerToken,
                IncludePrereleases = settings.IncludePrereleases,
                LastSeenWhatsNewVersion = settings.LastSeenWhatsNewVersion,
                IsDarkTheme = settings.IsDarkTheme,
                FollowSystemTheme = settings.FollowSystemTheme,
                AccentColor = settings.AccentColor,
                WindowMaterial = settings.WindowMaterial,
                PresenceBrightness = settings.PresenceBrightness,
                IsCompactDensity = settings.IsCompactDensity,
                UiScalePercent = settings.UiScalePercent,
                ShowAmbientPresence = settings.ShowAmbientPresence,
                AnimatePresenceWhileWorking = settings.AnimatePresenceWhileWorking,
                ShowAnimations = settings.ShowAnimations,
                SendWithEnter = settings.SendWithEnter,
                VoiceLanguage = settings.VoiceLanguage,
                ShowTimestamps = settings.ShowTimestamps,
                ShowToolCalls = settings.ShowToolCalls,
                ShowReasoning = settings.ShowReasoning,
                ExpandReasoningWhileStreaming = settings.ExpandReasoningWhileStreaming,
                AutoGenerateTitles = settings.AutoGenerateTitles,
                IdleSessionTimeoutMinutes = settings.IdleSessionTimeoutMinutes,
                EnableProgrammaticToolCalling = settings.EnableProgrammaticToolCalling,
                SuggestFollowUps = settings.SuggestFollowUps,
                PersonalSkillDirectories = [.. settings.PersonalSkillDirectories],
                DefaultApprovalMode = settings.DefaultApprovalMode,
                ApprovalRules = CloneApprovalRules(settings.ApprovalRules),
                Sandbox = CloneSandbox(settings.Sandbox),
                AwayApprovalBehavior = settings.AwayApprovalBehavior,
                LocalApiKeys = [.. settings.LocalApiKeys],
                AcpGrants = [.. settings.AcpGrants],
                PreferredModel = settings.PreferredModel,
                CopilotPrimaryAccount = settings.CopilotPrimaryAccount,
                BackgroundModel = settings.BackgroundModel,
                AiFeatureModels = new Dictionary<string, string>(settings.AiFeatureModels),
                FavoriteModelIds = settings.FavoriteModelIds is null ? [] : [.. settings.FavoriteModelIds],
                ReasoningEffort = settings.ReasoningEffort,
                ResponseDetail = settings.ResponseDetail,
                PromptDetail = settings.PromptDetail,
                GlobalCustomInstructions = settings.GlobalCustomInstructions,
                UseMcpProxy = settings.UseMcpProxy,
                UseLazyMcpInitialization = settings.UseLazyMcpInitialization,
                McpToolTimeoutSeconds = settings.McpToolTimeoutSeconds,
                McpRegistryUrls = settings.McpRegistryUrls is null ? [] : [.. settings.McpRegistryUrls],
                ContextWindowTier = settings.ContextWindowTier,
                ChatGptHostId = settings.ChatGptHostId,
                Agents = [.. settings.Agents],
                DefaultAgentModel = settings.DefaultAgentModel,
                ByokEndpoints = settings.ByokEndpoints
                    .Select(e => new ByokEndpoint
                    {
                        Id = e.Id,
                        ConnectionProviderId = e.ConnectionProviderId,
                        CredentialExpiresAt = e.CredentialExpiresAt,
                        Account = e.Account?.Clone(),
                        FoundryIdentity = e.FoundryIdentity,
                        Name = e.Name,
                        ProviderType = e.ProviderType,
                        BaseUrl = e.BaseUrl,
                        WireApi = e.WireApi,
                        AzureApiVersion = e.AzureApiVersion,
                        IsEnabled = e.IsEnabled,
                        ApiKeyMode = e.ApiKeyMode,
                        ApiKeyEnvVar = e.ApiKeyEnvVar,
                        ApiKey = e.ApiKey,
                        Headers = e.Headers is null
                            ? new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase)
                            : new System.Collections.Generic.Dictionary<string, string>(e.Headers, System.StringComparer.OrdinalIgnoreCase),
                    })
                    .ToList(),
                ByokModels = settings.ByokModels
                    .Select(m => new ByokModel
                    {
                        Id = m.Id,
                        EndpointId = m.EndpointId,
                        ModelId = m.ModelId,
                        DisplayName = m.DisplayName,
                        IsEnabled = m.IsEnabled,
                        SupportsReasoningEffort = m.SupportsReasoningEffort,
                        SupportsVision = m.SupportsVision,
                        SupportsVisionOverride = m.SupportsVisionOverride,
                        PromptDetail = m.PromptDetail,
                        ReasoningEffortDisabled = m.ReasoningEffortDisabled,
                        SupportedReasoningEfforts = m.SupportedReasoningEfforts?.ToList() ?? [],
                        DefaultReasoningEffort = m.DefaultReasoningEffort,
                        DefaultContextWindowTokens = m.DefaultContextWindowTokens,
                        LongContextWindowTokens = m.LongContextWindowTokens,
                        // Advanced inference / rate-limit settings must be carried into the
                        // persisted snapshot — omitting them here silently drops the values on
                        // every save, so the in-memory model keeps the value but data.json always
                        // shows null (the "saved as null" symptom).
                        MaxOutputTokens = m.MaxOutputTokens,
                        MaxPromptTokens = m.MaxPromptTokens,
                        MaxRequestsPerMinute = m.MaxRequestsPerMinute,
                    })
                    .ToList(),
                UseBYOKOnly = settings.UseBYOKOnly,
                EnableImageGeneration = settings.EnableImageGeneration,
                ImageGenerationProvider = settings.ImageGenerationProvider,
                ImageGenerationModel = settings.ImageGenerationModel,
                ImageGenerationWatermark = settings.ImageGenerationWatermark,
                EnableMemoryAutoSave = settings.EnableMemoryAutoSave,
                EnableMemoryAutoMaintenance = settings.EnableMemoryAutoMaintenance,
                EnableDailyBriefs = settings.EnableDailyBriefs,
                AutoSaveChats = settings.AutoSaveChats,
                WindowWidth = settings.WindowWidth,
                WindowHeight = settings.WindowHeight,
                WindowLeft = settings.WindowLeft,
                WindowTop = settings.WindowTop,
                SidebarWidth = settings.SidebarWidth,
                SidebarCollapsed = settings.SidebarCollapsed,
                ChatListGroupByStatus = settings.ChatListGroupByStatus,
                IsMaximized = settings.IsMaximized,
                HasImportedBrowserCookies = settings.HasImportedBrowserCookies,
                // Phone companion. This snapshot is field-by-field, so anything omitted here is
                // silently dropped on every save: without these, enabling phone access and pairing a
                // device both "worked" until the next launch, then reverted to off/unpaired.
                RemoteAccessEnabled = settings.RemoteAccessEnabled,
                RemoteAccessPort = settings.RemoteAccessPort,
                RemoteAllowInsecureLan = settings.RemoteAllowInsecureLan,
                RemoteUseDevTunnel = settings.RemoteUseDevTunnel,
                RemoteTailscaleHttpsEnabled = settings.RemoteTailscaleHttpsEnabled,
                RemoteDevTunnelId = settings.RemoteDevTunnelId,
                DeviceName = settings.DeviceName,
                HubEnabled = settings.HubEnabled,
                HubDiscoverable = settings.HubDiscoverable,
                RemoteHostId = settings.RemoteHostId,
                HubComputers = [.. settings.HubComputers],
                RemotePairedDevices = settings.RemotePairedDevices
                    .Select(CloneRemotePairedDevice)
                    .ToList(),
                RemoteWebPushKey = settings.RemoteWebPushKey,
                PhoneNotificationsEnabled = settings.PhoneNotificationsEnabled,
                PhoneNotificationAwayMinutes = settings.PhoneNotificationAwayMinutes,
                MyLumi = settings.MyLumi.Clone(),
            },
            Chats = includeChats
                ? source.Chats.Select(chat => CloneChatIndex(chat, settings.AutoSaveChats)).ToList()
                : [],
            ChatTags = source.ChatTags
                .Select(static tag => new ChatTag
                {
                    Id = tag.Id,
                    Name = tag.Name,
                    Color = tag.Color
                })
                .ToList(),
            Projects = source.Projects
                .Select(static p => new Project
                 {
                     Id = p.Id,
                     Name = p.Name,
                     Instructions = p.Instructions,
                     WorkingDirectory = p.WorkingDirectory,
                     AutoSyncMainBranchDaily = p.AutoSyncMainBranchDaily,
                     DefaultNewChatsUseWorktree = p.DefaultNewChatsUseWorktree,
                     LastMainBranchSyncAttemptAt = p.LastMainBranchSyncAttemptAt,
                     LastMainBranchSyncAt = p.LastMainBranchSyncAt,
                     LastMainBranchSyncError = p.LastMainBranchSyncError,
                     AdditionalContextDirectories = [..p.AdditionalContextDirectories],
                     ApprovalMode = p.ApprovalMode,
                     ApprovalRules = CloneApprovalRules(p.ApprovalRules),
                     Sandbox = CloneSandbox(p.Sandbox),
                     CreatedAt = p.CreatedAt
                 })
                 .ToList(),
            Skills = source.Skills
                .Select(static s => new Skill
                {
                    Id = s.Id,
                    Name = s.Name,
                    Description = s.Description,
                    Content = s.Content,
                    IconGlyph = s.IconGlyph,
                    IsBuiltIn = s.IsBuiltIn,
                    CreatedAt = s.CreatedAt
                })
                .ToList(),
            Agents = source.Agents
                .Select(static a => new LumiAgent
                {
                    Id = a.Id,
                    Name = a.Name,
                    Description = a.Description,
                    SystemPrompt = a.SystemPrompt,
                    IconGlyph = a.IconGlyph,
                    IsBuiltIn = a.IsBuiltIn,
                    IsLearningAgent = a.IsLearningAgent,
                    SkillIds = [..a.SkillIds],
                    ToolNames = [..a.ToolNames],
                    HasExplicitToolSelection = a.HasExplicitToolSelection,
                    PromptDetail = a.PromptDetail,
                    McpServerIds = [..a.McpServerIds],
                    CreatedAt = a.CreatedAt
                })
                .ToList(),
            McpServers = source.McpServers
                .Select(static s => new McpServer
                {
                    Id = s.Id,
                    Name = s.Name,
                    Description = s.Description,
                    ServerType = s.ServerType,
                    Command = s.Command,
                    Args = [..s.Args],
                    Env = new(s.Env),
                    Url = s.Url,
                    Headers = new(s.Headers),
                    Tools = [..s.Tools],
                    Timeout = s.Timeout,
                    IsEnabled = s.IsEnabled,
                    CreatedAt = s.CreatedAt,
                    CatalogId = s.CatalogId
                })
                .ToList(),
            Sources = [.. source.Sources],
            SourceConnections = [.. source.SourceConnections],
            BackgroundJobs = source.BackgroundJobs
                .Select(CloneBackgroundJob)
                .ToList(),
            Memories = source.Memories
                .Select(static m => new Memory
                {
                    Id = m.Id,
                    Key = m.Key,
                    Content = m.Content,
                    Category = m.Category,
                    Scope = m.Scope,
                    ProjectId = m.ProjectId,
                    Status = m.Status,
                    Source = m.Source,
                    SourceChatId = m.SourceChatId,
                    CreatedAt = m.CreatedAt,
                    UpdatedAt = m.UpdatedAt,
                    LastReviewedAt = m.LastReviewedAt,
                    LastUsedAt = m.LastUsedAt,
                    Confidence = m.Confidence,
                    MaintenanceNote = m.MaintenanceNote
                })
                .ToList(),
            // The curator adds and drops briefs on a background thread; ToArray copies without a version check.
            Briefs = source.Briefs.ToArray()
                .Select(static b => new ContextBrief
                {
                    ProjectId = b.ProjectId,
                    Content = b.Content,
                    UpdatedAt = b.UpdatedAt,
                    CuratedThrough = b.CuratedThrough,
                    EditedByUser = b.EditedByUser,
                    Starters = b.Starters.ToList()
                })
                .ToList(),
            // Picked on the UI thread while a save may be copying; ToArray copies without a version check.
            StarterUses = source.StarterUses.ToArray()
                .Select(static use => new StarterUse
                {
                    Id = use.Id,
                    ProjectId = use.ProjectId,
                    Count = use.Count,
                    Score = use.Score,
                    LastUsedAt = use.LastUsedAt
                })
                .ToList(),
            PinnedSetups = CopySetupPins(source.PinnedSetups),
            HiddenSetups = CopySetupPins(source.HiddenSetups),
        };
    }

    // Changed on the UI thread while a save may be copying; ToArray copies without a version check.
    private static List<LaunchpadSetupPin> CopySetupPins(List<LaunchpadSetupPin> pins) => pins.ToArray()
        .Select(static pin => new LaunchpadSetupPin
        {
            Id = pin.Id,
            ProjectId = pin.ProjectId,
            AgentId = pin.AgentId,
            UseWorktree = pin.UseWorktree,
            ModelId = pin.ModelId,
            Effort = pin.Effort,
            Name = pin.Name,
            Icon = pin.Icon
        })
        .ToList();

    public static AppData MergeChatIndexChanges(
        AppData currentSnapshot,
        AppData persistedSnapshot,
        ISet<Guid> dirtyChatIds,
        ISet<Guid> deletedChatIds,
        bool backgroundJobsDirty,
        bool remotePairedDevicesDirty = false)
    {
        if (currentSnapshot.Chats.Count == 0 && persistedSnapshot.Chats.Count == 0)
        {
            if (!backgroundJobsDirty)
                currentSnapshot.BackgroundJobs = persistedSnapshot.BackgroundJobs.Select(CloneBackgroundJob).ToList();
            if (!remotePairedDevicesDirty)
            {
                currentSnapshot.Settings.RemoteAccessEnabled = persistedSnapshot.Settings.RemoteAccessEnabled;
                currentSnapshot.Settings.HubEnabled = persistedSnapshot.Settings.HubEnabled;
                currentSnapshot.Settings.HubDiscoverable = persistedSnapshot.Settings.HubDiscoverable;
                currentSnapshot.Settings.RemoteAccessPort = persistedSnapshot.Settings.RemoteAccessPort;
                currentSnapshot.Settings.RemoteAllowInsecureLan = persistedSnapshot.Settings.RemoteAllowInsecureLan;
                currentSnapshot.Settings.RemoteUseDevTunnel = persistedSnapshot.Settings.RemoteUseDevTunnel;
                currentSnapshot.Settings.RemoteTailscaleHttpsEnabled = persistedSnapshot.Settings.RemoteTailscaleHttpsEnabled;
                currentSnapshot.Settings.RemoteDevTunnelId = persistedSnapshot.Settings.RemoteDevTunnelId;
                currentSnapshot.Settings.RemoteWebPushKey = persistedSnapshot.Settings.RemoteWebPushKey;
                currentSnapshot.Settings.RemoteHostId = persistedSnapshot.Settings.RemoteHostId;
                currentSnapshot.Settings.RemotePairedDevices = persistedSnapshot.Settings.RemotePairedDevices
                    .Select(CloneRemotePairedDevice)
                    .ToList();
            }
            return currentSnapshot;
        }

        var currentChatsById = currentSnapshot.Chats.ToDictionary(static c => c.Id);
        var persistedChatIds = new HashSet<Guid>();
        var mergedChats = new List<Chat>(Math.Max(currentSnapshot.Chats.Count, persistedSnapshot.Chats.Count));

        foreach (var persistedChat in persistedSnapshot.Chats)
        {
            persistedChatIds.Add(persistedChat.Id);

            if (deletedChatIds.Contains(persistedChat.Id))
                continue;

            if (dirtyChatIds.Contains(persistedChat.Id)
                && currentChatsById.TryGetValue(persistedChat.Id, out var currentChat)
                && currentChat.UpdatedAt >= persistedChat.UpdatedAt)
            {
                mergedChats.Add(CloneChatIndex(currentChat));
                continue;
            }

            mergedChats.Add(CloneChatIndex(persistedChat));
        }

        foreach (var currentChat in currentSnapshot.Chats)
        {
            if (deletedChatIds.Contains(currentChat.Id)
                || persistedChatIds.Contains(currentChat.Id)
                || !dirtyChatIds.Contains(currentChat.Id))
            {
                continue;
            }

            mergedChats.Add(CloneChatIndex(currentChat));
        }

        currentSnapshot.Chats = mergedChats;
        if (!backgroundJobsDirty)
            currentSnapshot.BackgroundJobs = persistedSnapshot.BackgroundJobs.Select(CloneBackgroundJob).ToList();
        if (!remotePairedDevicesDirty)
        {
            currentSnapshot.Settings.RemoteAccessEnabled = persistedSnapshot.Settings.RemoteAccessEnabled;
            currentSnapshot.Settings.HubEnabled = persistedSnapshot.Settings.HubEnabled;
            currentSnapshot.Settings.HubDiscoverable = persistedSnapshot.Settings.HubDiscoverable;
            currentSnapshot.Settings.RemoteAccessPort = persistedSnapshot.Settings.RemoteAccessPort;
            currentSnapshot.Settings.RemoteAllowInsecureLan = persistedSnapshot.Settings.RemoteAllowInsecureLan;
            currentSnapshot.Settings.RemoteUseDevTunnel = persistedSnapshot.Settings.RemoteUseDevTunnel;
            currentSnapshot.Settings.RemoteTailscaleHttpsEnabled = persistedSnapshot.Settings.RemoteTailscaleHttpsEnabled;
            currentSnapshot.Settings.RemoteDevTunnelId = persistedSnapshot.Settings.RemoteDevTunnelId;
            currentSnapshot.Settings.RemoteWebPushKey = persistedSnapshot.Settings.RemoteWebPushKey;
            currentSnapshot.Settings.RemoteHostId = persistedSnapshot.Settings.RemoteHostId;
            currentSnapshot.Settings.RemotePairedDevices = persistedSnapshot.Settings.RemotePairedDevices
                .Select(CloneRemotePairedDevice)
                .ToList();
        }

        return currentSnapshot;
    }

    internal static List<ApprovalRule> CloneApprovalRules(IEnumerable<ApprovalRule> rules) =>
        rules.Select(static rule => new ApprovalRule
        {
            Id = rule.Id,
            Action = rule.Action,
            Kind = rule.Kind,
            Target = rule.Target,
            Remembered = rule.Remembered,
            CreatedAt = rule.CreatedAt
        }).ToList();

    internal static ProjectSandbox CloneSandbox(ProjectSandbox source) => new()
    {
        Enabled = source.Enabled,
        AllowInternet = source.AllowInternet,
        Folders = CloneSandboxFolders(source.Folders)
    };

    internal static SandboxSettings CloneSandbox(SandboxSettings source) => new()
    {
        Enabled = source.Enabled,
        AllowInternet = source.AllowInternet,
        Folders = CloneSandboxFolders(source.Folders)
    };

    internal static List<SandboxFolder> CloneSandboxFolders(IEnumerable<SandboxFolder> folders) =>
        folders.Select(static folder => new SandboxFolder { Path = folder.Path, Access = folder.Access }).ToList();

    private static RemotePairedDevice CloneRemotePairedDevice(RemotePairedDevice source) =>
        new()
        {
            DeviceId = source.DeviceId,
            DeviceName = source.DeviceName,
            AllowLiveBrowser = source.AllowLiveBrowser,
            Token = source.Token,
            IsComputer = source.IsComputer,
            PairedAt = source.PairedAt,
            LastSeenAt = source.LastSeenAt,
            WebPush = source.WebPush
        };

    private static BackgroundJob CloneBackgroundJob(BackgroundJob source)
    {
        return new BackgroundJob
        {
            Id = source.Id,
            ChatId = source.ChatId,
            Name = source.Name,
            Description = source.Description,
            Prompt = source.Prompt,
            TriggerType = source.TriggerType,
            ScheduleType = source.ScheduleType,
            IntervalMinutes = source.IntervalMinutes,
            DailyTime = source.DailyTime,
            DaysOfWeek = source.DaysOfWeek,
            MonthlyDay = source.MonthlyDay,
            CronExpression = source.CronExpression,
            RunAt = source.RunAt,
            ScriptContent = source.ScriptContent,
            ScriptLanguage = source.ScriptLanguage,
            BrowserUrl = source.BrowserUrl,
            BrowserReadySelector = source.BrowserReadySelector,
            BrowserTimeoutSeconds = source.BrowserTimeoutSeconds,
            Watch = source.Watch,
            SourceChatId = source.SourceChatId,
            ChatEventTypes = [.. source.ChatEventTypes],
            IsEnabled = source.IsEnabled,
            IsTemporary = source.IsTemporary,
            CreatedAt = source.CreatedAt,
            UpdatedAt = source.UpdatedAt,
            LastRunStartedAt = source.LastRunStartedAt,
            LastRunAt = source.LastRunAt,
            NextRunAt = source.NextRunAt,
            LastRunStatus = source.LastRunStatus,
            LastRunSummary = source.LastRunSummary,
            LastScriptOutput = source.LastScriptOutput,
            LastScriptExitCode = source.LastScriptExitCode,
            RunCount = source.RunCount,
            NoChangeBehavior = source.NoChangeBehavior,
            LastReportedStatus = source.LastReportedStatus,
            LastCheckedAt = source.LastCheckedAt,
            LastNotifiedAt = source.LastNotifiedAt
        };
    }

    private static Chat CloneChatIndex(Chat source, bool includeWaitingSends = true)
    {
        return new Chat
        {
            Id = source.Id,
            IsCompanion = source.IsCompanion,
            NeedsCompanionHandover = source.NeedsCompanionHandover,
            Instructions = source.Instructions,
            LocalApiKeyId = source.LocalApiKeyId,
            LocalApiWorkingDirectory = source.LocalApiWorkingDirectory,
            LocalApiRunOptions = source.LocalApiRunOptions,
            Title = source.Title,
            ProjectId = source.ProjectId,
            AgentId = source.AgentId,
            TagId = source.TagId,
            CopilotSessionId = source.CopilotSessionId,
            AgentRuntimeId = source.AgentRuntimeId,
            AgentSessionId = source.AgentSessionId,
            ApprovalMode = source.ApprovalMode,
            ApprovalRules = CloneApprovalRules(source.ApprovalRules),
            SandboxDisabled = source.SandboxDisabled,
            SandboxFolders = CloneSandboxFolders(source.SandboxFolders),
            CreatedAt = source.CreatedAt,
            UpdatedAt = source.UpdatedAt,
            ActiveSkillIds = [..source.ActiveSkillIds],
            ActiveExternalSkillNames = [..source.ActiveExternalSkillNames],
            ActiveMcpServerNames = [..source.ActiveMcpServerNames],
            HasExplicitMcpServerSelection = source.HasExplicitMcpServerSelection,
            SessionMode = source.SessionMode,
            SdkAgentName = source.SdkAgentName,
            WorktreePath = source.WorktreePath,
            LastRemoteDeviceId = source.LastRemoteDeviceId,
            LastRemoteRequestId = source.LastRemoteRequestId,
            LastRetriedErrorId = source.LastRetriedErrorId,
            MessageCount = source.MessageCount,
            Preview = source.Preview,
            LastModelUsed = source.LastModelUsed,
            LastReasoningEffortUsed = source.LastReasoningEffortUsed,
            LastContextWindowTierUsed = source.LastContextWindowTierUsed,
            TotalInputTokens = source.TotalInputTokens,
            TotalOutputTokens = source.TotalOutputTokens,
            CopilotCreditUsage = source.CopilotCreditUsage,
            ContextCurrentTokens = source.ContextCurrentTokens,
            HasExactContextUsage = source.HasExactContextUsage,
            ContextTokenLimit = source.ContextTokenLimit,
            PlanContent = source.PlanContent,
            FollowUpSuggestions = [..source.FollowUpSuggestions],
            FollowUpSuggestionAssistantMessageId = source.FollowUpSuggestionAssistantMessageId,
            ForkedFromChatId = source.ForkedFromChatId,
            ForkedFromTitle = source.ForkedFromTitle,
            ForkedFromMessage = source.ForkedFromMessage,
            ParentChatId = source.ParentChatId,
            IsPinned = source.IsPinned,
            IsArchived = source.IsArchived,
            IsPaused = source.IsPaused,
            UnfinishedTurn = source.UnfinishedTurn,
            PendingInputId = includeWaitingSends ? source.PendingInputId : null,
            WaitingSends = includeWaitingSends ? source.WaitingSends.Select(static message => message.Clone()).ToList() : [],
            PauseNeedsContinuation = source.PauseNeedsContinuation,
            PauseContinuesAutopilot = source.PauseContinuesAutopilot,
            DraftRunOptions = source.DraftRunOptions,
        };
    }
}
