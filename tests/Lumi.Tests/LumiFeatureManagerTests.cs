using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Lumi.Models;
using Lumi.Services;
using Xunit;

namespace Lumi.Tests;

public sealed class LumiFeatureManagerTests
{
    [Fact]
    public void UpdateMcp_RedactedPlaceholderKeepsTheSavedCredential()
    {
        var server = new McpServer
        {
            Name = "GitHub",
            Command = "npx",
            Env = new() { ["GITHUB_TOKEN"] = "saved-credential", ["LOG_LEVEL"] = "info" },
        };
        var data = new AppData { McpServers = [server] };
        var manager = new LumiFeatureManager(new DataStore(data));

        var updated = manager.ManageMcps(
            "update",
            identifier: "GitHub",
            envEntries: ["github_token=[REDACTED]", "LOG_LEVEL=debug", "NODE_OPTIONS=--max-old-space-size=4096"]);

        Assert.True(updated.DataChanged);
        // Kept under its saved name: environment variable names are case-sensitive on Linux and macOS.
        Assert.Equal("saved-credential", server.Env["GITHUB_TOKEN"]);
        Assert.DoesNotContain("github_token", server.Env.Keys);
        Assert.Equal("debug", server.Env["LOG_LEVEL"]);
        Assert.Equal("--max-old-space-size=4096", server.Env["NODE_OPTIONS"]);

        var rejected = manager.ManageMcps("update", identifier: "GitHub", envEntries: ["MISSING_KEY=<REDACTED>"]);

        Assert.False(rejected.DataChanged);
        Assert.Contains("MISSING_KEY", rejected.Message, StringComparison.Ordinal);
        Assert.Equal("saved-credential", server.Env["GITHUB_TOKEN"]);
    }

    [Fact]
    public void UpdateMcp_RefusesAPlaceholderThatWouldReplaceASavedValue()
    {
        var server = new McpServer
        {
            Name = "Docs",
            Command = "npx",
            Args = ["-y", "docs-mcp", "--token", "saved-argument-credential"],
            Env = new() { ["API_KEY"] = "saved-credential" },
        };
        var manager = new LumiFeatureManager(new DataStore(new AppData { McpServers = [server] }));

        foreach (var update in new[]
                 {
                     manager.ManageMcps("update", identifier: "Docs", args: ["-y", "docs-mcp@2", "--token", "<REDACTED>"]),
                     manager.ManageMcps("update", identifier: "Docs", envEntries: ["API_KEY=Bearer [REDACTED]"]),
                 })
        {
            Assert.False(update.DataChanged);
            Assert.Contains("placeholder", update.Message, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(["-y", "docs-mcp", "--token", "saved-argument-credential"], server.Args);
        Assert.Equal("saved-credential", server.Env["API_KEY"]);
    }

    [Fact]
    public void SkillResults_IdentifyOnlyTheCreatedUpdatedOrListedSkills()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var store = new DataStore(new AppData(), dir);
            var manager = new LumiFeatureManager(store);
            var created = manager.ManageSkills("create", name: "Review skill", content: "Instructions");
            var skill = Assert.Single(store.SkillLibrary.List());
            Assert.Equal([skill.Name], created.SkillNames);

            var updated = manager.ManageSkills("update", identifier: "Review skill", description: "Updated");
            Assert.Equal([skill.Name], updated.SkillNames);

            store.SkillLibrary.Create(new SkillDraft("Other", "", "Other instructions"));
            var listed = manager.ManageSkills("list", query: "Review skill");
            Assert.False(listed.DataChanged);
            Assert.Equal([skill.Name], listed.SkillNames);
            Assert.Empty(manager.ManageSkills("list", query: "missing").SkillNames!);
            Assert.Null(manager.ManageSkills("update", identifier: "missing", description: "None").SkillNames);
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageJobs_CreateScriptJob_CreatesOneShotWakeJob()
    {
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Watch chat"
        };
        var data = new AppData();
        data.Chats.Add(chat);
        var store = new DataStore(data);
        var manager = new LumiFeatureManager(store);

        var result = manager.ManageJobs(
            "create",
            name: "Watch price",
            prompt: "Wake me when the price drops.",
            triggerType: BackgroundJobTriggerTypes.Script,
            scriptContent: "Write-Output price-dropped",
            defaultChatId: chat.Id);
        Assert.True(result.DataChanged);
        Assert.True(result.BackgroundJobsChanged);
        var job = Assert.Single(data.BackgroundJobs);
        Assert.Equal(chat.Id, job.ChatId);
        Assert.Equal(BackgroundJobTriggerTypes.Script, job.TriggerType);
        Assert.True(job.IsTemporary);
        Assert.True(job.IsEnabled);
        Assert.NotNull(job.NextRunAt);
    }

    [Fact]
    public void ManageJobs_CreateIntervalTimeJob_CanBeOngoing()
    {
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Daily plan"
        };
        var data = new AppData();
        data.Chats.Add(chat);
        var store = new DataStore(data);
        var manager = new LumiFeatureManager(store);

        var result = manager.ManageJobs(
            "create",
            name: "Daily plan",
            prompt: "Summarize my day.",
            triggerType: BackgroundJobTriggerTypes.Time,
            scheduleType: BackgroundJobScheduleTypes.Interval,
            intervalMinutes: 60,
            isTemporary: false,
            defaultChatId: chat.Id);
        Assert.True(result.DataChanged);
        Assert.True(result.BackgroundJobsChanged);
        var job = Assert.Single(data.BackgroundJobs);
        Assert.Equal(BackgroundJobTriggerTypes.Time, job.TriggerType);
        Assert.Equal(BackgroundJobScheduleTypes.Interval, job.ScheduleType);
        Assert.False(job.IsTemporary);
        Assert.True(job.IsEnabled);
        Assert.NotNull(job.NextRunAt);
    }

