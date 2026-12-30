using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Features.Factory;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Permissions;
using Lumi.Services.Remote;
using Lumi.Services.Storage;
using Lumi.ViewModels;
using Lumi.Views;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;
using Microsoft.Data.Sqlite;
using Xunit;

using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.Tests;

/// <summary>A Factory's plan and team, its page beside the chat, and how its manager's chat folds what workers write.</summary>
[Collection("Headless UI")]
public sealed class FactoryTests : IDisposable
{
    private readonly string _directory = Path.Combine(TestProfile.Root, "factory", Guid.NewGuid().ToString("N"));

    public FactoryTests()
    {
        Loc.Load("en");
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        Loc.Load("en");
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    // ── The plan ──

    [Fact]
    public Task Plan_KeepsWhatWasDeliveredAndDecided_AcrossARestart() => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory("Checking");
        manager.Messages.Add(Say("user", "Review my expenses"));
        using (var storage = OpenStorage())
        {
            using var env = new Env(manager, team, storage);
            await env.Store.SaveChatAsync(team[0]);
            async Task<string> Manage(Chat caller, FactoryChange change) => await env.Factory.ManageAsync(caller, change);

            await Manage(manager, new("create", "delivery", Title: "First review"));
            await Manage(manager, new("create", "work_item", Title: "Read transactions", Delivery: "D1"));
            await Manage(team[0], new("create", "work_item", Title: "Check totals", DependsOn: ["W1"]));
            Assert.Contains("cycle", await Manage(manager, new("update", "work_item", "W1", DependsOn: ["W2"])));
            Assert.Contains("only their own work", await Manage(team[0], new("update", "work_item", "W1", Status: "done")));
            Assert.Contains("Only the manager", await Manage(team[0], new("update", "goal", Details: "Something else")));
            await Manage(team[0], new("create", "decision", Title: "Use the receipt date"));
            await Manage(manager, new("create", "decision", Title: "Use the posting date", Replaces: "K1"));
            Assert.Contains("can't be replaced", await Manage(team[0], new("create", "decision", Title: "Use the receipt date", Replaces: "K2")));
            Assert.Contains("what the user got", await Manage(manager, new("update", "delivery", "D1", Status: "delivered")));
            Assert.Contains("no file", await Manage(manager, new("update", "delivery", "D1", Files: [Path.Combine(_directory, "missing.pdf")])));
            await Manage(manager, new("update", "delivery", "D1", Status: "delivered", Result: "The March report"));
            Assert.Contains("already delivered", await Manage(manager, new("update", "delivery", "D1", Result: "Another report")));
        }

        using var reopened = OpenStorage();
        var store = new DataStore(new AppData(), reopened);
        var restored = store.GetFactory(store.Data.Chats.Single(store.IsFactoryManager))!;
        Assert.Equal("The March report", Assert.Single(restored.Deliveries).Result);
        Assert.Equal("Use the posting date", Assert.Single(restored.CurrentDecisions).Title);
        Assert.Equal(["W1"], restored.WorkItems[1].DependsOn!);
        Assert.Equal(team[0].Id, restored.WorkItems[1].Owner);
    });

    [Fact]
    public async Task SchemaTwo_AddsPlansWithoutEnlistingExistingSubChats_AndDeletesThemWithTheirManager()
    {
        var manager = new Chat { Title = "Cafe" };
        var ordinary = new Chat { ParentChatId = manager.Id };
        ordinary.Messages.Add(Say("user", "Calculate the kitchen costs."));
        using (var storage = OpenStorage())
        {
            var saving = new DataStore(new AppData { Chats = [manager, ordinary] }, storage);
            foreach (var chat in saving.Data.Chats)
                await saving.SaveChatAsync(chat);
        }

        using var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "lumi.db")};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DROP TABLE chat_state; PRAGMA user_version = 2;";
        command.ExecuteNonQuery();

        using var upgraded = OpenStorage();
        var store = new DataStore(new AppData(), upgraded);
        manager = store.FindChat(manager.Id)!;
        ordinary = store.FindChat(ordinary.Id)!;
        Assert.Null(store.GetFactory(manager));
        store.SetFactory(manager, new FactoryState("Open the cafe"));
        var finance = AddWorker(store, manager, "Finance");
        await store.SaveChatAsync(manager);
        using (var persisted = OpenStorage())
            Assert.Equal("Open the cafe", new DataStore(new AppData(), persisted).GetFactory(manager)!.Goal);
        Assert.Equal(manager.Id, store.FactoryManagerId(finance));
        Assert.Null(store.FactoryManagerId(ordinary));
        await store.LoadChatMessagesAsync(ordinary);
        Assert.Equal("Calculate the kitchen costs.", Assert.Single(ordinary.Messages).Content);
        await store.DeleteChatFileAsync(manager.Id);
        Assert.Null(store.FactoryManagerId(finance));
        Assert.Empty(upgraded.LoadChatStateIndex());
    }

    // ── The team ──

    [Fact]
    public Task Sidebar_CanResumeOneWorkerOrThePausedTeam() => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory("Matching");
        var worker = team[0];
        using var env = new Env(manager, team);
        using var main = new MainViewModel(env.Store, TestCopilot.Shared, new UpdateService(),
            chatSurfaceRegistry: env.Registry, chatSessionStore: env.Sessions, startBackgroundJobs: false);

        worker.IsPaused = true;
        Assert.True(main.ToggleChatPauseCommand.CanExecute(worker));
        manager.IsPaused = true;
        Assert.True(main.ToggleChatPauseCommand.CanExecute(worker));
        Assert.True(main.ToggleChatPauseCommand.CanExecute(manager));
        var card = new ChatHoverCardViewModel(main, worker);
        card.Refresh(null, false, null);
        Assert.True(card.ShowsResume);

        await main.ToggleChatPauseCommand.ExecuteAsync(worker);
        Assert.True(manager.IsPaused);
        Assert.False(worker.IsPaused);
        worker.IsPaused = true;

        await main.ResumeAllChatsCommand.ExecuteAsync(null);
        Assert.Null(main.BulkChatPauseError);
        Assert.False(manager.IsPaused);
        Assert.False(worker.IsPaused);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AModelWithoutPauseCannotTakeAFactoryCommandOrAWorkersFirstTurn(bool worker) => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory("Matching");
        using var env = new Env(manager, team);
        var recorder = new AcpAgentTests.Recorder(new AgentCapabilities());
        var agent = new AgentRuntime("local", "Local", recorder);
        env.Sessions.AgentRuntimes.Connect(agent);
        var vm = worker ? await env.Sessions.AcquireChatAsync(team[0]) : env.Sessions.AcquireDraft(null);
        try
        {
            vm.SelectedModel = agent.Selection();
            var draft = worker ? "Find duplicates" : "/factory Organize the photos";
            vm.PromptText = draft;
            await vm.SendMessageCommand.ExecuteAsync(null);

            Assert.Null(recorder.Configuration);
            Assert.Equal(draft, vm.PromptText);
            Assert.Equal(Loc.Factory_RequiresPause, vm.AgentNotice);
            Assert.Equal(ChatRunOptions.None, vm.DraftRunOptions);
            if (worker)
            {
                var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() => vm.SendExternalMessageAsync(
                    team[0], "Find duplicates", RemoteChatSender.AuthorFor(manager.Title), modelOverride: agent.Selection(),
                    senderChatId: manager.Id));
                Assert.Equal(Loc.Factory_RequiresPause, blocked.Message);
                Assert.Null(team[0].AgentRuntimeId);
                Assert.Contains("supports Pause", await env.Factory.ManageTeamAsync(manager, "create", title: "Review", model: agent.Selection()));
                Assert.Same(team[0], Assert.Single(env.Factory.Workers(manager)));
            }
            else
            {
                Assert.Null(vm.CurrentChat);
                vm.PromptText = "Ordinary request";
                Assert.Null(vm.AgentNotice);
            }
            vm.SelectedModel = "gpt-6-luna";
            Assert.Null(vm.AgentNotice);
        }
        finally
        {
            env.Sessions.Release(vm);
        }
    });

    [Fact]
    public Task Prompt_PreservesConstraintsAndBlockedWorkWhenThePlanIsCrowded() => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory("Matching", "Safety");
        using var env = new Env(manager, team);
        var factory = env.Factory;
        await factory.ManageAsync(manager, new("create", "decision", Title: "Keep originals", Kind: "constraint"));
        await factory.ManageAsync(manager, new("create", "decision", Title: "Use red"));
        await factory.ManageAsync(manager, new("create", "decision", Title: "Use blue", Replaces: "K2"));
        for (var i = 0; i < 6; i++)
            await factory.ManageAsync(manager, new("create", "decision", Title: $"Observation {i}", Kind: "finding"));
        await factory.ManageAsync(manager, new("create", "work_item", Title: "Other assignment", Owner: "Safety"));
        await factory.ManageAsync(manager, new("create", "work_item", Title: "Open album", Owner: "Matching", Status: "in_progress"));
        for (var i = 0; i < 10; i++)
            await factory.ManageAsync(manager, new("create", "work_item", Title: $"Photo {i}", Owner: "Matching"));
        await factory.ManageAsync(manager, new("create", "work_item", Title: "Missing drive", Owner: "Matching", Status: "blocked"));

        var prompt = env.Sessions.Strategies.Configuration(team[0])!.TurnContext!();
        Assert.Contains("K1 constraint: Keep originals", prompt);
        Assert.Contains("K3 decision: Use blue", prompt);
        Assert.DoesNotContain("Use red", prompt);
        Assert.Contains("3 more current entries", prompt);
        Assert.Contains("Open album", prompt);
        Assert.Contains("Missing drive", prompt);
        Assert.Contains("4 more open items: read_factory section work_items, owner me", prompt);
        Assert.DoesNotContain("Other assignment", prompt);
        Assert.Contains("5 more open items", factory.DescribeForPrompt(manager));
    });

    [Fact]
    public Task WorkerHook_OnlyReportsOutsideChangesToCurrentWork_OnceAlongsideImageGuidance() => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory("Matching", "Safety");
        using var env = new Env(manager, team);
        var worker = team[0];
        var factory = env.Factory;
        var vm = await env.Sessions.AcquireChatAsync(worker);
        var hooks = ChatViewModel.BuildSessionHooks();
        vm.AddTurnContextHook(worker, hooks);
        async Task<string?> Next(PostToolUseHookInput input) =>
            (await hooks.OnPostToolUse!(input, new HookInvocation()))?.AdditionalContext;
        await factory.ManageAsync(manager, new("create", "work_item", Title: "Export", Owner: "Matching", Status: "in_progress"));
        await factory.ManageAsync(manager, new("create", "work_item", Title: "Review", Owner: "Safety", Status: "in_progress"));
        worker.IsRunning = true;
        await factory.ManageAsync(manager, new("create", "work_item", Title: "Later", Owner: "Matching"));
        await factory.ManageAsync(manager, new("update", "work_item", "W2", Details: "Other work"));
        await factory.ManageAsync(manager, new("create", "decision", Title: "Other change"));
        await factory.ManageAsync(worker, new("update", "work_item", "W1", Details: "Self edit"));
        await factory.ManageAsync(manager, new("update", "work_item", "W1", Result: "Evidence only"));
        Assert.Null(await Next(new() { ToolName = "view" }));

        await factory.ManageAsync(manager, new("update", "work_item", "W1", Details: "Make a PDF"));
        await factory.ManageAsync(manager, new("update", "work_item", "W1", Details: "Make a CSV"));
        Assert.Null(await Next(new() { ToolName = "view", AgentId = "child" }));
        var file = Path.Combine(_directory, "image.png");
        var result = JsonSerializer.SerializeToElement("Image generated successfully.\nsaved_to: " + file, AppDataJsonContext.Default.String);
        var note = await Next(new() { ToolName = "image_generation", ToolResult = result });
        Assert.Contains("image.png", note);
        Assert.Contains("W1", note);
        Assert.Contains("Make a CSV", note);
        Assert.DoesNotContain("PDF", note);
        Assert.Null(await Next(new() { ToolName = "view" }));

        await factory.ManageAsync(manager, new("update", "work_item", "W1", Owner: "Safety"));
        Assert.Contains("reassigned", await Next(new() { ToolName = "view" }));
        await factory.ManageAsync(manager, new("update", "work_item", "W3", Status: "in_progress"));
        await factory.ManageAsync(manager, new("update", "work_item", "W3", Status: "cancelled"));
        // A write already in flight can arrive before the worker's next tool result carries the cancellation.
        Assert.Contains("cancelled", await factory.ManageAsync(worker, new("update", "work_item", "W3", Status: "done")));
        Assert.Contains("[cancelled]", factory.Read(manager, "work_items", id: "W3"));
        Assert.Contains("cancelled", await Next(new() { ToolName = "view" }));
        await factory.ManageAsync(manager, new("update", "work_item", "W3", Status: "todo"));
        Assert.Contains("[todo]", factory.Read(manager, "work_items", id: "W3"));
        worker.IsRunning = false;
        env.Sessions.Release(vm);
    });

    [Fact]
    public Task Team_IsTheManagersToMake_AndTalksOnlyAmongItself() => OnUiAsync(async () =>
    {
        var (manager, _) = CreateFactory();
        var outside = new Chat { Title = "Outside" };
        using var env = new Env(manager, [outside]);
        var sent = new List<(string Chat, string Prompt)>();
        var plans = new List<string>();
        using var chats = new ChatOrchestrationService(env.Store, env.Registry, env.Sessions, sendOverride: (_, chat, prompt, _, _, _, _, _) =>
        {
            sent.Add((chat.Title, prompt));
            plans.Add(env.Factory.DescribeForPrompt(chat));
            return Task.CompletedTask;
        });
        env.Sessions.OrchestrationService = chats;
        Task<string> Call(Chat caller, string action, string? to = null, string? message = null, string? title = null,
            string? instructions = null)
            => env.Factory.ManageTeamAsync(caller, action, to, message, title, instructions);

        manager.ApprovalMode = ApprovalMode.AskFirst;
        var created = await Call(manager, "create", title: "Matching", instructions: "Own image matching.");
        Assert.Contains("action=queue", created);
        Assert.Empty(sent);
        await env.Factory.ManageAsync(manager, new("create", "work_item", Title: "Compare photos", Owner: "Matching"));
        await Call(manager, "queue", "Matching", "Find the copies");
        await Call(manager, "create", title: "Safety", message: "Protect the originals");
        await chats.WaitForRunsAsync();
        var team = env.Factory.Workers(manager).ToList();
        Assert.Equal(["Matching", "Safety"], team.Select(static worker => worker.Title));
        Assert.Equal("Own image matching.", team[0].Instructions);
        Assert.Null(team[1].Instructions);
        Assert.DoesNotContain("Find the copies", env.Factory.Read(manager, "workers"));
        Assert.DoesNotContain("Find the copies", plans[0]);
        // It starts with its work at hand.
        Assert.Contains("W1 todo: Compare photos", plans[0]);
        Assert.Equal(ApprovalMode.AskFirst, team[0].ApprovalMode);
        Assert.Contains("already on the team", await Call(manager, "create", title: "matching", message: "Again"));
        Assert.Contains("Only the manager", await Call(team[0], "create", title: "Extra", message: "Help"));

        await Call(team[0], "queue", "safety", "Which ones are originals?");
        await Call(team[1], "queue", "manager", "Two photos got lost");
        await chats.WaitForRunsAsync();
        Assert.Contains("Choose someone else", await Call(team[0], "queue", outside.Id.ToString(), "Hello"));
        Assert.Contains("Choose someone else", await Call(team[0], "queue", "me", "Hello"));
        Assert.Equal(
            [("Matching", "Find the copies"), ("Safety", "Protect the originals"), ("Safety", "Which ones are originals?"), ("Photo Studio", "Two photos got lost")], sent);

        Assert.Contains("Use list", await Call(manager, "retire", "Matching"));
        await env.Factory.ManageAsync(manager, new("update", "work_item", "W1", Owner: "Safety"));
        Assert.Equal(team[1].Id, Assert.Single(env.Store.GetFactory(manager)!.WorkItems).Owner);
        Assert.Equal(team, env.Factory.Workers(manager));
        env.Sessions.DetachSubChat(team[0]);
        Assert.Null(team[0].Instructions);
        Assert.Contains("not part of a Factory", await Call(team[0], "list"));
        Assert.Null(team[0].ParentChatId);

        // Taking a worker's chat out of the family, or deleting it, takes it off the team as well.
        env.Sessions.DetachSubChat(team[1]);
        Assert.Empty(env.Factory.Workers(manager));
    });

    [Fact]
    public Task Team_KeepsAChatCreatedBeforeItsFirstAssignmentAcrossRestart() => OnUiAsync(async () =>
    {
        var (manager, _) = CreateFactory();
        manager.Messages.Add(Say("user", "Open the cafe"));
        using (var storage = OpenStorage())
        {
            using var env = new Env(manager, [], storage);
            await env.Store.SaveChatAsync(manager);
            await env.Factory.ManageTeamAsync(manager, "create", title: "Finance", instructions: "Check the budget.");
            await env.Factory.ManageAsync(manager, new("create", "work_item", Title: "Price the equipment", Owner: "Finance"));
        }

        using var reopened = OpenStorage();
        var store = new DataStore(new AppData(), reopened);
        store.CleanOrphanedChats();
        var worker = Assert.Single(store.Data.Chats, store.IsFactoryWorker);
        Assert.Equal("Check the budget.", worker.Instructions);
        Assert.Equal(worker.Id, Assert.Single(store.GetFactory(manager)!.WorkItems).Owner);
        Assert.Empty(worker.Messages);
    });

    [Fact]
    public Task Team_RemovingAWorkerWithAutoSaveOffRestoresOnlyItsOpenWorkToTheManager() => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory("Finance");
        var worker = team[0];
        using (var storage = OpenStorage())
        {
            using var env = new Env(manager, team, storage);
            await env.Store.SaveChatAsync(worker);
            await env.Factory.ManageAsync(manager, new("create", "work_item", Title: "Budget", Owner: "Finance"));
            await env.Factory.ManageAsync(manager, new("create", "work_item", Title: "Quote", Status: "done", Owner: "Finance"));
            env.Store.Data.Settings.AutoSaveChats = false;
            await env.Factory.ManageAsync(manager, new("update", "work_item", "W1", Title: "Unsaved change"));
            env.Sessions.DetachSubChat(worker);
            // Move to top level saves the chat's metadata even when the plan isn't being saved.
            await storage.UpdateChatMetadataAsync([(worker.Id, worker.UpdatedAt.ToUnixTimeMilliseconds(), ChatStorageJson.SerializeChat(worker))]);
        }

        using var reopened = OpenStorage();
        var store = new DataStore(new AppData(), reopened);
        var plan = store.GetFactory(store.FindChat(manager.Id)!)!;
        Assert.Empty(plan.WorkerIds);
        Assert.Equal("Budget", plan.WorkItems[0].Title);
        Assert.Equal(manager.Id, plan.WorkItems[0].Owner);
        Assert.Equal(worker.Id, plan.WorkItems[1].Owner);
    });

    [Fact]
    public Task Team_LeavesOutAWorkerThatNeverStarted() => OnUiAsync(async () =>
    {
        var (manager, _) = CreateFactory();
        using var env = new Env(manager, []);
        await env.Factory.ManageAsync(manager, new("create", "work_item", Title: "Compare photos"));
        // A Copilot model, while the user works only with accounts of their own.
        env.Store.Data.Settings.UseBYOKOnly = true;

        var report = await env.Factory.ManageTeamAsync(manager, "create", message: "Find the copies", title: "Matching", model: "gpt-6-luna");

        Assert.Contains("did not join the team", report);
        Assert.Empty(env.Factory.Workers(manager));
        Assert.Equal(manager.Id, env.Store.GetFactory(manager)!.WorkItems[0].Owner);

        var refused = Assert.Single(env.Store.GetSubChats(manager.Id));
        env.Sessions.DetachSubChat(refused);
        env.Factory.Start(refused, "Find the originals");
        var configuration = env.Sessions.Strategies.Configuration(refused)!;
        Assert.Same(FactorySkills.Manager, configuration.Orchestration);
        Assert.NotNull(configuration.PauseTarget);
        Assert.Contains(configuration.Tools!(), tool => tool.Name == FactoryTools.Delivery);
    });

    [Fact]
    public Task Team_CanCollaborateWithoutGivingWorkersManagerTools() => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory("Matching");
        using var env = new Env(manager, team);
        static string[] Choices(AIFunction tool, string name) =>
            tool.JsonSchema.GetProperty("properties").GetProperty(name).GetProperty("enum")
                .EnumerateArray().Select(item => item.GetString()!).ToArray();

        var lead = new FactoryTools(env.Factory, manager).ForManager().ToDictionary(tool => tool.Name);
        var worker = new FactoryTools(env.Factory, team[0]).ForWorker().ToDictionary(tool => tool.Name);
        Assert.DoesNotContain("constraint", Choices(worker["record_factory_decision"], "kind"));
        Assert.False(worker["save_factory_work_item"].JsonSchema.GetProperty("properties").TryGetProperty("owner", out _));
        Assert.Contains("goal", Choices(worker["read_factory"], "section"));
        Assert.DoesNotContain("updates", Choices(worker["read_factory"], "section"));
        Assert.Contains("updates", Choices(lead["read_factory"], "section"));
        Assert.DoesNotContain("retire", Choices(lead["manage_chats"], "action"));
        Assert.False(lead["manage_chats"].JsonSchema.GetProperty("properties").TryGetProperty("work", out _));
        Assert.DoesNotContain("create", Choices(worker["manage_chats"], "action"));
        Assert.False(worker["manage_chats"].JsonSchema.GetProperty("properties").TryGetProperty("instructions", out _));
        await lead["set_factory_goal"].InvokeAsync(new AIFunctionArguments { ["goal"] = "Find duplicate photos." });
        await lead["save_factory_delivery"].InvokeAsync(new AIFunctionArguments { ["title"] = "Duplicate finder" });
        await lead["save_factory_work_item"].InvokeAsync(new AIFunctionArguments
        {
            ["title"] = "Verify copies", ["owner"] = "Matching", ["delivery"] = "D1"
        });
        await worker["save_factory_work_item"].InvokeAsync(new AIFunctionArguments
        {
            ["id"] = "W1", ["status"] = "done", ["result"] = "Identical contents verified"
        });
        await worker["record_factory_decision"].InvokeAsync(new AIFunctionArguments
        {
            ["title"] = "Names alone do not identify copies", ["kind"] = "finding"
        });
        await lead["save_factory_delivery"].InvokeAsync(new AIFunctionArguments
        {
            ["id"] = "D1", ["status"] = "delivered", ["result"] = "Copies found."
        });

        var plan = env.Store.GetFactory(manager)!;
        Assert.Equal("Find duplicate photos.", plan.Goal);
        Assert.Equal("delivered", Assert.Single(plan.Deliveries).Status);
        var work = Assert.Single(plan.WorkItems);
        Assert.Equal(team[0].Id, work.Owner);
        Assert.Equal("Identical contents verified", work.Result);
        Assert.Equal(team[0].Id, Assert.Single(plan.Decisions).Author);

        // A tool already held by a worker can't keep writing to the plan after it leaves.
        env.Sessions.DetachSubChat(team[0]);
        await worker["save_factory_work_item"].InvokeAsync(new AIFunctionArguments { ["title"] = "Check sizes" });
        Assert.Single(env.Store.GetFactory(manager)!.WorkItems);
    });

    [Fact]
    public Task Team_HasItsOwnTools_WhateverItsAgentAllows() => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory("Matching");
        var outside = new Chat { Title = "Outside" };
        using var env = new Env(manager, [.. team, outside]);
        var agent = new LumiAgent { Name = "Reader", ToolNames = ["lumi_fetch"] };
        env.Store.Data.Agents.Add(agent);
        var vm = await env.Sessions.AcquireChatAsync(manager);
        var build = typeof(ChatViewModel).GetMethod("BuildCustomTools", BindingFlags.Instance | BindingFlags.NonPublic)!;
        string[] Tools(Chat chat) => ((IEnumerable<AIFunction>)build.Invoke(vm, [chat.Id, TestProfile.Root, agent, null])!)
            .Select(static tool => tool.Name).Where(static name => name != "lumi_fetch").Order().ToArray();

        var shared = new[] { "manage_chats", "read_factory", "record_factory_decision", "save_factory_work_item" };
        var managerTools = Tools(manager);
        Assert.Equal(shared, Tools(team[0]));
        Assert.Equal(shared.Append("save_factory_delivery").Append("set_factory_goal").Order(), managerTools);
        Assert.All(managerTools.Where(name => name != "manage_chats"), name => Assert.True(ApprovalPolicy.SkipsApproval(name)));
        Assert.Empty(Tools(outside));
        env.Sessions.Release(vm);
    });

    [Fact]
    public Task Team_KeepsItsToolsLoadedInMinimal() => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory("Matching");
        var outside = new Chat { Title = "Outside" };
        using var env = new Env(manager, [.. team, outside]);
        var vm = await env.Sessions.AcquireChatAsync(manager);
        var build = typeof(ChatViewModel).GetMethod("BuildCustomTools", BindingFlags.Instance | BindingFlags.NonPublic)!;
        HashSet<string> Loaded(Chat chat)
        {
            var tools = ((IEnumerable<AIFunction>)build.Invoke(vm, [chat.Id, TestProfile.Root, null, null])!).ToList();
            var config = SessionConfigBuilder.Build("sys", null, null, null, [], [], tools, null, null, null, null,
                promptDetail: PromptDetailLevel.Minimal);
            return config.Tools.Definitions!
                .Where(static tool => CopilotToolDefer.Never.Equals(tool.AdditionalProperties["defer"]))
                .Select(static tool => tool.Name).ToHashSet();
        }

        Assert.Superset(new FactoryTools(env.Factory, team[0]).ForWorker().Select(static tool => tool.Name).ToHashSet(), Loaded(team[0]));
        Assert.Superset(new FactoryTools(env.Factory, manager).ForManager().Select(static tool => tool.Name).ToHashSet(), Loaded(manager));
        // The manage_chats of every other chat is a much larger tool, which can wait.
        Assert.DoesNotContain("manage_chats", Loaded(outside));
        env.Sessions.Release(vm);
    });

    // ── The manager's chat ──

    [Fact]
    public Task OnlyFactoryParticipantsLoseTheOrdinaryCrossChatInstructions() => OnUiAsync(() =>
    {
        var (manager, team) = CreateFactory("Matching");
        using var env = new Env(manager, team);
        string Prompt(Chat chat) => SystemPromptBuilder.Build(new UserSettings(), null, null, [],
            [new Skill { Name = FactorySkills.Worker.Name }], [], chatOrchestration: env.Sessions.Strategies.Configuration(chat)?.Orchestration);

        foreach (var participant in new[] { manager, team[0] })
        {
            var prompt = Prompt(participant);
            Assert.Contains("manage_chats queue", prompt);
            Assert.Contains("save_factory_work_item", prompt);
            Assert.Contains("record_factory_decision", prompt);
            Assert.DoesNotContain("manage_factory", prompt);
            Assert.DoesNotContain("`create_tag`", prompt);
            Assert.DoesNotContain("`wait=true`", prompt);
            Assert.Contains("## Background Jobs", prompt);
        }
        Assert.Contains("set_factory_goal", Prompt(manager));
        Assert.Contains("fresh worker", Prompt(manager));
        Assert.DoesNotContain("fresh worker", Prompt(team[0]));
        Assert.DoesNotContain("set_factory_goal", Prompt(team[0]));
        Assert.DoesNotContain("save_factory_delivery", Prompt(team[0]));
        Assert.Contains("`create_tag`", Prompt(new Chat()));
        return Task.CompletedTask;
    });

    [Fact]
    public void WorkerUpdates_AreOneRow_UntilLumiHasSomethingForTheUser()
    {
        var (manager, team) = CreateFactory("Matching", "Safety");
        List<ChatMessage> messages =
        [
            Say("user", "Build it"), Say("assistant", "On it."),
            .. Update(manager, team[0], "Read every photo", JobRunOutcomes.Quiet, "NO_REPLY"),
            .. Update(manager, team[1], "Two photos got lost", JobRunOutcomes.Quiet, "NO_REPLY"),
            .. Update(manager, team[0], "198 of 200 found", JobRunOutcomes.Notified, "Finding photos works."),
            Say("user", "Great!"), Say("assistant", "Glad you like it."),
            .. Update(manager, team[1], "Trying again", JobRunOutcomes.Pending),
        ];
        var rows = ChatRunVisibility.Rows(ChatRunVisibility.Entries(messages));

        var builder = new TranscriptBuilder(new DataStore(new AppData()), _ => { }, (_, _) => { }, _ => { }, (_, _) => Task.CompletedTask, () => null)
        {
            JobRunRows = () => rows,
        };
        var desktop = builder.Rebuild(messages.Select(static message => new ChatMessageViewModel(message))).SelectMany(static turn => turn.Items)
            .Select(static item => item switch
            {
                UserMessageItem user => user.Content,
                AssistantMessageItem answer => answer.Content,
                ChatActivityItem row => row.Label,
                TurnModelItem => null,
                _ => item.GetType().Name
            }).OfType<string>();
        var phone = RemoteProjector.BuildTranscript(manager, new TranscriptMessageWindow(messages, 0, messages.Count, messages.Count),
            new RemoteChatStatus(), showReasoning: true, showToolCalls: true, revision: 1, compact: true, jobRunRows: rows);

        string[] expected =
        [
            "Build it", "On it.", "3 worker updates", "Finding photos works.", "Great!", "Glad you like it.", "Reading what Safety found"
        ];
        Assert.Equal(expected, desktop);
        Assert.Equal(expected, phone.Turns.SelectMany(static turn => turn.Items).Select(static item => item.Label ?? item.Text!));
        // The row stands alone on a phone too, rather than as the work behind the answer.
        Assert.All(phone.Turns, static turn => Assert.True(turn.Items.Count == 1 || turn.Items[0].Kind != RemoteProtocol.ItemKinds.Activity));
        var cards = RemoteProjector.BuildTranscript(manager, new TranscriptMessageWindow(messages, 0, messages.Count, messages.Count),
            new RemoteChatStatus(), showReasoning: true, showToolCalls: true, revision: 1, compact: true, jobRunRows: rows,
            workCards: new RemoteWorkCards(new DataStore(new AppData())));
        Assert.Equal(expected, cards.Turns.SelectMany(static turn => turn.Items)
            .Select(static item => item.Kind == RemoteProtocol.ItemKinds.Activity ? Assert.Single(item.Cards!).Label : item.Text));
        Assert.Equal("Glad you like it.", ChatPreviewHelper.FromMessages(messages));
    }

    [Fact]
    public Task WorkerUpdates_OnlyVisibleStepsHaveWorkspaceJumpsInHistoryAndTheLiveTail() => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory("Matching");
        var search = Tool("web_search", """{"query":"photo albums"}""");
        var question = Tool("ask_question", """{"question":"Keep both copies?"}""");
        manager.Messages.AddRange(
        [
            Say("user", "Organize the photos"), search, Say("assistant", "On it."),
            .. Update(manager, team[0], "Scanned the library", JobRunOutcomes.Notified, "The inventory is ready.",
                Tool("web_search", """{"query":"internal search"}""")),
            .. Update(manager, team[0], "Found copies", JobRunOutcomes.Notified,
                action: Tool("report_intent", """{"intent":"Compare the copies"}""")),
            question
        ]);

        using var storage = OpenStorage();
        using var env = new Env(manager, team, storage);
        await env.Store.SaveChatAsync(manager);
        Assert.True(env.Store.TryReleaseChatMessages(manager));
        var vm = await env.Sessions.AcquireChatAsync(manager);
        try
        {
            await vm.WorkspaceHistoryReading;
            Assert.True(vm.HasTranscriptHistory);
            var workspace = RemoteWorkspaceProjector.Describe(vm, RemoteGitChangesService.CaptureScope(env.Store, manager));
            Assert.Equal([question.Id, search.Id], workspace.Activity!.Select(row => row.MessageId));
        }
        finally
        {
            env.Sessions.Release(vm);
        }
    });

    [Fact]
    public void WorkerUpdates_ThePhoneRefreshesAnOpenRowAsTheManagerWorksAndSettles()
    {
        var (manager, team) = CreateFactory("Matching");
        manager.Messages.AddRange(Update(manager, team[0], "Found copies", JobRunOutcomes.Pending));
        var wake = manager.Messages[0];
        var cards = new RemoteWorkCards(new DataStore(new AppData()));
        RemoteWorkCard Row(long revision)
        {
            var phone = RemoteProjector.BuildTranscript(manager, manager.Messages, new RemoteChatStatus(),
                true, true, revision, compact: true, workCards: cards);
            return Assert.Single(Assert.Single(phone.Turns.SelectMany(turn => turn.Items)).Cards!);
        }

        var opened = Row(1);
        manager.Messages.Add(new() { Role = "tool", ToolName = FactoryTools.Goal, Content = """{"details":"New goal"}""" });
        var working = Row(2);
        wake.Activity = wake.Activity! with { Outcome = JobRunOutcomes.Quiet, CheckedAt = DateTimeOffset.Now };
        var settled = Row(3);
        Assert.Equal(opened.Id, settled.Id);
        Assert.NotEqual(opened.DetailVersion, working.DetailVersion);
        Assert.NotEqual(working.DetailVersion, settled.DetailVersion);
        Assert.Equal(settled.DetailVersion, Row(4).DetailVersion);
    }

    [Fact]
    public async Task WorkerUpdates_DoNotDisplaceTheVisibleConversationInAskLumi()
    {
        var (manager, team) = CreateFactory("Matching");
        manager.Messages.Add(Say("user", "Which photos should I keep?"));
        for (var i = 0; i < 24; i++)
            manager.Messages.AddRange(Update(manager, team[0], $"Internal report {i}", JobRunOutcomes.Quiet, "NO_REPLY"));
        manager.Messages.AddRange(Update(manager, team[0], "Internal result", JobRunOutcomes.Notified, "Keep the originals.",
            new ChatMessage { Role = "assistant", Content = "Internal progress", IsProgress = true }));
        manager.Messages.AddRange(Update(manager, team[0], "Internal file", JobRunOutcomes.Notified, "NO_REPLY",
            Tool("announce_file", """{"filePath":"photos.csv"}""")));
        manager.Messages.AddRange(Update(manager, team[0], "Internal follow-up", JobRunOutcomes.Quiet, "NO_REPLY"));

        static async Task CheckAsync(Chat chat, DataStore store, ChatMessage? streaming = null)
        {
            var prompt = await SideChatViewModel.AnswerAsync(chat, store, _ => streaming, (text, _, _) => Task.FromResult(text),
                new SideQuestion(chat.Id, "Why?", null, []), _ => { }, CancellationToken.None);
            Assert.DoesNotContain("Internal", prompt);
            Assert.DoesNotContain("NO_REPLY", prompt);
            Assert.Contains("User: Which photos should I keep?", prompt);
            Assert.Contains("Lumi: Keep the originals.", prompt);
        }

        using (var storage = OpenStorage())
        {
            var saving = new DataStore(new AppData { Chats = [manager, .. team] }, storage);
            saving.SetFactory(manager, new FactoryState("Check photos") { WorkerIds = [team[0].Id] });
            await CheckAsync(manager, saving);
            await saving.SaveChatAsync(manager);
            await saving.SaveChatAsync(team[0]);
        }

        using var reopened = OpenStorage();
        var store = new DataStore(new AppData(), reopened);
        var restored = store.FindChat(manager.Id)!;
        await CheckAsync(restored, store);
        Assert.Equal(["Which photos should I keep?", "Keep the originals."],
            (await store.ReadRecentChatMessagesAsync(restored, 2, conversationOnly: true, visibleOnly: true)).Select(message => message.Content));
        Assert.Empty(store.FindChatsContaining("NO_REPLY"));
        await store.LoadChatMessagesAsync(restored);
        restored.Messages.AddRange(Update(restored, team[0], "Internal update", JobRunOutcomes.Pending));
        await CheckAsync(restored, store, new ChatMessage { Role = "assistant", Content = "Internal draft", IsStreaming = true });
        Assert.Contains(await store.ReadRecentChatMessagesAsync(restored, 4), message => message.Content == "Internal update");
    }

    [Fact]
    public void WorkerUpdate_RawPageStartingAfterTheWakeKeepsOnlyTheNews()
    {
        var (manager, team) = CreateFactory("Matching");
        var messages = Update(manager, team[0], "Report", JobRunOutcomes.Notified, "All photos found.",
            new ChatMessage { Role = "assistant", IsProgress = true, Content = "Looking at the plan" }).ToList();
        var window = RemoteProjector.SelectTranscriptWindow(messages, beforeMessageIndex: null, maxMessages: 3);
        Assert.Equal(1, window.StartMessageIndex);
        var transcript = RemoteProjector.BuildTranscript(manager, window, new RemoteChatStatus(), true, true, 1,
            startingRun: RemoteProjector.RunAtStart(messages, window.StartMessageIndex));
        Assert.Equal("All photos found.", Assert.Single(transcript.Turns.SelectMany(turn => turn.Items)).Text);
    }

    [Fact]
    public Task BatchedReports_RemainOneExchangeButCountAndOpenIndividuallyAfterRestart() => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory("Finance", "Compliance");
        var wake = Update(manager, team[0], "Check the margin", JobRunOutcomes.Quiet).First();
        var extra = Update(manager, team[1], "Check the permit", JobRunOutcomes.Pending).First();
        wake.Activity = wake.Activity! with { AdditionalInputs = [extra] };
        manager.Messages.AddRange([wake, Say("assistant", "NO_REPLY"), Say("user", "Next"), Say("assistant", "Ready")]);
        using (var storage = OpenStorage())
        {
            using var env = new Env(manager, team, storage);
            foreach (var chat in env.Store.Data.Chats)
                await env.Store.SaveChatAsync(chat);
        }

        using var reopened = OpenStorage();
        var store = new DataStore(new AppData(), reopened);
        using var registry = new ChatSurfaceRegistry();
        using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry);
        var restored = store.FindChat(manager.Id)!;
        await store.LoadChatMessagesAsync(restored);
        var outline = await store.ReadChatOutlineAsync(restored);
        Assert.Equal(2, Assert.Single(ChatRunVisibility.Rows(ChatRunVisibility.Entries(outline))).Value.RunCount);
        Assert.Equal(2, Assert.Single(ChatRunVisibility.Rows(await reopened.ReadJobRunEntriesAsync(manager.Id))).Value.RunCount);
        var reports = await WorkerUpdates.ReadAsync(store, restored, wake.Id, wake.Id);
        Assert.Equal(["Finance: Check the margin", "Compliance: Check the permit"], reports.Select(report => report.NamedText));
        var phone = await RemoteProjector.BuildGroupedActivityAsync(store, manager.Id, $"{wake.Id:N}-{wake.Id:N}");
        Assert.Equal(2, phone!.Tools.Count);
        var card = await RemoteProjector.BuildGroupedActivityAsync(store, manager.Id, phone.ActivityId, cards: true);
        Assert.Equal(["Finance: Check the margin", "Compliance: Check the permit"], card!.Steps!.Select(step => step.Name));
        Assert.Empty(await store.SearchHistoryTextAsync(restored, "permit", includeReasoning: false));

        var replay = typeof(ChatViewModel).GetMethod("BuildSessionRecoveryReplayPrompt", BindingFlags.Static | BindingFlags.NonPublic)!;
        var saved = await store.ReadActivityAsync(restored, wake.Id, wake.Id, WorkerUpdates.Steps);
        var prompt = (string)replay.Invoke(null, [saved.ToList(), "What next?"])!;
        Assert.Contains("Chat \"Finance\": Check the margin", prompt);
        Assert.Contains("Chat \"Compliance\": Check the permit", prompt);
    });

    [Fact]
    public Task WorkerUpdates_AreListedFromStorageAndTheLiveTail_AndStayOutOfSearch() => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory("Matching", "Safety");
        manager.Messages.AddRange(
        [
            Say("user", "Build it"), Say("assistant", "On it."),
            .. Update(manager, team[0], "Found **12** duplicates", JobRunOutcomes.Quiet, "NO_REPLY",
                Tool("manage_chats", """{"action":"queue","identifier":"Safety","message":"Keep the originals"}""")),
            .. Update(manager, team[1], FactoryService.StoppedNotice, JobRunOutcomes.Quiet, "NO_REPLY",
                Tool("set_factory_goal", """{"goal":"Protect every original"}""")),
            Tool("save_factory_work_item", """{"title":"Check sizes"}"""),
            Tool("record_factory_decision", """{"title":"Compare contents"}"""),
            Tool("save_factory_delivery", """{"title":"Photo browser"}"""),
            .. Update(manager, team[0], "No duplicates left", JobRunOutcomes.Notified, "Cleanup works: no duplicates left.",
                new() { Role = "assistant", Content = "Checking the last folder first.", IsProgress = true }),
            .. Update(manager, team[1], "The originals are safe", JobRunOutcomes.Quiet, "NO_REPLY"),
        ]);
        using (var storage = OpenStorage())
        {
            using var saving = new Env(manager, team, storage);
            foreach (var chat in saving.Store.Data.Chats)
                await saving.Store.SaveChatAsync(chat);
        }

        using var reopened = OpenStorage();
        var chats = reopened.LoadChats().Select(static row => row.Chat).ToList();
        manager = chats.Single(chat => chat.ParentChatId is null);
        using var env = new Env(manager, chats.Where(chat => chat.ParentChatId == manager.Id), reopened);
        Assert.Equal(2, env.Factory.Workers(manager).Count());
        await env.Store.LoadChatMessagesAsync(manager);
        Assert.Equal("The originals are safe", manager.Messages[0].Content);
        var wakes = (await env.Store.ReadChatOutlineAsync(manager)).Where(static entry => entry.Run is ChatActivity).Select(static entry => entry.Id).ToList();

        var lines = await WorkerUpdates.ReadAsync(env.Store, manager, wakes[0], wakes[2]);
        Assert.Equal(
            ["Matching: Found 12 duplicates", "To Safety: Keep the originals", "Safety: No final report sent.", "Updated the plan: Goal",
                "Updated the plan: Check sizes", "Updated the plan: Compare contents",
                "Updated the plan: Photo browser", "Matching: No duplicates left"],
            lines.Select(static line => line.NamedText));
        Assert.Equal(["M", "S", "M"], lines.Where(line => line.Author is not null).Select(line => line.Face?.Letter));
        Assert.DoesNotContain(await env.Store.ReadActivityAsync(manager, wakes[0], wakes[2], WorkerUpdates.Steps), static message => message.Role is "assistant" or "reasoning");
        lines = await WorkerUpdates.ReadAsync(env.Store, manager, wakes[2], manager.Messages[0].Id);
        Assert.Equal(["No duplicates left", "The originals are safe"], lines.Select(static line => line.Text));

        var details = await RemoteProjector.BuildGroupedActivityAsync(env.Store, manager.Id, $"{wakes[0]:N}-{wakes[1]:N}");
        Assert.Equal(7, details!.Tools.Count);
        Assert.Null(await RemoteProjector.BuildGroupedActivityAsync(env.Store, manager.Id, wakes[0].ToString("N")));

        // Search finds what the chat shows: the answer, not the updates around it.
        Assert.Equal(1, Assert.Single(await env.Store.SearchHistoryTextAsync(manager, "duplicates", includeReasoning: false)).Occurrences);
        Assert.Empty(await env.Store.SearchHistoryTextAsync(manager, "Keep the originals", includeReasoning: false));
        Assert.False(Assert.Single(env.Store.FindChatsContaining("no duplicates left")).Value.InUserMessage);
        Assert.Empty(env.Store.FindChatsContaining("originals"));
        Assert.Empty(env.Store.FindChatsContaining("last folder"));
        Assert.Equal("Cleanup works: no duplicates left.", (await env.Store.ReadLatestChatReplyAsync(manager))?.Content);

        Loc.Load("he");
        var translated = await WorkerUpdates.ReadAsync(env.Store, manager, wakes[0], wakes[1]);
        Assert.Equal("לא נשלח דיווח סופי.", Assert.Single(translated, line => line.Author == "Safety").Text);
        Assert.Contains(translated, line => line.Text == "Found 12 duplicates");
    });

    // ── The page ──

    [Fact]
    public Task Page_FollowsThePlanFromAgreementToDelivery() => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory();
        using var env = new Env(manager, team);
        var page = env.Factory.PageFor(manager)!;
        Task Manage(FactoryChange change) => env.Factory.ManageAsync(manager, change);

        await Manage(new("create", "delivery", Title: "Browse", Details: "Every photo, smooth"));
        await Manage(new("create", "delivery", Title: "Clean up", Details: "You pick what stays"));
        await Manage(new("create", "decision", Title: "Nothing leaves this PC", Kind: "constraint"));
        await Manage(new("create", "decision", Title: "Dates are missing", Kind: "finding"));

        Assert.Contains("Nothing has started", env.Factory.DescribeForPrompt(manager));
        Assert.Equal("Nothing is running yet", page.Status);
        Assert.False(page.ShowPauseControl);
        Assert.Null(page.DeliveriesSummary);
        Assert.All(page.Deliveries, static delivery => Assert.True(delivery.ShowsText));
        Assert.Equal(["Nothing leaves this PC"], page.Decisions.Select(static decision => decision.Title));

        var worker = AddWorker(env.Store, manager, "Matching");
        await Manage(new("create", "work_item", Title: "Scroll", Owner: "Matching", Status: "done", Delivery: "D1"));
        await Manage(new("create", "work_item", Title: "Zoom", Owner: "Matching", Status: "in_progress", Delivery: "D1"));
        await Manage(new("create", "work_item", Title: "Back up", Owner: "me"));
        worker.IsRunning = true;

        Assert.DoesNotContain("Nothing has started", env.Factory.DescribeForPrompt(manager));
        Assert.Null(page.Status);
        Assert.Equal("1 working", page.Summary);
        Assert.True(page.ShowPauseControl);
        Assert.Equal("0 of 2 delivered", page.DeliveriesSummary);
        // Work on it shows that it is being made, whether or not the manager said so.
        var making = page.Deliveries[0];
        Assert.True(making.IsMaking && making.ShowsWork);
        Assert.Equal("1 of 2", making.Progress);
        Assert.Equal(["Zoom"], making.Work.Select(static work => work.Title));
        Assert.Equal(["Scroll"], making.Done.Select(static work => work.Title));
        Assert.Equal(["Back up"], page.OtherWork.Select(static work => work.Title));
        Assert.False(page.Deliveries[1].ShowsText);

        // What the user opened stays open while the plan moves on.
        page.Deliveries[1].ToggleCommand.Execute(null);
        worker.IsRunning = false;
        Assert.False(page.ShowPauseControl);
        await Manage(new("update", "delivery", "D1", Status: "delivered", Result: "Scrolls smoothly"));
        Assert.True(page.Deliveries[1].ShowsText);
        Assert.Equal("1 of 2 delivered", page.DeliveriesSummary);
        Assert.False(making.ShowsText || making.ShowsWork);
        // A delivered one opens to what the user got and to all the work behind it.
        making.ToggleCommand.Execute(null);
        Assert.Equal("Scrolls smoothly", making.Text);
        Assert.True(making.ShowsText && making.ShowsWork);
        Assert.Equal(["Zoom", "Scroll"], making.Work.Select(static work => work.Title));

        // A Factory whose workers have all left isn't one that has yet to start.
        await Manage(new("update", "work_item", "W2", Status: "done"));
        env.Sessions.DetachSubChat(worker);
        Assert.Empty(page.Workers);
        Assert.Null(page.Status);
    });

    [Fact]
    public Task Page_ActiveWorkersMoveAheadOfIdleOnesWithoutChangingTheTeam() => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory("Matching", "Safety", "Import", "Review");
        team[2].IsSessionActive = true;
        team[3].IsRunning = true;
        using var env = new Env(manager, team);
        var page = env.Factory.PageFor(manager)!;
        var review = page.Workers.Single(row => row.Chat == team[3]);
        Assert.Equal(["Review", "Import", "Matching", "Safety"], page.Workers.Select(row => row.Title));

        team[1].IsAwaitingApproval = true;
        team[3].IsRunning = false;
        Assert.Equal(["Safety", "Import", "Matching", "Review"], page.Workers.Select(row => row.Title));
        await env.Factory.ManageAsync(manager, new("create", "work_item", Title: "Check imports", Owner: "Review"));
        Assert.Same(review, page.Workers.Last());
        Assert.Equal(team, env.Factory.Workers(manager));

        team[1].IsAwaitingApproval = false;
        team[3].ReplyAwaitsInput = true;
        team[3].HasUnreadMessages = true;
        Assert.True(review.NeedsUser);
        Assert.Same(review, page.Workers.First());
        team[3].HasUnreadMessages = false;
        team[2].IsSessionActive = false;
        Assert.Equal(team, page.Workers.Select(row => row.Chat));
    });

    [Fact]
    public Task Page_LongWorkerListScrollsWithoutMovingThePlan() => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory(Enumerable.Range(1, 24).Select(i => $"Worker {i}").ToArray());
        using var env = new Env(manager, team);
        var vm = await env.Sessions.AcquireChatAsync(manager);
        var page = Assert.IsType<FactoryViewModel>(vm.StrategyPage);
        var view = new FactoryView { DataContext = page };
        WorkspaceNavigation.SetOpenChat(view, vm.OpenLinkedChatCommand);
        var window = new Window { Width = 420, Height = 520, Content = view };
        window.Show();
        try
        {
            await PumpAsync(window);
            var workers = Assert.IsType<ScrollViewer>(view.FindControl<ScrollViewer>("FactoryWorkersScroller"));
            var deliveries = view.FindControl<StackPanel>("FactoryDeliveries")!;
            var before = deliveries.TranslatePoint(default, window)!.Value.Y;
            Assert.InRange(before, 0, window.Bounds.Height - deliveries.Bounds.Height);
            Assert.True(workers.Extent.Height > workers.Viewport.Height);

            team[^1].IsRunning = true;
            await PumpAsync(window);
            var promoted = Assert.Single(workers.GetVisualDescendants().OfType<Button>(),
                button => button.IsEffectivelyVisible && button.DataContext is FactoryWorkerRow row && row.Chat == team[^1]);
            Assert.Equal(0, promoted.TranslatePoint(default, workers)!.Value.Y);

            var pointer = workers.TranslatePoint(new Point(30, 40), window)!.Value;
            window.MouseWheel(pointer, new Vector(0, -2), RawInputModifiers.None);
            await PumpAsync(window);
            Assert.True(workers.Offset.Y > 0);
            team[^1].IsRunning = false;
            await PumpAsync(window);
            Assert.True(workers.Offset.Y > 0);
            var offset = workers.Offset.Y;
            page.RefreshTeam();
            await PumpAsync(window);
            Assert.Equal(offset, workers.Offset.Y);
            Assert.Equal(before, deliveries.TranslatePoint(default, window)!.Value.Y);
        }
        finally
        {
            window.Close();
            env.Sessions.Release(vm);
        }
    });

    [Theory]
    [InlineData("en", 820)]
    [InlineData("he", 820)]
    [InlineData("en", 1900)]
    public Task Page_RestsBesideTheChat_OpensTheChatsBehindIt_AndStaysClosedOnceClosed(string language, double width) => OnUiAsync(async () =>
    {
        Loc.Load(language);
        var (manager, team) = CreateFactory("Matching", "Safety");
        manager.Messages.AddRange([Say("user", "Build it"), Say("assistant", "On it.")]);
        var plan = new FactoryState("Find any photo")
        {
            WorkItems = [new("W1", "Never lose an original", null, team[1].Id, "in_progress", "D1", null, null, null)],
            Decisions = [new("K1", "Nothing leaves this PC", null, "constraint", manager.Id, null)],
            Deliveries = [new("D1", "Clean up", null, "in_progress", null, null), new("D2", "Albums", null, "planned", null, null)]
        };
        using var env = new Env(manager, team, plan: plan);
        var vm = await env.Sessions.AcquireChatAsync(manager);
        var opened = new List<Guid>();
        vm.OpenChatRequested += opened.Add;
        var view = new ChatWorkspaceView { DataStore = env.Store, DataContext = vm };
        var window = new Window
        {
            Width = width, Height = 900, Content = view, FlowDirection = Loc.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight
        };
        window.Show();
        try
        {
            await PumpAsync(window);
            Control? Find(string name) => window.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == name && control.IsEffectivelyVisible);
            async Task ClickAsync(Button button)
            {
                new ButtonAutomationPeer(button).Invoke();
                await PumpAsync(window);
            }
            Button Row(object data) => Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                button => button.Classes.Contains("factory-row") && button.IsEffectivelyVisible && ReferenceEquals(button.DataContext, data));

            var page = Assert.IsType<Grid>(Find("FactoryPage"));
            Assert.Null(Find("HeaderFactoryButton"));
            Assert.Equal(width > 1000, page.Classes.Contains("wide"));
            var deliveries = Find("FactoryDeliveries")!.Bounds;
            var workers = Find("FactoryWorkers")!.Bounds;
            Assert.True(width > 1000 ? deliveries.Right < workers.X : workers.Bottom < deliveries.Y);
            var scroller = Assert.IsType<ScrollViewer>(Find("FactoryWorkersScroller"));
            Assert.True(scroller.Extent.Height <= scroller.Viewport.Height);

            var factory = Assert.IsType<FactoryViewModel>(vm.StrategyPage);
            await ClickAsync(Row(factory.Workers[0]));
            await ClickAsync(Row(factory.Deliveries[0].Work[0]));
            Assert.Equal([team[0].Id, team[1].Id], opened);

            await ClickAsync((Button)Find("WorkspaceCloseButton")!);
            Assert.Null(Find("FactoryPage"));
            await env.Factory.ManageAsync(manager, new("update", "delivery", "D2", Status: "in_progress"));
            await PumpAsync(window);
            Assert.Null(Find("FactoryPage"));
            Assert.Equal(Loc.Factory_Title, factory.Summary);

            await ClickAsync((Button)Find("HeaderFactoryButton")!);
            Assert.NotNull(Find("FactoryPage"));
            Assert.Null(Find("HeaderFactoryButton"));

            await ClickAsync((Button)Find("WorkspaceBackButton")!);
            Assert.Equal(WorkspacePage.Overview, vm.WorkspacePage);
            await ClickAsync((Button)Find("WsFactoryCard")!);
            Assert.NotNull(Find("FactoryPage"));
        }
        finally
        {
            window.Close();
            env.Sessions.Release(vm);
        }
    });

    [Fact]
    public Task Page_ClosingAndReopeningAFactoryIsLocalToTheWindow() => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory("Matching");
        manager.Messages.Add(Say("user", "Build it"));
        using var env = new Env(manager, team);
        var vm = await env.Sessions.AcquireChatAsync(manager);
        Window Host() => new() { Width = 900, Height = 700, Content = new ChatWorkspaceView { DataStore = env.Store, DataContext = vm } };
        var first = Host();
        var second = Host();
        first.Show();
        second.Show();
        try
        {
            static Button Find(Window window, string name) =>
                window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == name);
            async Task Click(Window window, string name)
            {
                new ButtonAutomationPeer(Find(window, name)).Invoke();
                await PumpAsync(window);
            }
            await PumpAsync(first);
            await Click(first, "WorkspaceCloseButton");
            Assert.True(Find(first, "HeaderFactoryButton").IsEffectivelyVisible);
            Assert.False(Find(second, "HeaderFactoryButton").IsEffectivelyVisible);
            await Click(second, "WorkspaceCloseButton");
            await Click(first, "HeaderFactoryButton");
            Assert.False(Find(first, "HeaderFactoryButton").IsEffectivelyVisible);
            Assert.True(Find(second, "HeaderFactoryButton").IsEffectivelyVisible);
        }
        finally
        {
            first.Close();
            second.Close();
            env.Sessions.Release(vm);
        }
    });

    [Theory]
    [InlineData(900)]
    [InlineData(620)]
    public Task Page_IsTheSameOne_BesideEveryChatOfTheTeam(double width) => OnUiAsync(async () =>
    {
        var (manager, team) = CreateFactory("Matching", "Safety");
        foreach (var chat in team.Prepend(manager))
            chat.Messages.AddRange([Say("user", "Build it"), Say("assistant", "On it.")]);
        var plan = new FactoryState("Find any photo")
        {
            WorkItems = [new("W1", "Compare photos", null, team[0].Id, "done", "D1", null, null, null)],
            Deliveries = [.. Enumerable.Range(1, 30).Select(static index =>
                new FactoryDelivery($"D{index}", $"Step {index}", null, index == 1 ? "delivered" : "planned", "Every copy is found", null))]
        };
        using var env = new Env(manager, team, plan: plan);
        var managing = await env.Sessions.AcquireChatAsync(manager);
        var working = await env.Sessions.AcquireChatAsync(team[0]);
        var opened = new List<Guid>();
        working.OpenChatRequested += opened.Add;
        var view = new ChatWorkspaceView { DataStore = env.Store, DataContext = managing };
        var window = new Window { Width = width, Height = 700, Content = view };
        window.Show();
        try
        {
            await PumpAsync(window);
            Button? Find(string name) => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == name && button.IsEffectivelyVisible);
            Button Worker(string title) => window.GetVisualDescendants().OfType<Button>().Single(button => button.DataContext is FactoryWorkerRow row && row.Title == title);
            ScrollViewer? Page() => window.GetVisualDescendants().OfType<FactoryView>().FirstOrDefault()?.GetVisualDescendants().OfType<ScrollViewer>().First();

            if (width == 620)
            {
                Assert.Null(Page());
                new ButtonAutomationPeer(Find("HeaderFactoryButton")!).Invoke();
                await PumpAsync(window);
            }
            Assert.Null(Find("FactoryManagerButton"));
            Assert.True(Worker("Matching").IsEffectivelyEnabled);
            var page = Assert.IsType<FactoryViewModel>(managing.StrategyPage);
            page.Deliveries[0].ToggleCommand.Execute(null);
            Page()!.Offset = new Vector(0, 120);
            await PumpAsync(window);

            // MainWindow clears transient pages when it attaches a new chat surface.
            view.DataContext = working;
            view.CloseWorkspacePages();
            await PumpAsync(window);
            Assert.Equal(120, Assert.IsType<ScrollViewer>(Page()).Offset.Y);
            Assert.Same(page, working.StrategyPage);
            Assert.True(page.Deliveries[0].ShowsWork);
            // The worker the page is beside is marked, and the manager is a click away.
            Assert.False(Worker("Matching").IsEffectivelyEnabled);
            Assert.True(Worker("Safety").IsEffectivelyEnabled);
            new ButtonAutomationPeer(Find("FactoryManagerButton")!).Invoke();
            Assert.Equal([manager.Id], opened);

            // Having workers or unfinished plans doesn't mean anyone is working.
            Assert.Null(Find("WorkspacePauseFactoryButton"));
            manager.IsRunning = true;
            Assert.NotNull(Find("WorkspacePauseFactoryButton"));
            manager.IsRunning = false;
            Assert.Null(Find("WorkspacePauseFactoryButton"));

            // A different worker still has background work. Pause here holds the whole team.
            team[1].IsSessionActive = true;
            new ButtonAutomationPeer(Find("WorkspacePauseFactoryButton")!).Invoke();
            await PumpAsync(window);
            Assert.True(manager.IsPaused);
            Assert.True(team[1].IsPaused);
            team[1].IsSessionActive = false;
            Assert.Equal("Paused", page.Status);
            Assert.False(working.ShowContinuationStatus);
            manager.PauseNeedsContinuation = true;
            new ButtonAutomationPeer(Find("WorkspacePauseFactoryButton")!).Invoke();
            await PumpAsync(window);
            Assert.True(manager.IsPaused);
            Assert.Contains("Couldn't resume", page.Status);
            manager.IsPaused = false;
            Assert.Null(page.Status);
            Assert.Null(Find("WorkspacePauseFactoryButton"));

            new ButtonAutomationPeer(Find("WorkspaceCloseButton")!).Invoke();
            await PumpAsync(window);
            view.DataContext = managing;
            await PumpAsync(window);
            Assert.Null(Page());

            // A worker that leaves the team has no Factory to show.
            env.Sessions.DetachSubChat(team[0]);
            Assert.Null(working.StrategyPage);
        }
        finally
        {
            window.Close();
            env.Sessions.Release(working);
            env.Sessions.Release(managing);
        }
    });

    // ── Helpers ──

    private static (Chat Manager, List<Chat> Team) CreateFactory(params string[] workers)
    {
        var manager = new Chat { Title = "Photo Studio" };
        return (manager, workers.Select((title, index) => Worker(manager, title, index)).ToList());
    }

    private static Chat Worker(Chat manager, string title, int index = 0) => new()
    {
        Title = title, ParentChatId = manager.Id, Instructions = "Take care of " + title, CreatedAt = manager.CreatedAt.AddMinutes(index + 1)
    };

    private static Chat AddWorker(DataStore store, Chat manager, string title)
    {
        var worker = Worker(manager, title);
        store.Data.Chats.Add(worker);
        var plan = store.GetFactory(manager)!;
        store.SetFactory(manager, plan with { WorkerIds = [.. plan.WorkerIds, worker.Id] });
        return worker;
    }

    private static ChatMessage Say(string role, string text) => new() { Role = role, Content = text };

    private static ChatMessage Tool(string name, string arguments) => new() { Role = "tool", ToolName = name, ToolStatus = "Completed", Content = arguments };

    /// <summary>What a worker wrote to its manager, and the turn it started.</summary>
    private static IEnumerable<ChatMessage> Update(Chat manager, Chat worker, string text, string outcome, string? answer = null, ChatMessage? action = null)
    {
        yield return new()
        {
            Role = "user", Author = RemoteChatSender.AuthorFor(worker.Title), SenderChatId = worker.Id, Content = text,
            Activity = new() { GroupKey = manager.Id, Kind = WorkerUpdates.Kind.Id, Outcome = outcome }
        };
        yield return Say("reasoning", "Thinking about it");
        yield return action ?? Tool("read_factory", "{}");
        if (answer is not null)
            yield return Say("assistant", answer);
    }

    private ChatStore OpenStorage() => new(Path.Combine(_directory, "lumi.db"));

    private static async Task OnUiAsync(Func<Task> test)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(test, CancellationToken.None);
    }

    private static async Task PumpAsync(Window window)
    {
        for (var pass = 0; pass < 40; pass++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    private sealed class Env : IDisposable
    {
        public Env(Chat manager, IEnumerable<Chat> team, ChatStore? storage = null, FactoryState? plan = null)
        {
            var data = new AppData { Chats = [manager, .. team], Settings = new UserSettings { IsOnboarded = true, AutoSaveChats = storage is not null } };
            Store = storage is null ? new DataStore(data) : new DataStore(data, storage);
            if (!Store.IsFactoryManager(manager))
                Store.SetFactory(manager, (plan ?? new FactoryState("Find any photo")) with
                {
                    WorkerIds = Store.GetSubChats(manager.Id).Select(chat => chat.Id).ToArray()
                });
            Sessions = new ChatSessionStore(Store, TestCopilot.Shared, Registry);
        }

        public ChatSurfaceRegistry Registry { get; } = new();
        public DataStore Store { get; }
        public ChatSessionStore Sessions { get; }
        public FactoryService Factory => Assert.IsType<FactoryService>(Sessions.Strategies[FactoryService.Definition]);

        public void Dispose()
        {
            Sessions.Dispose();
            Registry.Dispose();
        }
    }
}
