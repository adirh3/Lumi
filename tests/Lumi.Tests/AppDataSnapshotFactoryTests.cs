using System.Reflection;
using System.Collections.Generic;
using System.Text.Json;
using Lumi.Models;
using Lumi.Services;
using Xunit;

namespace Lumi.Tests;

[Trait("Category", "CoreQA")]
public class AppDataSnapshotFactoryTests
{
    [Fact]
    public void PersonalSkillDirectories_DefaultForExistingProfilesButPreserveAnEmptyList()
    {
        var defaults = new UserSettings().PersonalSkillDirectories;
        var existing = JsonSerializer.Deserialize("{}", AppDataJsonContext.Default.UserSettings)!;
        Assert.Equal(defaults, existing.PersonalSkillDirectories);

        var empty = new UserSettings { PersonalSkillDirectories = [] };
        var restored = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(empty, AppDataJsonContext.Default.UserSettings),
            AppDataJsonContext.Default.UserSettings)!;
        Assert.Empty(restored.PersonalSkillDirectories);
    }

    [Fact]
    public void PersonalSkillDirectories_SurviveSnapshotsWithoutSharingTheMutableList()
    {
        var folder = Path.Combine(Path.GetTempPath(), "saved-personal-skills");
        var data = new AppData
        {
            Settings = new UserSettings { PersonalSkillDirectories = [folder] },
        };
        var snapshot = InvokeCreateIndexSnapshot(data);
        data.Settings.PersonalSkillDirectories.Clear();
        var restored = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(snapshot, AppDataJsonContext.Default.AppData),
            AppDataJsonContext.Default.AppData)!;

        Assert.Equal([folder], snapshot.Settings.PersonalSkillDirectories);
        Assert.Equal([folder], restored.Settings.PersonalSkillDirectories);
        Assert.Empty(data.Settings.PersonalSkillDirectories);
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("gpt-6-luna")]
    [InlineData("byok:private-helper")]
    public void BackgroundModel_SurvivesIndexSnapshotsAndJsonRoundTrip(string backgroundModel)
    {
        var data = new AppData
        {
            Settings = new UserSettings { BackgroundModel = backgroundModel, PreferredModel = "gpt-6-sol" }
        };
        var snapshot = InvokeCreateIndexSnapshot(data);
        data.Settings.BackgroundModel = "another-model";
        var json = JsonSerializer.Serialize(snapshot, AppDataJsonContext.Default.AppData);
        var restored = JsonSerializer.Deserialize(json, AppDataJsonContext.Default.AppData)!;

        Assert.Equal(backgroundModel, snapshot.Settings.BackgroundModel);
        Assert.Equal(backgroundModel, restored.Settings.BackgroundModel);
        Assert.Equal("gpt-6-sol", restored.Settings.PreferredModel);
    }

    [Fact]
    public void LastSeenWhatsNewVersion_SurvivesIndexSnapshotsAndJsonRoundTrip()
    {
        var existing = JsonSerializer.Deserialize("{}", AppDataJsonContext.Default.UserSettings)!;
        Assert.Equal("", existing.LastSeenWhatsNewVersion);

        var data = new AppData { Settings = new UserSettings { LastSeenWhatsNewVersion = "1.0.2" } };
        var snapshot = InvokeCreateIndexSnapshot(data);
        var restored = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(snapshot, AppDataJsonContext.Default.AppData),
            AppDataJsonContext.Default.AppData)!;

        Assert.Equal("1.0.2", snapshot.Settings.LastSeenWhatsNewVersion);
        Assert.Equal("1.0.2", restored.Settings.LastSeenWhatsNewVersion);
    }

    [Fact]
    public void IdleSessionTimeout_DefaultsToOneHourForExistingSettings()
    {
        var settings = JsonSerializer.Deserialize("{}", AppDataJsonContext.Default.UserSettings);

        Assert.Equal(60, new UserSettings().IdleSessionTimeoutMinutes);
        Assert.NotNull(settings);
        Assert.Equal(60, settings.IdleSessionTimeoutMinutes);
    }

    [Fact]
    public void IdleSessionTimeout_SurvivesSnapshotAndJsonRoundTrip()
    {
        var data = new AppData { Settings = new UserSettings { IdleSessionTimeoutMinutes = 180 } };
        var snapshot = InvokeCreateIndexSnapshot(data);
        var json = JsonSerializer.Serialize(snapshot, AppDataJsonContext.Default.AppData);
        var restored = JsonSerializer.Deserialize(json, AppDataJsonContext.Default.AppData);

        Assert.Equal(180, snapshot.Settings.IdleSessionTimeoutMinutes);
        Assert.NotNull(restored);
        Assert.Equal(180, restored.Settings.IdleSessionTimeoutMinutes);
    }

    [Fact]
    public void ProgrammaticToolCalling_DefaultsOffAndSurvivesSavingAnOptIn()
    {
        var legacy = JsonSerializer.Deserialize("{}", AppDataJsonContext.Default.UserSettings)!;
        Assert.False(legacy.EnableProgrammaticToolCalling);

        legacy.EnableProgrammaticToolCalling = true;
        var snapshot = InvokeCreateIndexSnapshot(new AppData { Settings = legacy });
        var restored = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(snapshot, AppDataJsonContext.Default.AppData), AppDataJsonContext.Default.AppData);

        Assert.True(restored!.Settings.EnableProgrammaticToolCalling);
    }

    [Fact]
    public void McpToolTimeout_DefaultsToThreeMinutesForExistingSettings()
    {
        var settings = JsonSerializer.Deserialize("{}", AppDataJsonContext.Default.UserSettings);

        Assert.Equal(180, new UserSettings().McpToolTimeoutSeconds);
        Assert.NotNull(settings);
        Assert.Equal(180, settings.McpToolTimeoutSeconds);
    }

    [Fact]
    public void McpToolTimeout_SurvivesSnapshotAndJsonRoundTrip()
    {
        var data = new AppData { Settings = new UserSettings { McpToolTimeoutSeconds = 600 } };
        var snapshot = InvokeCreateIndexSnapshot(data);
        var json = JsonSerializer.Serialize(snapshot, AppDataJsonContext.Default.AppData);
        var restored = JsonSerializer.Deserialize(json, AppDataJsonContext.Default.AppData);

        Assert.Equal(600, snapshot.Settings.McpToolTimeoutSeconds);
        Assert.NotNull(restored);
        Assert.Equal(600, restored.Settings.McpToolTimeoutSeconds);
    }

    [Fact]
    public void AppearanceAndChatCustomization_SurvivesSnapshotAndJsonRoundTrip()
    {
        var data = new AppData
        {
            Settings = new UserSettings
            {
                FollowSystemTheme = true,
                AccentColor = "sunset",
                WindowMaterial = UserSettings.WindowMaterialSolid,
                PresenceBrightness = UserSettings.PresenceBrightnessVivid,
                SuggestFollowUps = false,
                ExpandReasoningWhileStreaming = false,
            }
        };
        var snapshot = InvokeCreateIndexSnapshot(data);
        var json = JsonSerializer.Serialize(snapshot, AppDataJsonContext.Default.AppData);
        var restored = JsonSerializer.Deserialize(json, AppDataJsonContext.Default.AppData)!.Settings;

        Assert.True(restored.FollowSystemTheme);
        Assert.Equal("sunset", restored.AccentColor);
        Assert.Equal(UserSettings.WindowMaterialSolid, restored.WindowMaterial);
        Assert.Equal(UserSettings.PresenceBrightnessVivid, restored.PresenceBrightness);
        Assert.False(restored.SuggestFollowUps);
        Assert.False(restored.ExpandReasoningWhileStreaming);
    }

    [Fact]
    public void AppearanceAndChatCustomization_DefaultsForExistingSettings()
    {
        var settings = JsonSerializer.Deserialize("{}", AppDataJsonContext.Default.UserSettings)!;

        Assert.False(settings.FollowSystemTheme);
        Assert.Equal(UserSettings.DefaultAccentColor, settings.AccentColor);
        Assert.Equal(UserSettings.WindowMaterialAuto, settings.WindowMaterial);
        Assert.Equal(UserSettings.PresenceBrightnessBalanced, settings.PresenceBrightness);
        Assert.True(settings.SuggestFollowUps);
    }

    [Fact]
    public void DiscoverFields_SurviveSnapshotAndJsonRoundTrip()
    {
        var data = new AppData
        {
            Settings = new UserSettings { McpRegistryUrls = [UserSettings.DefaultMcpRegistryUrl, "https://registry.example"] },
            McpServers = [new McpServer { Name = "Microsoft Learn", CatalogId = "microsoftdocs/mcp" }]
        };
        var snapshot = InvokeCreateIndexSnapshot(data);
        data.Settings.McpRegistryUrls.Clear();
        var json = JsonSerializer.Serialize(snapshot, AppDataJsonContext.Default.AppData);
        var restored = JsonSerializer.Deserialize(json, AppDataJsonContext.Default.AppData)!;

        Assert.Equal([UserSettings.DefaultMcpRegistryUrl, "https://registry.example"], restored.Settings.McpRegistryUrls);
        Assert.Equal("microsoftdocs/mcp", Assert.Single(restored.McpServers).CatalogId);
        Assert.Equal([UserSettings.DefaultMcpRegistryUrl],
            JsonSerializer.Deserialize("{}", AppDataJsonContext.Default.UserSettings)!.McpRegistryUrls);
    }

    [Fact]
    public void BriefsAndTheirSetting_SurviveSnapshotAndJsonRoundTrip()
    {
        var projectId = Guid.NewGuid();
        var curatedThrough = new DateTimeOffset(2026, 10, 22, 5, 0, 0, TimeSpan.FromHours(3));
        var lastUsed = new DateTimeOffset(2026, 11, 9, 21, 30, 0, TimeSpan.FromHours(2));
        var data = new AppData
        {
            Settings = new UserSettings { EnableDailyBriefs = false },
            Briefs =
            [
                new ContextBrief
                {
                    ProjectId = projectId, Content = "## Now\n- Shipping 1.0", CuratedThrough = curatedThrough, EditedByUser = true,
                    Starters = ["Publish 1.0.2", "Continue the mobile smoothness work"],
                },
            ],
            StarterUses = [new StarterUse { Id = "plan.trip", ProjectId = projectId, Count = 3, Score = 2.5, LastUsedAt = lastUsed }],
        };
        var snapshot = InvokeCreateIndexSnapshot(data);
        data.Briefs[0].Content = "changed after the snapshot";
        data.Briefs[0].Starters = ["changed after the snapshot"];
        data.StarterUses[0].Count = 9;
        var json = JsonSerializer.Serialize(snapshot, AppDataJsonContext.Default.AppData);
        var restored = JsonSerializer.Deserialize(json, AppDataJsonContext.Default.AppData)!;

        Assert.False(restored.Settings.EnableDailyBriefs);
        var brief = Assert.Single(restored.Briefs);
        Assert.Equal(projectId, brief.ProjectId);
        Assert.Equal("## Now\n- Shipping 1.0", brief.Content);
        Assert.Equal(curatedThrough, brief.CuratedThrough);
        Assert.True(brief.EditedByUser);
        Assert.Equal(["Publish 1.0.2", "Continue the mobile smoothness work"], brief.Starters);
        var use = Assert.Single(restored.StarterUses);
        Assert.Equal(("plan.trip", projectId, 3, 2.5, lastUsed), (use.Id, use.ProjectId, use.Count, use.Score, use.LastUsedAt));
        Assert.True(JsonSerializer.Deserialize("{}", AppDataJsonContext.Default.UserSettings)!.EnableDailyBriefs);
        Assert.Empty(JsonSerializer.Deserialize("{\"briefs\":[{}]}", AppDataJsonContext.Default.AppData)!.Briefs[0].Starters);
    }

    [Fact]
    public void RemoteSecuritySnapshotReplacesEveryOwnerControlledField()
    {
        var store = new DataStore(new AppData
        {
            Settings = new UserSettings
            {
                RemoteAccessEnabled = true,
                HubEnabled = true,
                HubDiscoverable = true,
                RemoteAllowInsecureLan = true,
                RemoteAccessPort = 47653,
                RemoteDevTunnelId = "lumi-11111111111111111111111111111111",
                RemoteWebPushKey = "stale-key",
                RemotePairedDevices =
                [
                    new RemotePairedDevice { DeviceId = "stale", Token = "stale-token" }
                ]
            }
        });
        var persisted = new UserSettings
        {
            RemoteAccessEnabled = false,
            RemoteAllowInsecureLan = false,
            RemoteAccessPort = 49000,
            RemoteHostId = Guid.NewGuid(),
            RemoteDevTunnelId = "lumi-22222222222222222222222222222222",
            RemoteWebPushKey = "current-key",
            RemotePairedDevices =
            [
                new RemotePairedDevice
                {
                    DeviceId = "current",
                    Token = "current-token",
                    IsComputer = true,
                    WebPush = new RemoteWebPushSubscription { Endpoint = "https://fcm.googleapis.com/fcm/send/a", P256dh = "p", Auth = "a" }
                }
            ]
        };

        store.ApplyRemoteSecuritySnapshot(persisted);

        Assert.False(store.Data.Settings.RemoteAccessEnabled);
        Assert.False(store.Data.Settings.HubEnabled);
        Assert.False(store.Data.Settings.HubDiscoverable);
        Assert.False(store.Data.Settings.RemoteAllowInsecureLan);
        Assert.Equal(49000, store.Data.Settings.RemoteAccessPort);
        Assert.Equal(persisted.RemoteHostId, store.Data.Settings.RemoteHostId);
        Assert.Equal(persisted.RemoteDevTunnelId, store.Data.Settings.RemoteDevTunnelId);
        Assert.Equal("current-key", store.Data.Settings.RemoteWebPushKey);
        var device = Assert.Single(store.Data.Settings.RemotePairedDevices);
        Assert.Equal("current", device.DeviceId);
        Assert.True(device.IsComputer);
        Assert.Equal(persisted.RemotePairedDevices[0].WebPush, device.WebPush);
    }

    [Fact]
    public void ComputerVisibilityAndGrantsFollowTheRemoteSettingsOwner()
    {
        var host = new AppData();
        host.Settings.RemoteAccessEnabled = true;
        host.Settings.HubEnabled = true;
        host.Settings.HubDiscoverable = true;
        host.Settings.RemotePairedDevices.Add(new RemotePairedDevice { DeviceId = "laptop", IsComputer = true });
        var saved = AppDataSnapshotFactory.CreateIndexSnapshot(host);
        var merged = AppDataSnapshotFactory.MergeChatIndexChanges(new AppData(), saved,
            new HashSet<Guid>(), new HashSet<Guid>(), backgroundJobsDirty: false);
        Assert.True(merged.Settings.IsDiscoverable);
        Assert.True(Assert.Single(merged.Settings.RemotePairedDevices).IsComputer);
        var store = new DataStore(new AppData());
        store.ApplyRemoteSecuritySnapshot(merged.Settings);
        Assert.True(store.Data.Settings.IsDiscoverable);
        Assert.True(Assert.Single(store.SnapshotRemotePairedDevices()).IsComputer);
        store.Data.Settings.HubEnabled = false;
        Assert.False(store.Data.Settings.IsDiscoverable);
    }

    [Fact]
    public async Task DataStoreSnapshotAndRemoteDeviceMutationShareOneSynchronizationBoundary()
    {
        var store = new DataStore(new AppData());
        var mutate = Task.Run(() =>
        {
            for (var index = 0; index < 2_000; index++)
            {
                var id = $"device-{index % 25}";
                store.UpsertRemotePairedDevice(new RemotePairedDevice
                {
                    DeviceId = id,
                    DeviceName = id,
                    Token = Guid.NewGuid().ToString("N")
                });
                if (index % 3 == 0)
                    store.RemoveRemotePairedDevice(id);
            }
        });
        var snapshot = Task.Run(() =>
        {
            for (var index = 0; index < 2_000; index++)
                _ = store.CreateIndexSnapshot();
        });

        await Task.WhenAll(mutate, snapshot);
    }

    [Fact]
    public void CreateIndexSnapshot_PreservesSettingsReasoningEffort()
    {
        var source = new AppData
        {
            Settings = new UserSettings
            {
                PreferredModel = "gpt-5.4",
                ReasoningEffort = "high"
            }
        };

        var snapshot = InvokeCreateIndexSnapshot(source);

        Assert.Equal("gpt-5.4", snapshot.Settings.PreferredModel);
        Assert.Equal("high", snapshot.Settings.ReasoningEffort);
    }

    [Fact]
    public void AmbientPresence_DefaultsOnAndSurvivesIndexSnapshots()
    {
        var deserialized = JsonSerializer.Deserialize(
            "{}",
            AppDataJsonContext.Default.UserSettings);
        Assert.NotNull(deserialized);
        Assert.True(deserialized.ShowAmbientPresence);
        Assert.False(deserialized.AnimatePresenceWhileWorking);

        var source = new AppData
        {
            Settings = new UserSettings
            {
                ShowAmbientPresence = false,
                AnimatePresenceWhileWorking = true
            }
        };

        var snapshot = InvokeCreateIndexSnapshot(source);

        Assert.False(snapshot.Settings.ShowAmbientPresence);
        Assert.True(snapshot.Settings.AnimatePresenceWhileWorking);
    }

    [Fact]
    public void CreateIndexSnapshot_PreservesGlobalCustomInstructions()
    {
        var source = new AppData
        {
            Settings = new UserSettings
            {
                GlobalCustomInstructions = "Use metric units and concise answers."
            }
        };

        var snapshot = InvokeCreateIndexSnapshot(source);

        Assert.Equal(
            "Use metric units and concise answers.",
            snapshot.Settings.GlobalCustomInstructions);
    }

    [Fact]
    public void CreateIndexSnapshot_PreservesUseMcpProxy()
    {
        var source = new AppData { Settings = new UserSettings { UseMcpProxy = true } };

        var snapshot = InvokeCreateIndexSnapshot(source);

        Assert.True(snapshot.Settings.UseMcpProxy);
    }

    [Fact]
    public void AppDataJsonContext_SerializesUseMcpProxy()
    {
        var data = new AppData { Settings = new UserSettings { UseMcpProxy = true } };

        var json = JsonSerializer.Serialize(data, AppDataJsonContext.Default.AppData);
        using var document = JsonDocument.Parse(json);

        Assert.True(document.RootElement
            .GetProperty("settings")
            .GetProperty("useMcpProxy")
            .GetBoolean());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"useMcpProxy\":true}")]
    public void LazyMcpInitialization_DefaultsOffForExistingSettings(string json)
    {
        var settings = JsonSerializer.Deserialize(json, AppDataJsonContext.Default.UserSettings);

        Assert.False(new UserSettings().UseLazyMcpInitialization);
        Assert.NotNull(settings);
        Assert.False(settings.UseLazyMcpInitialization);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LazyMcpInitialization_SurvivesSnapshotAndJsonRoundTrip(bool enabled)
    {
        var source = new AppData
        {
            Settings = new UserSettings { UseLazyMcpInitialization = enabled }
        };

        var snapshot = InvokeCreateIndexSnapshot(source);
        var json = JsonSerializer.Serialize(snapshot, AppDataJsonContext.Default.AppData);
        using var document = JsonDocument.Parse(json);
        var restored = JsonSerializer.Deserialize(json, AppDataJsonContext.Default.AppData);

        Assert.NotSame(source.Settings, snapshot.Settings);
        Assert.Equal(enabled, snapshot.Settings.UseLazyMcpInitialization);
        Assert.Equal(enabled, document.RootElement
            .GetProperty("settings")
            .GetProperty("useLazyMcpInitialization")
            .GetBoolean());
        Assert.NotNull(restored);
        Assert.Equal(enabled, restored.Settings.UseLazyMcpInitialization);
        Assert.False(restored.Settings.UseMcpProxy);
    }

    [Fact]
    public void AppDataJsonContext_SerializesSettingsReasoningEffort()
    {
        var data = new AppData
        {
            Settings = new UserSettings
            {
                PreferredModel = "gpt-5.4",
                ReasoningEffort = "medium"
            }
        };

        var json = JsonSerializer.Serialize(data, AppDataJsonContext.Default.AppData);
        using var document = JsonDocument.Parse(json);

        Assert.Equal("medium", document.RootElement
            .GetProperty("settings")
            .GetProperty("reasoningEffort")
            .GetString());
    }

    [Fact]
    public void CreateIndexSnapshot_PreservesChatTagsAndAssignments()
    {
        var tag = new ChatTag
        {
            Name = "Research",
            Color = "#35C2A8"
        };
        var source = new AppData
        {
            ChatTags = [tag],
            Chats = [new Chat { Title = "Tagged chat", TagId = tag.Id }]
        };

        var snapshot = InvokeCreateIndexSnapshot(source);

        var copiedTag = Assert.Single(snapshot.ChatTags);
        Assert.NotSame(tag, copiedTag);
        Assert.Equal(tag.Id, copiedTag.Id);
        Assert.Equal("Research", copiedTag.Name);
        Assert.Equal("#35C2A8", copiedTag.Color);
        Assert.Equal(tag.Id, Assert.Single(snapshot.Chats).TagId);
    }

    [Fact]
    public void AppDataJsonContext_SerializesMemoryScopeAndMaintenanceFields()
    {
        var projectId = Guid.NewGuid();
        var data = new AppData
        {
            Settings = new UserSettings
            {
                EnableMemoryAutoMaintenance = false
            },
            Memories =
            [
                new Memory
                {
                    Key = "Lumi UI convention",
                    Content = "In Lumi, always use Strata controls for chat UI.",
                    Category = "Project",
                    Scope = MemoryScopes.Project,
                    ProjectId = projectId,
                    Status = MemoryStatuses.Active,
                    Confidence = 88,
                    MaintenanceNote = "Reviewed"
                }
            ]
        };

        var json = JsonSerializer.Serialize(data, AppDataJsonContext.Default.AppData);
        using var document = JsonDocument.Parse(json);

        Assert.False(document.RootElement.GetProperty("settings").GetProperty("enableMemoryAutoMaintenance").GetBoolean());
        var memory = document.RootElement.GetProperty("memories")[0];
        Assert.Equal(MemoryScopes.Project, memory.GetProperty("scope").GetString());
        Assert.Equal(projectId, memory.GetProperty("projectId").GetGuid());
        Assert.Equal(MemoryStatuses.Active, memory.GetProperty("status").GetString());
        Assert.Equal(88, memory.GetProperty("confidence").GetInt32());
        Assert.Equal("Reviewed", memory.GetProperty("maintenanceNote").GetString());
    }

    [Fact]
    public void AppDataJsonContext_SerializesProjectAdditionalContextDirectories()
    {
        var data = new AppData
        {
            Projects =
            [
                new Project
                {
                    Name = "Multi folder project",
                    WorkingDirectory = @"C:\Repo",
                    AdditionalContextDirectories = [@"C:\SharedSkills", @"D:\McpConfigs"]
                }
            ]
        };

        var json = JsonSerializer.Serialize(data, AppDataJsonContext.Default.AppData);
        using var document = JsonDocument.Parse(json);

        var project = document.RootElement.GetProperty("projects")[0];
        Assert.Equal(@"C:\SharedSkills", project.GetProperty("additionalContextDirectories")[0].GetString());
        Assert.Equal(@"D:\McpConfigs", project.GetProperty("additionalContextDirectories")[1].GetString());
    }

    [Fact]
    public void CreateIndexSnapshot_PreservesProjectAdditionalContextDirectories()
    {
        var source = new AppData
        {
            Projects =
            [
                new Project
                {
                    Name = "Multi folder project",
                    WorkingDirectory = @"C:\Repo",
                    AdditionalContextDirectories = [@"C:\SharedSkills", @"D:\McpConfigs"]
                }
            ]
        };

        var snapshot = InvokeCreateIndexSnapshot(source);

        var project = Assert.Single(snapshot.Projects);
        Assert.Equal([@"C:\SharedSkills", @"D:\McpConfigs"], project.AdditionalContextDirectories);
        Assert.NotSame(source.Projects[0].AdditionalContextDirectories, project.AdditionalContextDirectories);
    }

    [Fact]
    public void ProjectCodingSettings_AreSerializedAndPreservedInSnapshots()
    {
        var attempt = DateTimeOffset.Parse("2026-07-21T09:00:00+03:00");
        var success = attempt.AddMinutes(1);
        var source = new AppData
        {
            Projects =
            [
                new Project
                {
                    Name = "Code",
                    AutoSyncMainBranchDaily = true,
                    DefaultNewChatsUseWorktree = true,
                    LastMainBranchSyncAttemptAt = attempt,
                    LastMainBranchSyncAt = success,
                    LastMainBranchSyncError = "previous error"
                }
            ]
        };

        var json = JsonSerializer.Serialize(source, AppDataJsonContext.Default.AppData);
        using var document = JsonDocument.Parse(json);
        var serialized = document.RootElement.GetProperty("projects")[0];
        Assert.True(serialized.GetProperty("autoSyncMainBranchDaily").GetBoolean());
        Assert.True(serialized.GetProperty("defaultNewChatsUseWorktree").GetBoolean());

        var snapshot = InvokeCreateIndexSnapshot(source);
        var project = Assert.Single(snapshot.Projects);
        Assert.True(project.AutoSyncMainBranchDaily);
        Assert.True(project.DefaultNewChatsUseWorktree);
        Assert.Equal(attempt, project.LastMainBranchSyncAttemptAt);
        Assert.Equal(success, project.LastMainBranchSyncAt);
        Assert.Equal("previous error", project.LastMainBranchSyncError);
    }

    [Fact]
    public void CreateIndexSnapshot_PreservesAgentToolSelectionState()
    {
        var source = new AppData
        {
            Agents =
            [
                new LumiAgent
                {
                    Name = "Prompt-only Lumi",
                    HasExplicitToolSelection = true
                }
            ]
        };

        var snapshot = InvokeCreateIndexSnapshot(source);

        var agent = Assert.Single(snapshot.Agents);
        Assert.True(agent.HasExplicitToolSelection);
        Assert.True(agent.HasToolRestrictions);
        Assert.Empty(agent.ToolNames);
    }

    [Fact]
    public void AppDataJsonContext_SerializesAgentToolSelectionState()
    {
        var data = new AppData
        {
            Agents =
            [
                new LumiAgent
                {
                    Name = "Prompt-only Lumi",
                    HasExplicitToolSelection = true
                }
            ]
        };

        var json = JsonSerializer.Serialize(data, AppDataJsonContext.Default.AppData);
        using var document = JsonDocument.Parse(json);

        Assert.True(document.RootElement
            .GetProperty("agents")[0]
            .GetProperty("hasExplicitToolSelection")
            .GetBoolean());
    }

    [Fact]
    public void CreateIndexSnapshot_PreservesByokModelAdvancedSettings()
    {
        // Regression: the BYOK Advanced fields (token limits + RPM) were omitted from the
        // ByokModel clone in CreateIndexSnapshot, so every save dropped them and data.json
        // always showed null even though the in-memory model held the value.
        var source = new AppData
        {
            Settings = new UserSettings
            {
                ByokModels =
                [
                    new ByokModel
                    {
                        ModelId = "gpt-test",
                        DisplayName = "Test",
                        MaxOutputTokens = 4096,
                        MaxPromptTokens = 128000,
                        MaxRequestsPerMinute = 60,
                        SupportsReasoningEffort = true,
                        SupportedReasoningEfforts = ["low", "high"],
                        DefaultReasoningEffort = "low",
                        DefaultContextWindowTokens = 128000,
                        LongContextWindowTokens = 200000
                    }
                ]
            }
        };

        var snapshot = InvokeCreateIndexSnapshot(source);

        var model = Assert.Single(snapshot.Settings.ByokModels);
        Assert.Equal(4096, model.MaxOutputTokens);
        Assert.Equal(128000, model.MaxPromptTokens);
        Assert.Equal(60, model.MaxRequestsPerMinute);
        Assert.True(model.SupportsReasoningEffort);
        Assert.Equal(["low", "high"], model.SupportedReasoningEfforts);
        Assert.Equal("low", model.DefaultReasoningEffort);
        Assert.Equal(128000, model.DefaultContextWindowTokens);
        Assert.Equal(200000, model.LongContextWindowTokens);
    }

    [Fact]
    public void CreateIndexSnapshot_PreservesMemoryMaintenanceFields()
    {
        var projectId = Guid.NewGuid();
        var reviewedAt = new DateTimeOffset(2026, 4, 29, 10, 0, 0, TimeSpan.Zero);
        var source = new AppData
        {
            Settings = new UserSettings
            {
                EnableMemoryAutoMaintenance = false
            },
            Memories =
            [
                new Memory
                {
                    Key = "Lumi UI convention",
                    Content = "In Lumi, always use Strata controls for chat UI.",
                    Category = "Project",
                    Scope = MemoryScopes.Project,
                    ProjectId = projectId,
                    Status = MemoryStatuses.Archived,
                    LastReviewedAt = reviewedAt,
                    LastUsedAt = reviewedAt,
                    Confidence = 42,
                    MaintenanceNote = "Archived"
                }
            ]
        };

        var snapshot = InvokeCreateIndexSnapshot(source);

        Assert.False(snapshot.Settings.EnableMemoryAutoMaintenance);
        var memory = Assert.Single(snapshot.Memories);
        Assert.Equal(MemoryScopes.Project, memory.Scope);
        Assert.Equal(projectId, memory.ProjectId);
        Assert.Equal(MemoryStatuses.Archived, memory.Status);
        Assert.Equal(reviewedAt, memory.LastReviewedAt);
        Assert.Equal(reviewedAt, memory.LastUsedAt);
        Assert.Equal(42, memory.Confidence);
        Assert.Equal("Archived", memory.MaintenanceNote);
    }

    [Fact]
    public void AppDataJsonContext_SerializesChatReasoningEffort()
    {
        var data = new AppData
        {
            Chats =
            [
                CreateChat(
                    Guid.NewGuid(),
                    title: "Serializer check",
                    copilotSessionId: null,
                    updatedAt: new DateTimeOffset(2026, 3, 31, 18, 30, 0, TimeSpan.Zero),
                    lastModelUsed: "gpt-5.4",
                    lastReasoningEffortUsed: "medium")
            ]
        };

        var json = JsonSerializer.Serialize(data, AppDataJsonContext.Default.AppData);
        using var document = JsonDocument.Parse(json);

        var chat = document.RootElement.GetProperty("chats")[0];
        Assert.Equal("medium", chat.GetProperty("lastReasoningEffortUsed").GetString());
    }

    [Fact]
    public void CreateIndexSnapshot_AndJsonContext_PreserveChatPinState()
    {
        var source = new AppData
        {
            Chats =
            [
                CreateChat(
                    Guid.NewGuid(),
                    title: "Pinned chat",
                    copilotSessionId: null,
                    updatedAt: new DateTimeOffset(2026, 7, 19, 17, 0, 0, TimeSpan.Zero),
                    isPinned: true)
            ]
        };

        var snapshot = InvokeCreateIndexSnapshot(source);
        Assert.True(Assert.Single(snapshot.Chats).IsPinned);

        var json = JsonSerializer.Serialize(snapshot, AppDataJsonContext.Default.AppData);
        using var document = JsonDocument.Parse(json);
        Assert.True(document.RootElement.GetProperty("chats")[0].GetProperty("isPinned").GetBoolean());
    }

    [Fact]
    public void AppDataJsonContext_SerializesChatContextUsage()
    {
        var data = new AppData
        {
            Chats =
            [
                CreateChat(
                    Guid.NewGuid(),
                    title: "Context usage check",
                    copilotSessionId: null,
                    updatedAt: new DateTimeOffset(2026, 3, 31, 18, 30, 0, TimeSpan.Zero),
                    contextCurrentTokens: 42_000,
                    contextTokenLimit: 128_000)
            ]
        };

        var json = JsonSerializer.Serialize(data, AppDataJsonContext.Default.AppData);
        using var document = JsonDocument.Parse(json);

        var chat = document.RootElement.GetProperty("chats")[0];
        Assert.Equal(42_000, chat.GetProperty("contextCurrentTokens").GetInt64());
        Assert.Equal(128_000, chat.GetProperty("contextTokenLimit").GetInt64());
    }

    [Fact]
    public void AppDataJsonContext_SerializesChatFollowUpSuggestions()
    {
        var assistantMessageId = Guid.NewGuid();
        var data = new AppData
        {
            Chats =
            [
                CreateChat(
                    Guid.NewGuid(),
                    title: "Suggestion check",
                    copilotSessionId: null,
                    updatedAt: new DateTimeOffset(2026, 4, 27, 17, 0, 0, TimeSpan.Zero),
                    followUpSuggestions: ["Run code review", "Push changes"],
                    followUpSuggestionAssistantMessageId: assistantMessageId)
            ]
        };

        var json = JsonSerializer.Serialize(data, AppDataJsonContext.Default.AppData);
        using var document = JsonDocument.Parse(json);

        var chat = document.RootElement.GetProperty("chats")[0];
        Assert.Equal("Run code review", chat.GetProperty("followUpSuggestions")[0].GetString());
        Assert.Equal("Push changes", chat.GetProperty("followUpSuggestions")[1].GetString());
        Assert.Equal(assistantMessageId, chat.GetProperty("followUpSuggestionAssistantMessageId").GetGuid());
    }

    [Fact]
    public void AppDataJsonContext_DeserializesMissingExternalSkillNamesAsEmptyList()
    {
        var chatId = Guid.NewGuid();
        var json = $$"""
            {
              "settings": {},
              "chats": [
                {
                  "id": "{{chatId}}",
                  "title": "Legacy chat",
                  "activeSkillIds": [],
                  "activeMcpServerNames": []
                }
              ],
              "projects": [],
              "skills": [],
              "agents": [],
              "mcpServers": [],
              "memories": []
            }
            """;

        var data = JsonSerializer.Deserialize(json, AppDataJsonContext.Default.AppData);

        var chat = Assert.Single(data!.Chats);
        Assert.NotNull(chat.ActiveExternalSkillNames);
        Assert.Empty(chat.ActiveExternalSkillNames);
        Assert.NotNull(chat.FollowUpSuggestions);
        Assert.Empty(chat.FollowUpSuggestions);
    }

    [Fact]
    public void AppDataJsonContext_SerializesBackgroundJobs()
    {
        var chatId = Guid.NewGuid();
        var sourceChatId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var data = new AppData
        {
            BackgroundJobs =
            [
                new BackgroundJob
                {
                    Id = jobId,
                    ChatId = chatId,
                    Name = "Hotel monitor",
                    Prompt = "Watch London hotel prices.",
                    TriggerType = BackgroundJobTriggerTypes.ChatEvent,
                    SourceChatId = sourceChatId,
                    ChatEventTypes = [ChatLifecycleEventTypes.Idle],
                    IsEnabled = true
                }
            ]
        };

        var json = JsonSerializer.Serialize(data, AppDataJsonContext.Default.AppData);
        using var document = JsonDocument.Parse(json);

        var job = document.RootElement.GetProperty("backgroundJobs")[0];
        Assert.Equal(jobId, job.GetProperty("id").GetGuid());
        Assert.Equal("Hotel monitor", job.GetProperty("name").GetString());
        Assert.Equal(sourceChatId, job.GetProperty("sourceChatId").GetGuid());
        Assert.Equal("idle", job.GetProperty("chatEventTypes")[0].GetString());
    }

    [Fact]
    public void CreateIndexSnapshot_PreservesBackgroundJobs()
    {
        var chatId = Guid.NewGuid();
        var sourceChatId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var source = new AppData
        {
            BackgroundJobs =
            [
                new BackgroundJob
                {
                    Id = jobId,
                    ChatId = chatId,
                    Name = "PR watcher",
                    Description = "Wait for a PR check.",
                    Prompt = "Wake when CI finishes.",
                    TriggerType = BackgroundJobTriggerTypes.Script,
                    ScriptContent = "Write-Output done",
                    ScriptLanguage = BackgroundJobScriptLanguages.PowerShell,
                    SourceChatId = sourceChatId,
                    ChatEventTypes = [ChatLifecycleEventTypes.TurnEnd, ChatLifecycleEventTypes.Idle],
                    IsEnabled = true,
                    IsTemporary = true,
                    LastRunStatus = BackgroundJobRunStatuses.Watching,
                    LastRunSummary = "Watching...",
                    RunCount = 2
                }
            ]
        };

        var snapshot = InvokeCreateIndexSnapshot(source);

        var job = Assert.Single(snapshot.BackgroundJobs);
        Assert.Equal(jobId, job.Id);
        Assert.Equal(chatId, job.ChatId);
        Assert.Equal("PR watcher", job.Name);
        Assert.Equal(BackgroundJobTriggerTypes.Script, job.TriggerType);
        Assert.Equal("Write-Output done", job.ScriptContent);
        Assert.Equal(sourceChatId, job.SourceChatId);
        Assert.Equal([ChatLifecycleEventTypes.TurnEnd, ChatLifecycleEventTypes.Idle], job.ChatEventTypes);
        Assert.Equal(2, job.RunCount);
    }

    [Fact]
    public void MergeChatIndexChanges_PreservesPersistedChat_WhenLocalChatWasNotMarkedDirty()
    {
        var chatId = Guid.NewGuid();
        var currentSnapshot = new AppData
        {
            Chats =
            [
                CreateChat(
                    chatId,
                    title: "Stale local",
                    copilotSessionId: "session-live",
                    updatedAt: new DateTimeOffset(2026, 3, 20, 11, 0, 0, TimeSpan.Zero))
            ]
        };
        var persistedSnapshot = new AppData
        {
            Chats =
            [
                CreateChat(
                    chatId,
                    title: "Recovered persisted",
                    copilotSessionId: null,
                    updatedAt: new DateTimeOffset(2026, 3, 20, 11, 5, 0, TimeSpan.Zero))
            ]
        };

        var merged = InvokeMergeChatIndexChanges(currentSnapshot, persistedSnapshot, [], []);

        var chat = Assert.Single(merged.Chats);
        Assert.Equal("Recovered persisted", chat.Title);
        Assert.Null(chat.CopilotSessionId);
        Assert.Equal(persistedSnapshot.Chats[0].UpdatedAt, chat.UpdatedAt);
    }

    [Fact]
    public void MergeChatIndexChanges_PreservesDirtyLocalChat_WhenItIsNewerThanPersisted()
    {
        var chatId = Guid.NewGuid();
        var currentSnapshot = new AppData
        {
            Chats =
            [
                CreateChat(
                    chatId,
                    title: "Recovered locally",
                    copilotSessionId: null,
                    updatedAt: new DateTimeOffset(2026, 3, 20, 11, 5, 0, TimeSpan.Zero),
                    skillIds: [Guid.NewGuid()],
                    mcpServers: ["new-mcp"],
                    lastModelUsed: "gpt-5.4",
                    lastReasoningEffortUsed: "high",
                    totalInputTokens: 100,
                    totalOutputTokens: 200,
                    contextCurrentTokens: 90,
                    hasExactContextUsage: true,
                    contextTokenLimit: 1_000,
                    planContent: "updated plan",
                    followUpSuggestions: ["Run code review", "Push changes"],
                    followUpSuggestionAssistantMessageId: chatId)
            ]
        };
        var persistedSnapshot = new AppData
        {
            Chats =
            [
                CreateChat(
                    chatId,
                    title: "Stale persisted",
                    copilotSessionId: "stale-session",
                    updatedAt: new DateTimeOffset(2026, 3, 20, 11, 0, 0, TimeSpan.Zero),
                    skillIds: [Guid.NewGuid()],
                    mcpServers: ["old-mcp"],
                    lastModelUsed: "claude-opus-4.6-1m",
                    lastReasoningEffortUsed: "low",
                    totalInputTokens: 10,
                    totalOutputTokens: 20,
                    planContent: "stale plan")
            ]
        };

        var merged = InvokeMergeChatIndexChanges(currentSnapshot, persistedSnapshot, [chatId], []);

        var chat = Assert.Single(merged.Chats);
        Assert.Equal("Recovered locally", chat.Title);
        Assert.Null(chat.CopilotSessionId);
        Assert.Equal(currentSnapshot.Chats[0].UpdatedAt, chat.UpdatedAt);
        Assert.Equal(currentSnapshot.Chats[0].ActiveSkillIds, chat.ActiveSkillIds);
        Assert.Equal(currentSnapshot.Chats[0].ActiveMcpServerNames, chat.ActiveMcpServerNames);
        Assert.Equal(currentSnapshot.Chats[0].HasExplicitMcpServerSelection, chat.HasExplicitMcpServerSelection);
        Assert.Equal("gpt-5.4", chat.LastModelUsed);
        Assert.Equal("high", chat.LastReasoningEffortUsed);
        Assert.Equal(100, chat.TotalInputTokens);
        Assert.Equal(200, chat.TotalOutputTokens);
        Assert.Equal(90, chat.ContextCurrentTokens);
        Assert.True(chat.HasExactContextUsage);
        Assert.Equal(1_000, chat.ContextTokenLimit);
        Assert.Equal("updated plan", chat.PlanContent);
        Assert.Equal(["Run code review", "Push changes"], chat.FollowUpSuggestions);
        Assert.Equal(chatId, chat.FollowUpSuggestionAssistantMessageId);
    }

    [Fact]
    public void MergeChatIndexChanges_KeepsNewerPersistedChat_WhenDirtyLocalChatIsOlder()
    {
        var chatId = Guid.NewGuid();
        var currentSnapshot = new AppData
        {
            Chats =
            [
                CreateChat(
                    chatId,
                    title: "Older local",
                    copilotSessionId: "stale-session",
                    updatedAt: new DateTimeOffset(2026, 3, 20, 11, 0, 0, TimeSpan.Zero),
                    totalInputTokens: 10,
                    totalOutputTokens: 20)
            ]
        };
        var persistedSnapshot = new AppData
        {
            Chats =
            [
                CreateChat(
                    chatId,
                    title: "Recovered persisted",
                    copilotSessionId: null,
                    updatedAt: new DateTimeOffset(2026, 3, 20, 11, 5, 0, TimeSpan.Zero),
                    totalInputTokens: 100,
                    totalOutputTokens: 200,
                    contextCurrentTokens: 80,
                    contextTokenLimit: 1_000)
            ]
        };

        var merged = InvokeMergeChatIndexChanges(currentSnapshot, persistedSnapshot, [chatId], []);

        var chat = Assert.Single(merged.Chats);
        Assert.Equal("Recovered persisted", chat.Title);
        Assert.Null(chat.CopilotSessionId);
        Assert.Equal(persistedSnapshot.Chats[0].UpdatedAt, chat.UpdatedAt);
        Assert.Equal(100, chat.TotalInputTokens);
        Assert.Equal(200, chat.TotalOutputTokens);
        Assert.Equal(80, chat.ContextCurrentTokens);
        Assert.Equal(1_000, chat.ContextTokenLimit);
    }

    [Fact]
    public void MergeChatIndexChanges_RemovesDeletedChats()
    {
        var chatId = Guid.NewGuid();
        var currentSnapshot = new AppData
        {
            Chats =
            [
                CreateChat(chatId, title: "Deleted locally", copilotSessionId: null, updatedAt: new DateTimeOffset(2026, 3, 20, 11, 5, 0, TimeSpan.Zero))
            ]
        };
        var persistedSnapshot = new AppData
        {
            Chats =
            [
                CreateChat(chatId, title: "Still on disk", copilotSessionId: "session-live", updatedAt: new DateTimeOffset(2026, 3, 20, 11, 0, 0, TimeSpan.Zero))
            ]
        };

        var merged = InvokeMergeChatIndexChanges(currentSnapshot, persistedSnapshot, [], [chatId]);

        Assert.Empty(merged.Chats);
    }

    [Fact]
    public void MergeChatIndexChanges_PreservesNewDirtyLocalChats()
    {
        var newChatId = Guid.NewGuid();
        var currentSnapshot = new AppData
        {
            Chats =
            [
                CreateChat(newChatId, title: "Brand new", copilotSessionId: "new-session", updatedAt: new DateTimeOffset(2026, 3, 20, 11, 5, 0, TimeSpan.Zero))
            ]
        };
        var persistedSnapshot = new AppData();

        var merged = InvokeMergeChatIndexChanges(currentSnapshot, persistedSnapshot, [newChatId], []);

        var chat = Assert.Single(merged.Chats);
        Assert.Equal(newChatId, chat.Id);
        Assert.Equal("Brand new", chat.Title);
    }

    [Fact]
    public void MergeChatIndexChanges_PreventsRecoveredShutdownFromBeingRevertedByStaleSnapshot()
    {
        var chatId = Guid.NewGuid();
        var staleCurrentSnapshot = new AppData
        {
            Chats =
            [
                CreateChat(
                    chatId,
                    title: "Anniversary chat",
                    copilotSessionId: "old-session",
                    updatedAt: new DateTimeOffset(2026, 3, 20, 13, 49, 39, TimeSpan.Zero),
                    totalInputTokens: 10,
                    totalOutputTokens: 20)
            ]
        };
        var recoveredPersistedSnapshot = new AppData
        {
            Chats =
            [
                CreateChat(
                    chatId,
                    title: "Anniversary chat",
                    copilotSessionId: null,
                    updatedAt: new DateTimeOffset(2026, 3, 20, 13, 49, 47, TimeSpan.Zero),
                    totalInputTokens: 100,
                    totalOutputTokens: 200)
            ]
        };

        var merged = InvokeMergeChatIndexChanges(staleCurrentSnapshot, recoveredPersistedSnapshot, [], []);

        var chat = Assert.Single(merged.Chats);
        Assert.Null(chat.CopilotSessionId);
        Assert.Equal(recoveredPersistedSnapshot.Chats[0].UpdatedAt, chat.UpdatedAt);
        Assert.Equal(100, chat.TotalInputTokens);
        Assert.Equal(200, chat.TotalOutputTokens);
    }

    [Fact]
    public void MergeChatIndexChanges_PreservesPersistedBackgroundJobs_WhenJobsWereNotChangedLocally()
    {
        var chatId = Guid.NewGuid();
        var persistedJob = CreateJob(chatId, "Persisted watcher");
        var currentSnapshot = new AppData
        {
            Chats = [CreateChat(chatId, "Chat", null, new DateTimeOffset(2026, 3, 20, 11, 0, 0, TimeSpan.Zero))]
        };
        var persistedSnapshot = new AppData
        {
            Chats = [CreateChat(chatId, "Chat", null, new DateTimeOffset(2026, 3, 20, 11, 0, 0, TimeSpan.Zero))],
            BackgroundJobs = [persistedJob]
        };

        var merged = InvokeMergeChatIndexChanges(currentSnapshot, persistedSnapshot, [], [], backgroundJobsDirty: false);

        var job = Assert.Single(merged.BackgroundJobs);
        Assert.Equal(persistedJob.Id, job.Id);
        Assert.Equal("Persisted watcher", job.Name);
    }

    [Fact]
    public void MergeChatIndexChanges_AllowsClearingBackgroundJobs_WhenJobsWereChangedLocally()
    {
        var chatId = Guid.NewGuid();
        var currentSnapshot = new AppData
        {
            Chats = [CreateChat(chatId, "Chat", null, new DateTimeOffset(2026, 3, 20, 11, 0, 0, TimeSpan.Zero))]
        };
        var persistedSnapshot = new AppData
        {
            Chats = [CreateChat(chatId, "Chat", null, new DateTimeOffset(2026, 3, 20, 11, 0, 0, TimeSpan.Zero))],
            BackgroundJobs = [CreateJob(chatId, "Deleted watcher")]
        };

        var merged = InvokeMergeChatIndexChanges(currentSnapshot, persistedSnapshot, [], [], backgroundJobsDirty: true);

        Assert.Empty(merged.BackgroundJobs);
    }

    private static Chat CreateChat(
        Guid id,
        string title,
        string? copilotSessionId,
        DateTimeOffset updatedAt,
        List<Guid>? skillIds = null,
        List<string>? mcpServers = null,
        string? lastModelUsed = null,
        string? lastReasoningEffortUsed = null,
        long totalInputTokens = 0,
        long totalOutputTokens = 0,
        long contextCurrentTokens = 0,
        bool hasExactContextUsage = false,
        long contextTokenLimit = 0,
        string? planContent = null,
        List<string>? followUpSuggestions = null,
        Guid? followUpSuggestionAssistantMessageId = null,
        bool isPinned = false)
    {
        return new Chat
        {
            Id = id,
            Title = title,
            CopilotSessionId = copilotSessionId,
            UpdatedAt = updatedAt,
            ActiveSkillIds = skillIds ?? [],
            ActiveMcpServerNames = mcpServers ?? [],
            HasExplicitMcpServerSelection = mcpServers is not null,
            LastModelUsed = lastModelUsed,
            LastReasoningEffortUsed = lastReasoningEffortUsed,
            TotalInputTokens = totalInputTokens,
            TotalOutputTokens = totalOutputTokens,
            ContextCurrentTokens = contextCurrentTokens,
            HasExactContextUsage = hasExactContextUsage,
            ContextTokenLimit = contextTokenLimit,
            PlanContent = planContent,
            FollowUpSuggestions = followUpSuggestions ?? [],
            FollowUpSuggestionAssistantMessageId = followUpSuggestionAssistantMessageId,
            IsPinned = isPinned
        };
    }

    private static BackgroundJob CreateJob(Guid chatId, string name)
    {
        return new BackgroundJob
        {
            Id = Guid.NewGuid(),
            ChatId = chatId,
            Name = name,
            Prompt = "Watch something.",
            TriggerType = BackgroundJobTriggerTypes.Time,
            ScheduleType = BackgroundJobScheduleTypes.Interval,
            IntervalMinutes = 60,
            IsEnabled = true,
            NextRunAt = new DateTimeOffset(2026, 3, 20, 12, 0, 0, TimeSpan.Zero)
        };
    }

    private static AppData InvokeCreateIndexSnapshot(AppData source)
    {
        var factoryType = typeof(DataStore).Assembly.GetType("Lumi.Services.AppDataSnapshotFactory")
            ?? throw new InvalidOperationException("AppDataSnapshotFactory type was not found.");
        var createMethod = factoryType.GetMethod(
            "CreateIndexSnapshot",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new InvalidOperationException("CreateIndexSnapshot method was not found.");

        // Chats are included unless the caller stores them elsewhere (the chat database).
        object?[] arguments = createMethod.GetParameters().Length == 2 ? [source, true] : [source];
        return (AppData)(createMethod.Invoke(null, arguments)
            ?? throw new InvalidOperationException("CreateIndexSnapshot returned null."));
    }

    [Fact]
    public void CreateIndexSnapshot_PreservesPhoneCompanionSettings()
    {
        // Regression: this snapshot is a hand-written field-by-field copy, so a new UserSettings
        // field that is not listed here is silently dropped on every save. Enabling phone access and
        // pairing a phone both appeared to work until the next launch, when Lumi came back with the
        // feature off and the device unpaired — and no error anywhere.
        var source = new AppData
        {
            Settings = new UserSettings
            {
                RemoteAccessEnabled = true,
                RemoteAccessPort = 47653,
                RemoteDevTunnelId = "lumi-0123456789abcdef0123456789abcdef",
                RemoteWebPushKey = "MIGHAgEAMBMGByqGSM49AgEGCCqGSM49AwEHBG0wawIBAQQg",
                RemotePairedDevices =
                [
                    new RemotePairedDevice
                    {
                        DeviceId = "device-1",
                        DeviceName = "Pixel 8 Pro",
                        Token = "abc123",
                        PairedAt = new DateTimeOffset(2026, 8, 1, 20, 0, 0, TimeSpan.Zero),
                        LastSeenAt = new DateTimeOffset(2026, 8, 1, 21, 0, 0, TimeSpan.Zero),
                        WebPush = new RemoteWebPushSubscription
                        {
                            Endpoint = "https://fcm.googleapis.com/fcm/send/abc:def",
                            P256dh = "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4",
                            Auth = "BTBZMqHH6r4Tts7J_aSIgg"
                        }
                    }
                ]
            }
        };

        var snapshot = InvokeCreateIndexSnapshot(source);

        Assert.True(snapshot.Settings.RemoteAccessEnabled);
        Assert.Equal(47653, snapshot.Settings.RemoteAccessPort);
        Assert.Equal(source.Settings.RemoteDevTunnelId, snapshot.Settings.RemoteDevTunnelId);
        Assert.Equal(source.Settings.RemoteWebPushKey, snapshot.Settings.RemoteWebPushKey);

        var device = Assert.Single(snapshot.Settings.RemotePairedDevices);
        Assert.Equal("device-1", device.DeviceId);
        Assert.Equal("Pixel 8 Pro", device.DeviceName);
        Assert.Equal("abc123", device.Token);
        Assert.Equal(source.Settings.RemotePairedDevices[0].PairedAt, device.PairedAt);
        Assert.Equal(source.Settings.RemotePairedDevices[0].LastSeenAt, device.LastSeenAt);
        Assert.Equal(source.Settings.RemotePairedDevices[0].WebPush, device.WebPush);

        // And it survives the trip through data.json.
        var reloaded = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(snapshot, AppDataJsonContext.Default.AppData),
            AppDataJsonContext.Default.AppData)!;
        Assert.Equal(source.Settings.RemoteWebPushKey, reloaded.Settings.RemoteWebPushKey);
        Assert.Equal(source.Settings.RemotePairedDevices[0].WebPush, reloaded.Settings.RemotePairedDevices[0].WebPush);
    }

    [Fact]
    public void CreateIndexSnapshot_DeepCopiesPairedDevices()
    {
        var source = new AppData
        {
            Settings = new UserSettings
            {
                RemotePairedDevices = [new RemotePairedDevice { DeviceId = "d1", DeviceName = "Phone" }]
            }
        };

        var snapshot = InvokeCreateIndexSnapshot(source);

        // Mutating the live settings after a save must not retroactively change the snapshot.
        source.Settings.RemotePairedDevices[0].DeviceName = "Renamed";
        source.Settings.RemotePairedDevices.Add(new RemotePairedDevice { DeviceId = "d2" });

        Assert.Equal("Phone", Assert.Single(snapshot.Settings.RemotePairedDevices).DeviceName);
    }

    [Fact]
    public void MergeChatIndexChanges_PreservesPersistedPairedDevices_WhenSecurityStateWasNotChangedLocally()
    {
        var current = new AppData
        {
            Settings = new UserSettings
            {
                RemoteAccessEnabled = true,
                RemoteAccessPort = 50000,
                RemoteAllowInsecureLan = true,
                RemoteWebPushKey = "stale-key",
                RemotePairedDevices = [new RemotePairedDevice { DeviceId = "stale", Token = "old" }]
            }
        };
        var persisted = new AppData
        {
            Settings = new UserSettings
            {
                RemoteAccessEnabled = false,
                RemoteAccessPort = 47653,
                RemoteAllowInsecureLan = false,
                RemoteWebPushKey = "persisted-key",
                RemotePairedDevices = [new RemotePairedDevice { DeviceId = "current", Token = "new" }]
            }
        };

        var merged = InvokeMergeChatIndexChanges(
            current,
            persisted,
            [],
            [],
            remotePairedDevicesDirty: false);

        Assert.Equal("current", Assert.Single(merged.Settings.RemotePairedDevices).DeviceId);
        Assert.False(merged.Settings.RemoteAccessEnabled);
        Assert.Equal(47653, merged.Settings.RemoteAccessPort);
        Assert.False(merged.Settings.RemoteAllowInsecureLan);
        Assert.Equal("persisted-key", merged.Settings.RemoteWebPushKey);
    }

    [Fact]
    public void MergeChatIndexChanges_PersistsExplicitPairedDeviceMutation()
    {
        var subscription = new RemoteWebPushSubscription
        {
            Endpoint = "https://web.push.apple.com/abc", P256dh = "key", Auth = "secret"
        };
        var current = new AppData
        {
            Settings = new UserSettings
            {
                RemoteAccessEnabled = true,
                RemoteAccessPort = 50000,
                RemoteAllowInsecureLan = true,
                RemoteWebPushKey = "new-key",
                RemotePairedDevices = [new RemotePairedDevice { DeviceId = "new", Token = "new", WebPush = subscription }]
            }
        };
        var persisted = new AppData
        {
            Settings = new UserSettings
            {
                RemotePairedDevices = [new RemotePairedDevice { DeviceId = "old", Token = "old" }]
            }
        };

        var merged = InvokeMergeChatIndexChanges(
            current,
            persisted,
            [],
            [],
            remotePairedDevicesDirty: true);

        var device = Assert.Single(merged.Settings.RemotePairedDevices);
        Assert.Equal("new", device.DeviceId);
        Assert.Equal(subscription, device.WebPush);
        Assert.Equal("new-key", merged.Settings.RemoteWebPushKey);
        Assert.True(merged.Settings.RemoteAccessEnabled);
        Assert.Equal(50000, merged.Settings.RemoteAccessPort);
        Assert.True(merged.Settings.RemoteAllowInsecureLan);
    }

    [Fact]
    public void CreateIndexSnapshot_DeepCopiesByokEndpointsAndModels()
    {
        var source = new AppData
        {
            Settings = new UserSettings
            {
                ByokEndpoints =
                [
                    new ByokEndpoint
                    {
                        Id = "ep1",
                        Name = "Endpoint 1",
                        ProviderType = "openai",
                        BaseUrl = "https://api.example.com/v1",
                        WireApi = "openai",
                        ApiKeyMode = ByokApiKeyMode.Stored,
                        ApiKeyEnvVar = "MY_KEY",
                        ApiKey = "secret",
                    }
                ],
                ByokModels =
                [
                    new ByokModel
                    {
                        Id = "mod1",
                        EndpointId = "ep1",
                        ModelId = "gpt-4o",
                        DisplayName = "My GPT",
                        IsEnabled = true,
                    }
                ],
            }
        };

        var snapshot = InvokeCreateIndexSnapshot(source);

        Assert.Single(snapshot.Settings.ByokEndpoints);
        Assert.Single(snapshot.Settings.ByokModels);
        var snapEp = snapshot.Settings.ByokEndpoints[0];
        var snapMod = snapshot.Settings.ByokModels[0];
        Assert.Equal("ep1", snapEp.Id);
        Assert.Equal("Endpoint 1", snapEp.Name);
        Assert.Equal("secret", snapEp.ApiKey);
        Assert.Equal(ByokApiKeyMode.Stored, snapEp.ApiKeyMode);
        Assert.Equal("mod1", snapMod.Id);
        Assert.Equal("ep1", snapMod.EndpointId);
        Assert.Equal("gpt-4o", snapMod.ModelId);
        Assert.Equal("My GPT", snapMod.DisplayName);

        // Mutating the snapshot must not affect the source.
        snapEp.Name = "Mutated";
        snapMod.DisplayName = "Mutated";
        Assert.Equal("Endpoint 1", source.Settings.ByokEndpoints[0].Name);
        Assert.Equal("My GPT", source.Settings.ByokModels[0].DisplayName);
    }

    [Fact]
    public void AppDataJsonContext_SerializesByokCollections()
    {
        var data = new AppData
        {
            Settings = new UserSettings
            {
                ByokEndpoints =
                [
                    new ByokEndpoint
                    {
                        Id = "ep1",
                        Name = "Endpoint 1",
                        ProviderType = "openai",
                        BaseUrl = "https://api.example.com/v1",
                        WireApi = "openai",
                    }
                ],
                ByokModels =
                [
                    new ByokModel
                    {
                        Id = "mod1",
                        EndpointId = "ep1",
                        ModelId = "gpt-4o",
                        DisplayName = "My GPT",
                    }
                ],
            }
        };

        var json = JsonSerializer.Serialize(data, AppDataJsonContext.Default.AppData);
        using var document = JsonDocument.Parse(json);

        var endpoints = document.RootElement
            .GetProperty("settings")
            .GetProperty("byokEndpoints");
        Assert.Equal(1, endpoints.GetArrayLength());
        Assert.Equal("ep1", endpoints[0].GetProperty("id").GetString());
        Assert.Equal("openai", endpoints[0].GetProperty("providerType").GetString());

        var models = document.RootElement
            .GetProperty("settings")
            .GetProperty("byokModels");
        Assert.Equal(1, models.GetArrayLength());
        Assert.Equal("mod1", models[0].GetProperty("id").GetString());
        Assert.Equal("gpt-4o", models[0].GetProperty("modelId").GetString());
    }

    private static AppData InvokeMergeChatIndexChanges(
        AppData currentSnapshot,
        AppData persistedSnapshot,
        IReadOnlyCollection<Guid> dirtyChatIds,
        IReadOnlyCollection<Guid> deletedChatIds,
        bool backgroundJobsDirty = false,
        bool remotePairedDevicesDirty = false)
    {
        var factoryType = typeof(DataStore).Assembly.GetType("Lumi.Services.AppDataSnapshotFactory")
            ?? throw new InvalidOperationException("AppDataSnapshotFactory type was not found.");
        var mergeMethod = factoryType.GetMethod(
            "MergeChatIndexChanges",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new InvalidOperationException("MergeChatIndexChanges method was not found.");
        return (AppData)(mergeMethod.Invoke(
            null,
            [
                currentSnapshot,
                persistedSnapshot,
                new HashSet<Guid>(dirtyChatIds),
                new HashSet<Guid>(deletedChatIds),
                backgroundJobsDirty,
                remotePairedDevicesDirty
            ])
            ?? throw new InvalidOperationException("MergeChatIndexChanges returned null."));
    }
}