    [Fact]
    public void ManageJobs_CreateChatEventJob_DefaultsToIdleAndUsesSeparateSourceChat()
    {
        var leadChat = new Chat { Title = "Lead" };
        var workerChat = new Chat { Title = "Worker" };
        var data = new AppData { Chats = [leadChat, workerChat] };
        var manager = new LumiFeatureManager(new DataStore(data));

        var result = manager.ManageJobs(
            "create",
            name: "Worker finished",
            prompt: "Review the worker result.",
            triggerType: BackgroundJobTriggerTypes.ChatEvent,
            defaultChatId: leadChat.Id,
            sourceChatIdentifier: workerChat.Id.ToString());

        Assert.True(result.DataChanged);
        var job = Assert.Single(data.BackgroundJobs);
        Assert.Equal(leadChat.Id, job.ChatId);
        Assert.Equal(workerChat.Id, job.SourceChatId);
        Assert.Equal([ChatLifecycleEventTypes.Idle], job.ChatEventTypes);
        Assert.Null(job.NextRunAt);
        Assert.False(job.IsTemporary);
    }

    [Fact]
    public void ManageJobs_CreateChatEventJob_RejectsSelfSubscription()
    {
        var chat = new Chat { Title = "Lead" };
        var data = new AppData { Chats = [chat] };
        var manager = new LumiFeatureManager(new DataStore(data));

        var result = manager.ManageJobs(
            "create",
            name: "Loop",
            prompt: "Wake yourself.",
            triggerType: BackgroundJobTriggerTypes.ChatEvent,
            defaultChatId: chat.Id,
            sourceChatIdentifier: chat.Id.ToString());

        Assert.False(result.DataChanged);
        Assert.Contains("different chat", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(data.BackgroundJobs);
    }

    [Fact]
    public void ManageJobs_CreateChatEventJob_NormalizesMultipleFilters()
    {
        var leadChat = new Chat { Title = "Lead" };
        var workerChat = new Chat { Title = "Worker" };
        var data = new AppData { Chats = [leadChat, workerChat] };
        var manager = new LumiFeatureManager(new DataStore(data));

        var result = manager.ManageJobs(
            "create",
            name: "Worker activity",
            prompt: "Track worker progress.",
            triggerType: "event",
            defaultChatId: leadChat.Id,
            sourceChatIdentifier: workerChat.Title,
            chatEventTypes: ["turn_started", "turn-ended", "error"]);

        Assert.True(result.DataChanged);
        Assert.Equal(
            [ChatLifecycleEventTypes.TurnStart, ChatLifecycleEventTypes.TurnEnd, ChatLifecycleEventTypes.Error],
            Assert.Single(data.BackgroundJobs).ChatEventTypes);
    }

    [Fact]
    public void ManageJobs_CreateChatEventJob_RejectsReciprocalCycle()
    {
        var firstChat = new Chat { Title = "First" };
        var secondChat = new Chat { Title = "Second" };
        var data = new AppData { Chats = [firstChat, secondChat] };
        var manager = new LumiFeatureManager(new DataStore(data));

        var first = manager.ManageJobs(
            "create",
            name: "First wakes second",
            prompt: "Continue in second.",
            chatIdentifier: secondChat.Id.ToString(),
            triggerType: BackgroundJobTriggerTypes.ChatEvent,
            sourceChatIdentifier: firstChat.Id.ToString());
        var second = manager.ManageJobs(
            "create",
            name: "Second wakes first",
            prompt: "Continue in first.",
            chatIdentifier: firstChat.Id.ToString(),
            triggerType: BackgroundJobTriggerTypes.ChatEvent,
            sourceChatIdentifier: secondChat.Id.ToString());

        Assert.True(first.DataChanged);
        Assert.False(second.DataChanged);
        Assert.Contains("cycle", second.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(data.BackgroundJobs);
    }

    [Fact]
    public void ManageJobs_FailedUpdate_DoesNotMutateExistingChatEventJob()
    {
        var leadChat = new Chat { Title = "Lead" };
        var workerChat = new Chat { Title = "Worker" };
        var job = new BackgroundJob
        {
            Name = "Worker completion",
            Prompt = "Review the worker result.",
            ChatId = leadChat.Id,
            SourceChatId = workerChat.Id,
            TriggerType = BackgroundJobTriggerTypes.ChatEvent,
            ChatEventTypes = [ChatLifecycleEventTypes.Idle],
            IsEnabled = true
        };
        var data = new AppData
        {
            Chats = [leadChat, workerChat],
            BackgroundJobs = [job]
        };
        var manager = new LumiFeatureManager(new DataStore(data));

        var result = manager.ManageJobs(
            "update",
            identifier: job.Name,
            name: "Mutated name",
            triggerType: BackgroundJobTriggerTypes.Time,
            scheduleType: BackgroundJobScheduleTypes.Cron,
            cronExpression: "invalid cron");

        Assert.False(result.DataChanged);
        Assert.Equal("Worker completion", job.Name);
        Assert.Equal(BackgroundJobTriggerTypes.ChatEvent, job.TriggerType);
        Assert.Equal(workerChat.Id, job.SourceChatId);
        Assert.Equal([ChatLifecycleEventTypes.Idle], job.ChatEventTypes);
        Assert.True(job.IsEnabled);
    }

    [Fact]
    public void ManageSkills_Delete_RemovesLinkedReferences()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var data = new AppData();
            var store = new DataStore(data, dir);
            var skill = store.SkillLibrary.Create(new SkillDraft("Conversation Skill", "Created from a chat", "# Skill"));
            var agent = new LumiAgent
            {
                Id = Guid.NewGuid(),
                Name = "Skillful Lumi",
                SkillNames = [skill.Name, "external-skill"]
            };
            var chat = new Chat
            {
                Id = Guid.NewGuid(),
                Title = "Skill Chat",
                ActiveSkillNames = [skill.Name.ToUpperInvariant()]
            };
            data.Agents.Add(agent);
            data.Chats.Add(chat);
            var manager = new LumiFeatureManager(store);

            var result = manager.ManageSkills("delete", identifier: "Conversation Skill");

            Assert.True(result.DataChanged);
            Assert.True(result.SyncSkillFiles);
            Assert.Empty(store.SkillLibrary.List());
            Assert.False(Directory.Exists(skill.FolderPath));
            Assert.Equal(["external-skill"], agent.SkillNames);
            Assert.Empty(chat.ActiveSkillNames);
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageLumis_Delete_ClearsChatAssignments()
    {
        var agent = new LumiAgent
        {
            Id = Guid.NewGuid(),
            Name = "Daily Planner"
        };
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Agent Chat",
            AgentId = agent.Id
        };

        var data = new AppData();
        data.Agents.Add(agent);
        data.Chats.Add(chat);

        var store = new DataStore(data);
        var manager = new LumiFeatureManager(store);

        var result = manager.ManageLumis("delete", identifier: agent.Name);

        Assert.True(result.DataChanged);
        Assert.Empty(data.Agents);
        Assert.Null(chat.AgentId);
    }

    [Fact]
    public void ManageProjects_Delete_ClearsChatAssignments()
    {
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = "Cleanup Project"
        };
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Project Chat",
            ProjectId = project.Id
        };

        var data = new AppData();
        data.Projects.Add(project);
        data.Chats.Add(chat);

        var store = new DataStore(data);
        var manager = new LumiFeatureManager(store);

        var result = manager.ManageProjects("delete", identifier: project.Name);

        Assert.True(result.DataChanged);
        Assert.Empty(data.Projects);
        Assert.Null(chat.ProjectId);
    }

    [Fact]
    public void ManageProjects_Create_SavesAdditionalContextDirectories()
    {
        var data = new AppData();
        var store = new DataStore(data);
        var manager = new LumiFeatureManager(store);

        var result = manager.ManageProjects(
            "create",
            name: "Multi folder project",
            workingDirectory: @"C:\Repo",
            additionalContextDirectories: [@"C:\SharedSkills", @"C:\SharedSkills", @"D:\McpConfigs"]);

        Assert.True(result.DataChanged);
        var project = Assert.Single(data.Projects);
        Assert.Equal([@"C:\SharedSkills", @"D:\McpConfigs"], project.AdditionalContextDirectories);
    }

    [Fact]
    public void ManageProjects_Update_CanClearAdditionalContextDirectories()
    {
        var project = new Project
        {
            Name = "Multi folder project",
            AdditionalContextDirectories = [@"C:\SharedSkills"]
        };
        var data = new AppData();
        data.Projects.Add(project);
        var store = new DataStore(data);
        var manager = new LumiFeatureManager(store);

        var result = manager.ManageProjects(
            "update",
            identifier: project.Name,
            clearAdditionalContextDirectories: true);

        Assert.True(result.DataChanged);
        Assert.Empty(project.AdditionalContextDirectories);
    }

    [Fact]
    public void ManageMcps_Update_RenamesChatSelections()
    {
        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            Name = "filesystem",
            ServerType = "local",
            Command = "npx.cmd",
            Args = ["-y", "@modelcontextprotocol/server-filesystem"]
        };
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "MCP Chat",
            ActiveMcpServerNames = ["filesystem"]
        };

        var data = new AppData();
        data.McpServers.Add(server);
        data.Chats.Add(chat);

        var store = new DataStore(data);
        var manager = new LumiFeatureManager(store);

        var result = manager.ManageMcps("update", identifier: server.Name, name: "local-filesystem");

        Assert.True(result.DataChanged);
        Assert.True(result.McpCatalogChanged);
        Assert.Equal("filesystem", result.RenamedMcpOldName);
        Assert.Equal("local-filesystem", result.RenamedMcpNewName);
        Assert.Equal("local-filesystem", server.Name);
        Assert.Equal(["local-filesystem"], chat.ActiveMcpServerNames);
    }

    [Fact]
    public void ManageMcps_Delete_RemovesLinkedReferences()
    {
        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            Name = "filesystem",
            ServerType = "local",
            Command = "npx.cmd",
            Args = ["-y", "@modelcontextprotocol/server-filesystem"]
        };
        var agent = new LumiAgent
        {
            Id = Guid.NewGuid(),
            Name = "Mcp Lumi",
            McpServerIds = [server.Id]
        };
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "MCP Chat",
            ActiveMcpServerNames = ["filesystem"]
        };

        var data = new AppData();
        data.McpServers.Add(server);
        data.Agents.Add(agent);
        data.Chats.Add(chat);

        var store = new DataStore(data);
        var manager = new LumiFeatureManager(store);

        var result = manager.ManageMcps("delete", identifier: server.Name);

        Assert.True(result.DataChanged);
        Assert.True(result.McpCatalogChanged);
        Assert.Equal("filesystem", result.DeletedMcpName);
        Assert.Empty(data.McpServers);
        Assert.Empty(agent.McpServerIds);
        Assert.Empty(chat.ActiveMcpServerNames);
    }

    // ---- Surgical skill editing ----

    private static string NewTempSkillsDir()
        => Path.Combine(Path.GetTempPath(), "LumiSkillTests", Guid.NewGuid().ToString("N"));

    private static (DataStore Store, LumiFeatureManager Manager, Skill Skill) NewSkillStore(
        string skillsDir, string content, bool builtIn = false, string name = "Test Skill")
    {
        var store = new DataStore(new AppData(), skillsDir);
        var skill = store.SkillLibrary.Create(new SkillDraft(name, "desc", content, IsBuiltIn: builtIn));
        return (store, new LumiFeatureManager(store), skill);
    }

    private static string Body(DataStore store, Skill skill) => store.SkillLibrary.ReadInstructions(skill.Name)!;

    private static Skill Reload(DataStore store, Skill skill) => store.SkillLibrary.Find(skill.Name)!;

    private static void CleanupDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch { /* best-effort */ }
    }

    [Fact]
    public void ManageSkills_Patch_UniqueMatch_ReplacesOnlyThatOccurrence()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "# Title\n\nalpha beta gamma\n\ndelta");
            var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "patch",
                editOldString: "beta", editNewString: "BETA");

            Assert.True(result.DataChanged);
            Assert.Equal("# Title\n\nalpha BETA gamma\n\ndelta", Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Patch_ZeroMatch_Fails()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "alpha beta gamma");
            var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "patch",
                editOldString: "missing", editNewString: "x");

            Assert.False(result.DataChanged);
            Assert.Contains("not found", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("alpha beta gamma", Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Patch_MultiMatch_Fails()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "aa aa aa");
            var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "patch",
                editOldString: "aa", editNewString: "bb");

            Assert.False(result.DataChanged);
            Assert.Contains("matched 3 times", result.Message);
            Assert.Contains("unique", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("aa aa aa", Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Append_AddsWithNewlineSeparator()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "line one");
            var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "append",
                editNewString: "line two");

            Assert.True(result.DataChanged);
            Assert.Equal("line one\nline two", Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Prepend_AddsWithNewlineSeparator()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "body");
            var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "prepend",
                editNewString: "header");

            Assert.True(result.DataChanged);
            Assert.Equal("header\nbody", Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_ReplaceSection_ReplacesBlockAndLeavesSiblingsIntact()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var content = "# Skill\n\n## Alpha\nalpha body\n\n## Beta\nbeta body\n\n## Gamma\ngamma body";
            var (store, manager, skill) = NewSkillStore(dir, content);
            var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "replaceSection",
                editOldString: "## Beta", editNewString: "## Beta\nreplaced beta");

            Assert.True(result.DataChanged);
            Assert.Equal(
                "# Skill\n\n## Alpha\nalpha body\n\n## Beta\nreplaced beta\n## Gamma\ngamma body",
                Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_ReplaceSection_MissingHeading_Fails()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "# Skill\n\n## Alpha\nbody");
            var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "replaceSection",
                editOldString: "## Missing", editNewString: "## Missing\nnew");

            Assert.False(result.DataChanged);
            Assert.Contains("not found", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("# Skill\n\n## Alpha\nbody", Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_ReplaceFullContent_StillWorks()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "old body");
            var result = manager.ManageSkills("update", identifier: skill.Name, content: "brand new body");

            Assert.True(result.DataChanged);
            Assert.Equal("brand new body", Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_ReplaceWithEmptyContent_Fails()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "old body");
            var result = manager.ManageSkills("update", identifier: skill.Name, content: "   ");

            Assert.False(result.DataChanged);
            Assert.Contains("cannot be empty", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("old body", Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Create_WritesFolderAndReportsItsPath()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var store = new DataStore(new AppData(), dir);
            var manager = new LumiFeatureManager(store);

            var result = manager.ManageSkills("create", name: "Release Notes", description: "Writes notes",
                content: "# Release notes\n\nSteps", iconGlyph: "📝");

            Assert.True(result.DataChanged);
            Assert.True(result.SyncSkillFiles);
            var skill = Assert.Single(store.SkillLibrary.List());
            Assert.Equal([skill.Name], result.SkillNames);
            Assert.Equal("Release Notes", skill.DisplayName);
            Assert.Equal("Writes notes", skill.Description);
            Assert.Equal("📝", skill.IconGlyph);
            Assert.Equal(Path.Combine(dir, skill.Name), skill.FolderPath, ignoreCase: true);
            Assert.Contains(skill.FolderPath, result.Message);
            Assert.Equal("# Release notes\n\nSteps", Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Create_DuplicateDisplayNameOrName_Fails()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "one", name: "Code Review");

            var byDisplayName = manager.ManageSkills("create", name: "code review", content: "two");
            var byName = manager.ManageSkills("create", name: skill.Name, content: "two");

            Assert.False(byDisplayName.DataChanged);
            Assert.False(byName.DataChanged);
            Assert.Single(store.SkillLibrary.List());
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Create_Oversize_WarnsAbove12Kb()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var store = new DataStore(new AppData(), dir);
            var manager = new LumiFeatureManager(store);

            var result = manager.ManageSkills("create", name: "Big Skill", content: new string('a', 13_000));

            Assert.True(result.DataChanged);
            Assert.NotNull(result.SkillContentBytes);
            Assert.True(result.SkillContentBytes > 12_288);
            Assert.Contains("⚠", result.Message);
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Create_BelowThreshold_NoOversizeWarning()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var store = new DataStore(new AppData(), dir);
            var manager = new LumiFeatureManager(store);

            var result = manager.ManageSkills("create", name: "Small Skill", content: "a short body");

            Assert.True(result.DataChanged);
            Assert.True(result.SkillContentBytes < 12_288);
            Assert.DoesNotContain("⚠", result.Message);
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Update_CreatesBackupBeforeOverwrite()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "original body");
            var priorFile = File.ReadAllText(skill.FilePath);
            var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "append",
                editNewString: "added");

            Assert.True(result.DataChanged);
            Assert.Equal("original body\nadded", Body(store, skill));

            var backups = Directory.GetFiles(store.SkillLibrary.BackupsDirectory, $"{skill.Name}-*.md");
            Assert.Single(backups);
            // The backup is the whole prior SKILL.md, byte-clean (no UTF-8 BOM).
            Assert.Equal(Encoding.UTF8.GetBytes(priorFile), File.ReadAllBytes(backups[0]));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Backup_PrunesToTen()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "v0");
            for (var i = 1; i <= 12; i++)
            {
                var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "append",
                    editNewString: "line" + i);
                Assert.True(result.DataChanged);
            }

            var backups = Directory.GetFiles(store.SkillLibrary.BackupsDirectory, $"{skill.Name}-*.md");
            Assert.Equal(10, backups.Length);
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_HandEditedSkillFile_IsWhatUpdateAndListSee()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "old body");
            File.WriteAllText(skill.FilePath,
                $"---\nname: {skill.Name}\ndescription: Edited on disk\n---\n\nfresh body from disk");

            Assert.Contains("Edited on disk", manager.ManageSkills("list").Message);

            var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "append",
                editNewString: "more");

            Assert.True(result.DataChanged);
            Assert.Equal("fresh body from disk\nmore", Body(store, skill));
            Assert.Equal("Edited on disk", Reload(store, skill).Description);
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Import_IsANoOpThatReloadsSessions()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "old body");
            var raised = 0;
            store.SkillLibrary.Changed += () => raised++;

            var result = manager.ManageSkills("import", identifier: skill.Name);

            // Callers only act on results that report a change, and the session reload is that action.
            Assert.True(result.DataChanged);
            Assert.True(result.SyncSkillFiles);
            Assert.Equal([skill.Name], result.SkillNames);
            Assert.Contains(dir, result.Message);
            Assert.Equal(1, raised);
            Assert.Equal("old body", Body(store, skill));
            Assert.Single(store.SkillLibrary.List());
            Assert.False(manager.ManageSkills("import", identifier: "missing").SyncSkillFiles);
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Mutation_SkillFileHoldsTheBody()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "initial");
            manager.ManageSkills("update", identifier: skill.Name, updateMode: "patch",
                editOldString: "initial", editNewString: "# Header\n\npatched body text");

            var file = File.ReadAllText(skill.FilePath);
            Assert.StartsWith("---\n", file, StringComparison.Ordinal);
            Assert.EndsWith("# Header\n\npatched body text", file, StringComparison.Ordinal);
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Update_VerificationPayloadMatchesSavedContent()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "abc");
            var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "append",
                editNewString: "def");

            var saved = Body(store, skill);
            var expectedBytes = Encoding.UTF8.GetByteCount(saved);
            var expectedHash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(saved)), 0, 4).ToLowerInvariant();

            Assert.Equal("abc\ndef", saved);
            Assert.Equal(expectedBytes, result.SkillContentBytes);
            Assert.Equal(expectedHash, result.SkillContentHash);
            Assert.Contains("sha256:" + expectedHash, result.Message);
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Patch_BuiltInSkill_Persists()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "builtin body", builtIn: true);
            var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "patch",
                editOldString: "builtin", editNewString: "BUILTIN");

            Assert.True(result.DataChanged);
            Assert.Equal("BUILTIN body", Body(store, skill));
            Assert.True(Reload(store, skill).IsBuiltIn);
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_RenameAndPatch_ChangesDisplayNameButKeepsTheFolder()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "aaa TARGET bbb", name: "Old Name");

            var result = manager.ManageSkills("update", identifier: "Old Name", name: "New Name",
                updateMode: "patch", editOldString: "TARGET", editNewString: "DONE");

            Assert.True(result.DataChanged);
            var updated = Assert.Single(store.SkillLibrary.List());
            Assert.Equal(skill.Name, updated.Name);
            Assert.Equal(skill.FolderPath, updated.FolderPath);
            Assert.Equal("New Name", updated.DisplayName);
            Assert.Equal("aaa DONE bbb", Body(store, skill));
            Assert.Equal([skill.Name], result.SkillNames);
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Create_WithPatchMode_Fails()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var store = new DataStore(new AppData(), dir);
            var manager = new LumiFeatureManager(store);

            var result = manager.ManageSkills("create", name: "New", content: "body", updateMode: "patch",
                editOldString: "x", editNewString: "y");

            Assert.False(result.DataChanged);
            Assert.Contains("existing skill", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(store.SkillLibrary.List());
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_RenameThenFailedPatch_LeavesSkillUnchanged()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "original body", name: "Old Skill");

            var result = manager.ManageSkills("update", identifier: "Old Skill", name: "New Skill",
                updateMode: "patch", editOldString: "missing", editNewString: "replacement");

            Assert.False(result.DataChanged);
            Assert.Contains("not found", result.Message, StringComparison.OrdinalIgnoreCase);
            // The failed content edit must not leave a half-applied rename behind.
            Assert.Equal("Old Skill", Reload(store, skill).DisplayName);
            Assert.Equal("original body", Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_ReplaceSection_DuplicateHeading_Fails()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var content = "# Skill\n\n## Steps\nfirst\n\n## Steps\nsecond";
            var (store, manager, skill) = NewSkillStore(dir, content);

            var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "replaceSection",
                editOldString: "## Steps", editNewString: "## Steps\nreplaced");

            Assert.False(result.DataChanged);
            Assert.Contains("matched 2 times", result.Message);
            Assert.Equal(content, Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Update_RenameToAnotherSkillsLabel_Fails()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, existing) = NewSkillStore(dir, "one", name: "Code Review");
            var target = store.SkillLibrary.Create(new SkillDraft("Other", "d", "two"));

            var byDisplayName = manager.ManageSkills("update", identifier: target.Name, name: "CODE REVIEW");
            var byName = manager.ManageSkills("update", identifier: target.Name, name: existing.Name);

            Assert.False(byDisplayName.DataChanged);
            Assert.False(byName.DataChanged);
            Assert.Equal("Other", Reload(store, target).DisplayName);
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Update_AmbiguousDisplayName_AsksForTheName()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, first) = NewSkillStore(dir, "one", name: "Meeting Notes");
            var second = store.SkillLibrary.Create(new SkillDraft("Meeting Notes", "d", "two"));

            // Not a skill name (that would be meeting-notes), so it can only match display names.
            var result = manager.ManageSkills("update", identifier: "meeting notes", content: "changed");

            Assert.False(result.DataChanged);
            Assert.Contains(first.Name, result.Message);
            Assert.Contains(second.Name, result.Message);
            Assert.Equal("one", Body(store, first));
            Assert.Equal("two", Body(store, second));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Update_NameWithLineBreak_Fails()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "body", name: "Clean Name");

            var result = manager.ManageSkills("update", identifier: skill.Name, name: "Bad\nName");

            Assert.False(result.DataChanged);
            Assert.Contains("line breaks", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("Clean Name", Reload(store, skill).DisplayName);
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_RenameThenBackupFailure_LeavesSkillUnchanged()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "original body", name: "Old Skill");

            // A file where the .backups directory must be makes the backup fail before anything is written.
            File.WriteAllText(store.SkillLibrary.BackupsDirectory, "not a directory");

            var result = manager.ManageSkills("update", identifier: "Old Skill", name: "New Skill",
                content: "replacement body");

            Assert.False(result.DataChanged);
            Assert.Contains("nothing was changed", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("Old Skill", Reload(store, skill).DisplayName);
            Assert.Equal("original body", Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_Patch_OverlappingMatch_Fails()
    {
        var dir = NewTempSkillsDir();
        try
        {
            // "aa" occurs at index 0 and 1 in "aaa" — overlapping, hence ambiguous, not unique.
            var (store, manager, skill) = NewSkillStore(dir, "aaa");
            var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "patch",
                editOldString: "aa", editNewString: "X");

            Assert.False(result.DataChanged);
            Assert.Contains("matched 2 times", result.Message);
            Assert.Equal("aaa", Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_ReplaceSection_IgnoresHeadingInsideFencedCode()
    {
        var dir = NewTempSkillsDir();
        try
        {
            // The "## Beta" inside the fenced code block must not be treated as a section boundary,
            // so replacing "## Alpha" must consume the fenced sample and stop at the real "## Gamma".
            var content = "# Skill\n\n## Alpha\nalpha body\n\n```md\n## Beta\nfenced sample\n```\n\n## Gamma\ngamma body";
            var (store, manager, skill) = NewSkillStore(dir, content);
            var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "replaceSection",
                editOldString: "## Alpha", editNewString: "## Alpha\nreplaced alpha");

            Assert.True(result.DataChanged);
            Assert.Equal("# Skill\n\n## Alpha\nreplaced alpha\n## Gamma\ngamma body", Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_ReplaceSection_DoesNotTreatFourSpaceIndentedFenceAsFence()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var content = "# Skill\n\n## Alpha\nalpha body\n    ```\n## Beta\nbeta body\n```\n\n## Gamma\ngamma body";
            var (store, manager, skill) = NewSkillStore(dir, content);

            var result = manager.ManageSkills("update", identifier: skill.Name, updateMode: "replaceSection",
                editOldString: "## Alpha", editNewString: "## Alpha\nreplaced alpha");

            Assert.True(result.DataChanged);
            var body = Body(store, skill);
            Assert.Contains("## Beta\nbeta body", body);
            Assert.Contains("## Gamma\ngamma body", body);
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageSkills_FrontmatterScalars_RoundTripThroughSkillFile()
    {
        var dir = NewTempSkillsDir();
        try
        {
            // Values that would corrupt unquoted YAML: '#' comment, ':' mapping, trailing space.
            var (store, manager, skill) = NewSkillStore(dir, "body text", name: "# Triage");
            var result = manager.ManageSkills("update", identifier: "# Triage", description: "Use: tools now ");

            Assert.True(result.DataChanged);
            var reloaded = Reload(store, skill);
            Assert.Equal("# Triage", reloaded.DisplayName);
            Assert.Equal("Use: tools now", reloaded.Description);
            Assert.Equal("body text", Body(store, skill));
        }
        finally { CleanupDir(dir); }
    }

    [Fact]
    public void ManageLumis_SkillIdentifiers_ResolveToSkillNames()
    {
        var dir = NewTempSkillsDir();
        try
        {
            var (store, manager, skill) = NewSkillStore(dir, "body", name: "Code Review");

            var result = manager.ManageLumis("create", name: "Reviewer", systemPrompt: "Review code.",
                skillIdentifiers: ["code review", "copilot-external-skill"]);

            Assert.True(result.DataChanged);
            var agent = Assert.Single(store.Data.Agents);
            Assert.Equal([skill.Name, "copilot-external-skill"], agent.SkillNames);
        }
        finally { CleanupDir(dir); }
    }
}
