using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Data;
using Microsoft.Copilot;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Xunit;
using AIFunction = Microsoft.Extensions.AI.AIFunction;
using AIFunctionArguments = Microsoft.Extensions.AI.AIFunctionArguments;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class ChatOrchestrationServiceTests
{
    private static AppData CreateData(params Chat[] chats)
    {
        var data = new AppData
        {
            Settings = new UserSettings
            {
                AutoSaveChats = false,
                EnableMemoryAutoSave = false
            }
        };
        foreach (var chat in chats)
            data.Chats.Add(chat);
        return data;
    }

    private static (DataStore Store, ChatSurfaceRegistry Registry, ChatSessionStore SessionStore) CreateEnvironment(AppData data)
    {
        var store = new DataStore(data);
        var registry = new ChatSurfaceRegistry();
        var sessionStore = new ChatSessionStore(
            store,
            TestCopilot.Shared,
            registry,
            static (surface, chat) =>
            {
                surface.CurrentChat = chat;
                return Task.CompletedTask;
            });
        return (store, registry, sessionStore);
    }

    // Creates a throwaway git repo with one commit so `git worktree add -b …` has a HEAD to branch from.
    private static string CreateTempGitRepo()
    {
        var dir = Path.Combine(Path.GetTempPath(), "Lumi-orch-git-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        RunGit(dir, "init -b main");
        RunGit(dir, "config user.email test@lumi.local");
        RunGit(dir, "config user.name \"Lumi Test\"");
        File.WriteAllText(Path.Combine(dir, "README.md"), "seed");
        RunGit(dir, "add -A");
        RunGit(dir, "commit -m seed");
        return dir;
    }

    private static void RunGit(string workingDir, string args)
    {
        var psi = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var p = Process.Start(psi)!;
        p.WaitForExit(30_000);
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            // git marks pack/object files read-only, which blocks Directory.Delete on Windows —
            // clear attributes first so the throwaway repo doesn't linger in TEMP after the test.
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); }
                catch { /* best-effort */ }
            }
            Directory.Delete(dir, recursive: true);
        }
        catch { /* best-effort test cleanup */ }
    }

    // Runs an orchestration call on the headless UI thread and surfaces any exception. Avalonia's
    // HeadlessUnitTestSession.Dispatch swallows faults from the async body, so we capture the result
    // (and any error) inside the body and re-throw/assert outside it.
    private static async Task<string> RunAsync(
        HeadlessTestSession session,
        ChatOrchestrationService service,
        string action,
        string? identifier = null,
        string? title = null,
        string? message = null,
        string? project = null,
        string? agent = null,
        string[]? skills = null,
        string? model = null,
        string? reasoningEffort = null,
        bool? worktree = null,
        bool? wait = null,
        int? timeoutSeconds = null,
        int? maxMessages = null,
        string? query = null,
        int? limit = null,
        string? tag = null,
        bool clearTag = false,
        string? color = null,
        Guid? sourceChatId = null,
        string[]? strategy = null,
        bool clearProject = false)
    {
        string result = "";
        Exception? failure = null;
        await session.Dispatch(async () =>
        {
            try
            {
                result = await service.ManageChatsAsync(
                    action, identifier, title, message, project, agent, skills, model,
                    reasoningEffort, worktree, wait, timeoutSeconds, maxMessages, query, limit, tag, clearTag, color, sourceChatId,
                    cancellationToken: CancellationToken.None, strategy: strategy, clearProject: clearProject);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }, CancellationToken.None);

        if (failure is not null)
            throw new InvalidOperationException("manage_chats threw on the UI thread.", failure);
        return result;
    }

    [Fact]
    public async Task List_ReportsEveryChatWithIdAndStatus()
    {
        using var session = HeadlessTestSession.Start();
        var alpha = new Chat { Title = "Alpha research", UpdatedAt = DateTimeOffset.Now.AddMinutes(-3) };
        var beta = new Chat { Title = "Beta build", UpdatedAt = DateTimeOffset.Now.AddMinutes(-1) };
        var (store, registry, sessionStore) = CreateEnvironment(CreateData(alpha, beta));
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            var result = await RunAsync(session, service, "list");

            Assert.Contains("Alpha research", result);
            Assert.Contains("Beta build", result);
            Assert.Contains(alpha.Id.ToString(), result);
            Assert.Contains(beta.Id.ToString(), result);
            Assert.Contains("status:", result);
        }
    }

    [Fact]
    public async Task List_PutsPinnedChatsFirstAndReportsPinnedState()
    {
        using var session = HeadlessTestSession.Start();
        var pinned = new Chat
        {
            Title = "Pinned reference",
            IsPinned = true,
            UpdatedAt = DateTimeOffset.Now.AddDays(-5)
        };
        var recent = new Chat
        {
            Title = "Recent work",
            UpdatedAt = DateTimeOffset.Now.AddMinutes(-1)
        };
        var (store, registry, sessionStore) = CreateEnvironment(CreateData(recent, pinned));
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            var result = await RunAsync(session, service, "list");

            Assert.True(result.IndexOf("Pinned reference", StringComparison.Ordinal)
                < result.IndexOf("Recent work", StringComparison.Ordinal));
            Assert.Contains("pinned", result);
        }
    }

    [Fact]
    public async Task PinAndUnpin_UpdateChatAndRaiseChatsChanged()
    {
        using var session = HeadlessTestSession.Start();
        var chat = new Chat { Title = "Priority chat" };
        var (store, registry, sessionStore) = CreateEnvironment(CreateData(chat));
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;
            var changes = 0;
            service.ChatsChanged += () => Interlocked.Increment(ref changes);
            var pinResult = "";
            var duplicateResult = "";
            var unpinResult = "";
            Exception? failure = null;

            await session.Dispatch(async () =>
            {
                try
                {
                    pinResult = await service.ManageChatsAsync(
                        "pin",
                        identifier: chat.Id.ToString(),
                        cancellationToken: CancellationToken.None);
                    duplicateResult = await service.ManageChatsAsync(
                        "pin",
                        identifier: chat.Id.ToString(),
                        cancellationToken: CancellationToken.None);
                    unpinResult = await service.ManageChatsAsync(
                        "unpin",
                        identifier: chat.Id.ToString(),
                        cancellationToken: CancellationToken.None);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }, CancellationToken.None);

            Assert.Null(failure);
            Assert.False(chat.IsPinned);
            Assert.Contains("Pinned chat", pinResult);
            Assert.Contains("already pinned", duplicateResult);
            Assert.Contains("Unpinned chat", unpinResult);
            Assert.Equal(2, changes);
        }
    }

    [Fact]
    public async Task Edit_AssignsAndClearsExistingTag_WhileListShowsUnassignedTags()
    {
        using var session = HeadlessTestSession.Start();
        var chat = new Chat { Title = "Tag target" };
        var assigned = new ChatTag { Name = "Work", Color = "#6E8BFF" };
        var unassigned = new ChatTag { Name = "Later", Color = "#F59E0B" };
        var data = CreateData(chat);
        data.ChatTags.AddRange([assigned, unassigned]);
        var (store, registry, sessionStore) = CreateEnvironment(data);

        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            var edit = "";
            var list = "";
            var clear = "";
            Exception? failure = null;
            await session.Dispatch(async () =>
            {
                try
                {
                    edit = await service.ManageChatsAsync(
                        "edit",
                        identifier: chat.Id.ToString(),
                        tag: assigned.Name,
                        cancellationToken: CancellationToken.None);
                    list = await service.ManageChatsAsync(
                        "list",
                        cancellationToken: CancellationToken.None);
                    clear = await service.ManageChatsAsync(
                        "edit",
                        identifier: chat.Id.ToString(),
                        clearTag: true,
                        cancellationToken: CancellationToken.None);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }, CancellationToken.None);

            Assert.Null(failure);
            Assert.Contains("tag: \"Work\"", edit);
            Assert.Contains("tag: Work", list);
            Assert.Contains("\"Later\"", list);
            Assert.Contains(unassigned.Id.ToString(), list);
            Assert.Contains("tag removed", clear);
            Assert.Null(chat.TagId);
            Assert.Null(chat.Tag);
        }
    }

    [Fact]
    public async Task ManageChatsTool_CreatesTagAndAssignsItById()
    {
        using var session = HeadlessTestSession.Start();
        var target = new Chat { Title = "Tag target" };
        var other = new Chat { Title = "Other chat" };
        var existing = new ChatTag { Name = "ZZ existing" };
        var data = CreateData(target, other);
        data.ChatTags.Add(existing);
        var (store, registry, sessionStore) = CreateEnvironment(data);
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            await session.Dispatch(async () =>
            {
                using var viewModel = new ChatViewModel(store, TestCopilot.Shared) { OrchestrationService = service };
                using var tagManager = new ChatTagsViewModel(store);
                var list = new ListBox { DataContext = tagManager };
                using var items = list.Bind(ItemsControl.ItemsSourceProperty, new Binding(nameof(ChatTagsViewModel.Tags)));
                using var selection = list.Bind(ListBox.SelectedItemProperty, new Binding(nameof(ChatTagsViewModel.SelectedTag)) { Mode = BindingMode.TwoWay });
                tagManager.OpenManagerCommand.Execute(null);
                tagManager.EditName = "Unsaved name";
                tagManager.SelectedColorOption = tagManager.ColorOptions[4];
                var buildTool = typeof(ChatViewModel).GetMethod("BuildManageChatsTool", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var tool = Assert.IsAssignableFrom<AIFunction>(buildTool.Invoke(viewModel, [target.Id]));

                var create = await tool.InvokeAsync(new AIFunctionArguments
                {
                    ["action"] = "create_tag",
                    ["tag"] = " Work ",
                    ["color"] = " #35c2a8 "
                });

                var tag = Assert.Single(list.Items.OfType<ChatTag>(), candidate => candidate.Name == "Work");
                Assert.Contains($"Created chat tag \"Work\" (id: {tag.Id}, color: #35C2A8)", Assert.IsType<JsonElement>(create).GetString());
                Assert.Equal("#35C2A8", tag.Color);
                Assert.Same(existing, list.SelectedItem);
                Assert.Equal("Unsaved name", tagManager.EditName);
                Assert.Equal("#F59E0B", tagManager.SelectedColorOption?.Hex);
                Assert.Null(target.TagId);

                var assign = await tool.InvokeAsync(new AIFunctionArguments
                {
                    ["action"] = "edit",
                    ["identifier"] = target.Id.ToString(),
                    ["tag"] = tag.Id.ToString()
                });

                Assert.Contains("tag: \"Work\"", Assert.IsType<JsonElement>(assign).GetString());
                Assert.Equal(tag.Id, target.TagId);
                Assert.Same(tag, target.Tag);
                Assert.Null(other.TagId);
            }, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ManageChatsTool_MyLumiFollowsAChatFromWhenItTakesTheWork_NeverOneThatTurnsItAway()
    {
        using var session = HeadlessTestSession.Start();
        var companion = new Chat { Title = "Pixel", IsCompanion = true };
        var onHold = new Chat { Title = "On hold", IsPaused = true };
        var worker = new Chat { Title = "Trip ideas" };
        var data = CreateData(companion, onHold, worker);
        data.Settings.MyLumi.Enabled = true;
        data.Settings.MyLumi.ChatId = companion.Id;
        var (store, registry, sessionStore) = CreateEnvironment(data);
        bool? followedWhenItsRunBegan = null;
        Func<ChatViewModel, Chat, string, string, string?, string?, ChatRunOptions, CancellationToken, Task> send =
            (_, chat, _, _, _, _, _, _) =>
            {
                followedWhenItsRunBegan = store.SnapshotBackgroundJobs().Any(job => job.SourceChatId == chat.Id);
                return Task.CompletedTask;
            };

        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore, sendOverride: send))
        {
            sessionStore.OrchestrationService = service;
            Exception? failure = null;
            await session.Dispatch(async () =>
            {
                // The app speaks Hebrew; the job My Lumi keeps still reads as the model reads it back.
                Loc.Load("he");
                try
                {
                    using var myLumi = new ChatViewModel(store, TestCopilot.Shared) { OrchestrationService = service };

                    // A paused chat turns the work away: nothing to follow, and My Lumi isn't told it will hear back.
                    Assert.DoesNotContain("You'll be woken", await SendFromMyLumi(myLumi, companion, onHold));
                    Assert.Empty(store.SnapshotBackgroundJobs());

                    Assert.Contains("You'll be woken", await SendFromMyLumi(myLumi, companion, worker));
                    await service.WaitForRunsAsync();
                    // What the change posts for the UI runs while the surface is still alive.
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    Loc.Load("en");
                }
            }, CancellationToken.None);
            Assert.Null(failure);
        }

        // Followed before its run began, so even a run that ends at once wakes My Lumi.
        Assert.True(followedWhenItsRunBegan);
        var job = Assert.Single(store.SnapshotBackgroundJobs());
        Assert.Equal((companion.Id, worker.Id), (job.ChatId, job.SourceChatId));
        Assert.Equal(string.Format(System.Globalization.CultureInfo.InvariantCulture,
            Loc.GetEnglish(nameof(Loc.MyLumi_FollowJobName)), worker.Title, worker.Id.ToString("N")[..4]), job.Name);
        Assert.Contains("idle", job.ChatEventTypes);
        Assert.Contains("error", job.ChatEventTypes);
    }

    [Fact]
    public async Task ManageChatsTool_MyLumiHearsWhenAChatTurnsTheWorkAwayAtItsLastCheck()
    {
        // With only the user's own accounts allowed, a chat still on a Copilot model refuses the message only once its
        // send runs, after the chat was reserved: My Lumi hears the refusal, follows nothing and expects no wake.
        using var session = HeadlessTestSession.Start();
        var companion = new Chat { Title = "Pixel", IsCompanion = true };
        var worker = new Chat { Title = "Old notes", LastModelUsed = "gpt-5" };
        var data = CreateData(companion, worker);
        data.Settings.MyLumi.Enabled = true;
        data.Settings.MyLumi.ChatId = companion.Id;
        data.Settings.UseBYOKOnly = true;
        var (store, registry, sessionStore) = CreateEnvironment(data);

        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;
            string? reply = null;
            await session.Dispatch(async () =>
            {
                using var myLumi = new ChatViewModel(store, TestCopilot.Shared) { OrchestrationService = service };
                reply = await SendFromMyLumi(myLumi, companion, worker);
                await service.WaitForRunsAsync();
            }, CancellationToken.None);

            Assert.Contains(Loc.Byok_Error_ByokOnly, reply);
            Assert.DoesNotContain("Started delivery", reply);
            Assert.DoesNotContain("You'll be woken", reply);
            Assert.Empty(store.SnapshotBackgroundJobs());
        }
    }

    // What My Lumi's manage_chats tool replies when it hands a chat work without waiting.
    private static async Task<string?> SendFromMyLumi(ChatViewModel myLumi, Chat companion, Chat to)
    {
        var buildTool = typeof(ChatViewModel).GetMethod("BuildManageChatsTool", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var tool = Assert.IsAssignableFrom<AIFunction>(buildTool.Invoke(myLumi, [companion.Id]));
        return Assert.IsType<JsonElement>(await tool.InvokeAsync(new AIFunctionArguments
        {
            ["action"] = "send",
            ["identifier"] = to.Id.ToString(),
            ["message"] = "Plan a weekend in Eilat"
        })).GetString();
    }

    [Fact]
    public async Task CreateTag_FinishesSavingIfTheTurnStopsAfterItStarts()
    {
        using var session = HeadlessTestSession.Start();
        var store = new DataStore();
        using var registry = new ChatSurfaceRegistry();
        using var sessionStore = new ChatSessionStore(store, TestCopilot.Shared, registry);
        using var service = new ChatOrchestrationService(store, registry, sessionStore);
        using var turn = new CancellationTokenSource();
        var tagName = "Stop during save " + Guid.NewGuid().ToString("N");

        await session.Dispatch(async () =>
        {
            Task<string> create;
            using (File.Open(Path.Combine(DataStore.AppDirectory, "data.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                create = service.ManageChatsAsync("create_tag", tag: tagName, cancellationToken: turn.Token);
                Assert.False(create.IsCompleted);
                Assert.Contains(store.Data.ChatTags, tag => tag.Name == tagName);
                turn.Cancel();
            }

            Assert.Contains("Created chat tag", await create.WaitAsync(TimeSpan.FromSeconds(10)));
            var saved = JsonFilePersistence.ReadPrimaryAppData(Path.Combine(DataStore.AppDirectory, "data.json"));
            Assert.Equal(AppDataReadStatus.Valid, saved.Status);
            Assert.Contains(saved.Data!.ChatTags, tag => tag.Name == tagName);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CreateTag_UsesDefaultColorAndDoesNotRecolorAnExistingTag()
    {
        using var session = HeadlessTestSession.Start();
        var (store, registry, sessionStore) = CreateEnvironment(CreateData());
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            var create = await RunAsync(session, service, "create_tag", tag: "Work");
            var original = Assert.Single(store.Data.ChatTags);
            Assert.Contains(original.Id.ToString(), create);

            var duplicate = await RunAsync(session, service, "create_tag", tag: " work ", color: "#F59E0B");

            Assert.Contains("already exists", duplicate);
            Assert.Contains(original.Id.ToString(), duplicate);
            Assert.Same(original, Assert.Single(store.Data.ChatTags));
            Assert.Equal(ChatTag.DefaultColor, original.Color);
        }
    }

    [Theory]
    [InlineData(" ", null, "A chat tag name is required")]
    [InlineData("Work", "#FFFFFF", "Unsupported chat tag color")]
    public async Task CreateTag_RejectsInvalidInputWithoutCreatingATag(string tag, string? color, string expected)
    {
        using var session = HeadlessTestSession.Start();
        var (store, registry, sessionStore) = CreateEnvironment(CreateData());
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            var result = await RunAsync(session, service, "create_tag", tag: tag, color: color);

            Assert.Contains(expected, result);
            Assert.Empty(store.Data.ChatTags);
        }
    }

    [Fact]
    public async Task Edit_RejectsUnknownTagAndListsValidChoices()
    {
        using var session = HeadlessTestSession.Start();
        var chat = new Chat { Title = "Tag target" };
        var existing = new ChatTag { Name = "Existing" };
        var data = CreateData(chat);
        data.ChatTags.Add(existing);
        var (store, registry, sessionStore) = CreateEnvironment(data);

        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            var result = await RunAsync(
                session,
                service,
                "edit",
                identifier: chat.Id.ToString(),
                tag: "Missing");

            Assert.Contains("No tag matches", result);
            Assert.Contains("\"Existing\"", result);
            Assert.Contains("action=create_tag", result);
            Assert.Null(chat.TagId);
        }
    }

    [Fact]
    public async Task Edit_KeepsMyLumisOwnChatOutsideProjects()
    {
        using var session = HeadlessTestSession.Start();
        var project = new Project { Name = "Anime" };
        var companion = new Chat { Title = "Pixel", IsCompanion = true };
        var data = CreateData(companion);
        data.Projects.Add(project);
        var (store, registry, sessionStore) = CreateEnvironment(data);

        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            var refused = await RunAsync(session, service, "edit", identifier: companion.Id.ToString(), project: "Anime");
            Assert.Contains("stays outside projects", refused);
            Assert.Null(companion.ProjectId);
        }
    }
    [Fact]
    public async Task List_FiltersByProject()
    {
        using var session = HeadlessTestSession.Start();
        var project = new Project { Name = "Launch" };
        var inProject = new Chat { Title = "Launch planning", ProjectId = project.Id };
        var elsewhere = new Chat { Title = "Unrelated notes" };
        var data = CreateData(inProject, elsewhere);
        data.Projects.Add(project);
        var (store, registry, sessionStore) = CreateEnvironment(data);
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            var result = await RunAsync(session, service, "list", project: "Launch");

            Assert.Contains("Launch planning", result);
            Assert.DoesNotContain("Unrelated notes", result);
        }
    }

    [Fact]
    public async Task Create_AddsChatAndRaisesChatsChanged()
    {
        using var session = HeadlessTestSession.Start();
        var (store, registry, sessionStore) = CreateEnvironment(CreateData());
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;
            var changes = 0;
            service.ChatsChanged += () => Interlocked.Increment(ref changes);

            var result = await RunAsync(session, service, "create", title: "Kickoff plan");

            var created = Assert.Single(store.Data.Chats);
            Assert.Equal("Kickoff plan", created.Title);
            Assert.Contains("Created chat", result);
            Assert.Contains("No message was sent yet", result);
            Assert.True(changes >= 1);
        }
    }

    [Fact]
    public async Task Create_AssignsProjectAgentAndSkills()
    {
        using var session = HeadlessTestSession.Start();
        var project = new Project { Name = "Ops" };
        var agent = new LumiAgent { Name = "Daily Lumi" };
        var skill = new Skill { Name = "Web Researcher" };
        var data = CreateData();
        data.Projects.Add(project);
        data.Agents.Add(agent);
        data.Skills.Add(skill);
        var (store, registry, sessionStore) = CreateEnvironment(data);
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            var result = await RunAsync(
                session, service, "create",
                title: "Morning digest",
                project: "Ops",
                agent: "Daily Lumi",
                skills: ["Web Researcher"]);

            var created = Assert.Single(store.Data.Chats);
            Assert.Equal(project.Id, created.ProjectId);
            Assert.Equal(agent.Id, created.AgentId);
            Assert.Contains(skill.Id, created.ActiveSkillIds);
            Assert.Contains("Ops", result);
            Assert.Contains("Daily Lumi", result);
        }
    }

    [Fact]
    public async Task Create_WithUnknownProject_ReturnsErrorAndAddsNothing()
    {
        using var session = HeadlessTestSession.Start();
        var (store, registry, sessionStore) = CreateEnvironment(CreateData());
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            var result = await RunAsync(session, service, "create", title: "Nope", project: "Ghost");

            Assert.Contains("No project matches", result);
            Assert.Empty(store.Data.Chats);
        }
    }

    [Fact]
    public async Task Create_AppliesModelAndReasoningEffortOverrides()
    {
        using var session = HeadlessTestSession.Start();
        var (store, registry, sessionStore) = CreateEnvironment(CreateData());
        store.Data.Settings.PreferredModel = "default-model";
        store.Data.Settings.ReasoningEffort = "medium";
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            await RunAsync(session, service, "create", title: "Tuned", model: "gpt-5.5", reasoningEffort: "high");

            var created = Assert.Single(store.Data.Chats);
            Assert.Equal("gpt-5.5", created.LastModelUsed);
            Assert.Equal("high", created.LastReasoningEffortUsed);
        }
    }

    [Fact]
    public async Task Create_DefaultsModelAndEffortToSettings()
    {
        using var session = HeadlessTestSession.Start();
        var (store, registry, sessionStore) = CreateEnvironment(CreateData());
        store.Data.Settings.PreferredModel = "default-model";
        store.Data.Settings.ReasoningEffort = "medium";
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            await RunAsync(session, service, "create", title: "Plain");

            var created = Assert.Single(store.Data.Chats);
            Assert.Equal("default-model", created.LastModelUsed);
            Assert.Equal("medium", created.LastReasoningEffortUsed);
        }
    }

    [Fact]
    public async Task Create_WorktreeRequested_NonGitProject_FallsBackWithNote()
    {
        using var session = HeadlessTestSession.Start();
        var tempDir = Path.Combine(Path.GetTempPath(), "Lumi-orch-nogit-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var project = new Project { Name = "Docs", WorkingDirectory = tempDir };
            var data = CreateData();
            data.Projects.Add(project);
            var (store, registry, sessionStore) = CreateEnvironment(data);
            using (registry)
            using (sessionStore)
            using (var service = new ChatOrchestrationService(store, registry, sessionStore))
            {
                sessionStore.OrchestrationService = service;

                var result = await RunAsync(session, service, "create", title: "Notes", project: "Docs", worktree: true);

                var created = Assert.Single(store.Data.Chats);
                Assert.Null(created.WorktreePath);
                Assert.Contains("not a git repository", result);
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Create_WorktreeRequested_GitRepo_CreatesWorktree()
    {
        // Driven directly against the worktree helper: routing a real `git worktree add` through the full
        // headless ManageChatsAsync + UI dispatch is unreliable because the subprocess await hops off the
        // dispatcher thread before the create returns. The end-to-end wiring (create passes worktree=true +
        // the project dir into this helper) is covered by the synchronous non-git / opt-out tests below.
        var repoDir = CreateTempGitRepo();
        string? worktreePath = null;
        try
        {
            var chat = new Chat { Title = "Feature" };

            var note = await ChatOrchestrationService.MaybeCreateWorktreeAsync(chat, requested: true, repoDir);

            worktreePath = chat.WorktreePath;
            Assert.False(string.IsNullOrWhiteSpace(chat.WorktreePath), $"repo={repoDir} | note={note}");
            Assert.True(Directory.Exists(chat.WorktreePath));
            Assert.NotNull(note);
            Assert.Contains("worktree", note, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (worktreePath is not null)
                await GitService.RemoveWorktreeAsync(repoDir, worktreePath);
            TryDeleteDir(repoDir);
        }
    }

    [Fact]
    public async Task MaybeCreateWorktree_NotRequested_ReturnsNullAndLeavesPathUnset()
    {
        var chat = new Chat { Title = "Plain" };

        var note = await ChatOrchestrationService.MaybeCreateWorktreeAsync(chat, requested: false, projectDir: null);

        Assert.Null(note);
        Assert.Null(chat.WorktreePath);
    }

    [Fact]
    public async Task Create_WorktreeNotRequested_UsesProjectFolder()
    {
        using var session = HeadlessTestSession.Start();
        var repoDir = CreateTempGitRepo();
        try
        {
            var project = new Project { Name = "Code", WorkingDirectory = repoDir };
            var data = CreateData();
            data.Projects.Add(project);
            var (store, registry, sessionStore) = CreateEnvironment(data);
            using (registry)
            using (sessionStore)
            using (var service = new ChatOrchestrationService(store, registry, sessionStore))
            {
                sessionStore.OrchestrationService = service;

                await RunAsync(session, service, "create", title: "Plain", project: "Code");

                var created = Assert.Single(store.Data.Chats);
                Assert.Null(created.WorktreePath);
            }
        }
        finally
        {
            TryDeleteDir(repoDir);
        }
    }

    [Fact]
    public async Task Create_UsesProjectWorktreeDefault_WhenNotExplicitlySpecified()
    {
        using var session = HeadlessTestSession.Start();
        var tempDir = Path.Combine(Path.GetTempPath(), "Lumi-orch-default-wt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var project = new Project
            {
                Name = "Code",
                WorkingDirectory = tempDir,
                DefaultNewChatsUseWorktree = true
            };
            var data = CreateData();
            data.Projects.Add(project);
            var (store, registry, sessionStore) = CreateEnvironment(data);
            using (registry)
            using (sessionStore)
            using (var service = new ChatOrchestrationService(store, registry, sessionStore))
            {
                sessionStore.OrchestrationService = service;

                var result = await RunAsync(session, service, "create", title: "Default worktree", project: "Code");

                Assert.Contains("worktree was requested", result, StringComparison.OrdinalIgnoreCase);
                Assert.Null(Assert.Single(store.Data.Chats).WorktreePath);
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Create_ExplicitLocalOverride_WinsOverProjectWorktreeDefault()
    {
        using var session = HeadlessTestSession.Start();
        var tempDir = Path.Combine(Path.GetTempPath(), "Lumi-orch-local-override-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var project = new Project
            {
                Name = "Code",
                WorkingDirectory = tempDir,
                DefaultNewChatsUseWorktree = true
            };
            var data = CreateData();
            data.Projects.Add(project);
            var (store, registry, sessionStore) = CreateEnvironment(data);
            using (registry)
            using (sessionStore)
            using (var service = new ChatOrchestrationService(store, registry, sessionStore))
            {
                sessionStore.OrchestrationService = service;

                var result = await RunAsync(
                    session,
                    service,
                    "create",
                    title: "Local override",
                    project: "Code",
                    worktree: false);

                Assert.DoesNotContain("worktree was requested", result, StringComparison.OrdinalIgnoreCase);
                Assert.Null(Assert.Single(store.Data.Chats).WorktreePath);
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Send_WithoutMessage_ReturnsValidationError()
    {
        using var session = HeadlessTestSession.Start();
        var target = new Chat { Title = "Worker" };
        var (store, registry, sessionStore) = CreateEnvironment(CreateData(target));
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            var result = await RunAsync(session, service, "send", identifier: target.Id.ToString());

            Assert.Contains("message is required", result);
        }
    }

    [Fact]
    public async Task Send_ToOwnChat_IsRejected()
    {
        using var session = HeadlessTestSession.Start();
        var self = new Chat { Title = "Manager chat" };
        var (store, registry, sessionStore) = CreateEnvironment(CreateData(self));
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            var result = await RunAsync(
                session, service, "send",
                identifier: self.Id.ToString(),
                message: "loop to myself",
                sourceChatId: self.Id);

            Assert.Contains("own chat", result);
        }
    }

    [Fact]
    public async Task Status_UnknownChat_ReturnsNotFound()
    {
        using var session = HeadlessTestSession.Start();
        var (store, registry, sessionStore) = CreateEnvironment(CreateData());
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            var result = await RunAsync(session, service, "status", identifier: Guid.NewGuid().ToString());

            Assert.Contains("No chat found", result);
        }
    }

    [Fact]
    public async Task Status_ReportsCountsAndLatestReply()
    {
        using var session = HeadlessTestSession.Start();
        var chat = new Chat { Title = "Investigation" };
        chat.Messages.Add(new ChatMessage { Role = "user", Content = "Look into the flake." });
        chat.Messages.Add(new ChatMessage { Role = "tool", Content = "", ToolName = "powershell", ToolStatus = "Completed" });
        chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Root cause is a race in the scheduler." });
        var (store, registry, sessionStore) = CreateEnvironment(CreateData(chat));
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            var result = await RunAsync(session, service, "status", identifier: chat.Id.ToString());

            Assert.Contains("Latest Lumi reply", result);
            Assert.Contains("Root cause is a race", result);
            Assert.Contains("Recent tool activity", result);
            Assert.Contains("Messages: 3", result);
        }
    }

    [Fact]
    public async Task Edit_MovesOpenChatAndCanClearItsProjectWithoutChangingItsIdentity()
    {
        using var session = HeadlessTestSession.Start();
        var oldProject = new Project { Name = "Old project" };
        var destination = new Project { Name = "New project" };
        var chat = new Chat { Title = "Worker", ProjectId = oldProject.Id };
        var data = CreateData(chat);
        data.Projects.AddRange([oldProject, destination]);
        var (store, registry, sessionStore) = CreateEnvironment(data);
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            ChatViewModel? openSurface = null;
            await session.Dispatch(async () => { openSurface = await sessionStore.AcquireChatAsync(chat); }, CancellationToken.None);
            Assert.NotNull(openSurface);
            var failure = await RunAsync(session, service, "edit", chat.Id.ToString(),
                title: "Not applied", project: "Missing");
            Assert.Contains("No project matches", failure);
            Assert.Equal("Worker", chat.Title);
            Assert.Equal(oldProject.Id, chat.ProjectId);

            var moved = await RunAsync(session, service, "edit", chat.Id.ToString(), project: destination.Name);
            Assert.Contains(destination.Name, moved);
            Assert.Equal(destination.Id, chat.ProjectId);
            Assert.Equal(destination.Id.ToString(), openSurface.SelectedProjectValue);
            Assert.Same(chat, Assert.Single(data.Chats));

            var cleared = await RunAsync(session, service, "edit", chat.Id.ToString(), clearProject: true);
            Assert.Contains("removed from its project", cleared);
            Assert.Null(chat.ProjectId);
            Assert.Null(openSurface.SelectedProjectValue);
        }
    }

    [Theory]
    [InlineData("Research", "Parallel")]
    [InlineData("Autopilot", "Unknown")]
    public async Task Create_RejectsInvalidStrategyBeforeCreatingAChat(string first, string second)
    {
        using var session = HeadlessTestSession.Start();
        var (store, registry, sessionStore) = CreateEnvironment(CreateData());
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            var result = await RunAsync(session, service, "create", message: "Start work", strategy: [first, second]);

            Assert.Contains("Research on its own", result);
            Assert.Empty(store.Data.Chats);
        }
    }

    [Fact]
    public async Task Send_FireAndForget_ReleasesBusyStateAfterRunCompletes()
    {
        using var session = HeadlessTestSession.Start();
        var target = new Chat { Title = "Steady worker" };
        var (store, registry, sessionStore) = CreateEnvironment(CreateData(target));

        var sends = 0;
        Func<ChatViewModel, Chat, string, string, string?, string?, ChatRunOptions, CancellationToken, Task> completingSend =
            (_, _, _, _, _, _, _, _) => { Interlocked.Increment(ref sends); return Task.CompletedTask; };

        var firstBusyRejected = false;
        var secondBusyRejected = false;
        Exception? failure = null;

        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore, sendOverride: completingSend))
        {
            sessionStore.OrchestrationService = service;

            // Drive two sequential sends + drains inside a single UI-thread dispatch so the run's post-yield
            // continuation is pumped deterministically (awaiting WaitForRunsAsync yields to the dispatcher).
            await session.Dispatch(async () =>
            {
                try
                {
                    var first = await service.ManageChatsAsync("send", identifier: target.Id.ToString(), message: "one");
                    firstBusyRejected = first.Contains("already running", StringComparison.Ordinal);
                    await service.WaitForRunsAsync();

                    var second = await service.ManageChatsAsync("send", identifier: target.Id.ToString(), message: "two");
                    secondBusyRejected = second.Contains("already running", StringComparison.Ordinal);
                    await service.WaitForRunsAsync();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }, CancellationToken.None);
        }

        Assert.Null(failure);
        Assert.False(firstBusyRejected);
        // Under the _runs ordering bug a synchronously-completing run leaked a stale busy entry, so the
        // second send would be wrongly rejected as "already running".
        Assert.False(secondBusyRejected);
        Assert.Equal(2, sends);
    }

    [Fact]
    public async Task Send_ForwardsModelEffortAndCombinedStrategyToSendPath()
    {
        using var session = HeadlessTestSession.Start();
        var target = new Chat { Title = "Worker" };
        var (store, registry, sessionStore) = CreateEnvironment(CreateData(target));

        string? capturedModel = null;
        string? capturedEffort = null;
        var capturedStrategy = ChatRunOptions.None;
        var captured = 0;
        Func<ChatViewModel, Chat, string, string, string?, string?, ChatRunOptions, CancellationToken, Task> capturingSend =
            (_, _, _, _, model, effort, strategy, _) =>
            {
                capturedModel = model;
                capturedEffort = effort;
                capturedStrategy = strategy;
                Interlocked.Increment(ref captured);
                return Task.CompletedTask;
            };

        Exception? failure = null;
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore, sendOverride: capturingSend))
        {
            sessionStore.OrchestrationService = service;
            await session.Dispatch(async () =>
            {
                try
                {
                    await service.ManageChatsAsync(
                        "send", identifier: target.Id.ToString(), message: "go",
                        model: "gpt-5.5", reasoningEffort: "high", strategy: ["autopilot", "Parallel"]);
                    await service.WaitForRunsAsync();
                }
                catch (Exception ex) { failure = ex; }
            }, CancellationToken.None);
        }

        Assert.Null(failure);
        Assert.Equal(1, captured);
        Assert.Equal("gpt-5.5", capturedModel);
        Assert.Equal("high", capturedEffort);
        Assert.Equal(ChatRunOptions.Autopilot | ChatRunOptions.Parallel, capturedStrategy);
    }

    [Fact]
    public async Task Send_WithoutOverride_ForwardsNullModelAndEffort()
    {
        using var session = HeadlessTestSession.Start();
        var target = new Chat { Title = "Worker" };
        var (store, registry, sessionStore) = CreateEnvironment(CreateData(target));

        string? capturedModel = "sentinel";
        string? capturedEffort = "sentinel";
        Func<ChatViewModel, Chat, string, string, string?, string?, ChatRunOptions, CancellationToken, Task> capturingSend =
            (_, _, _, _, model, effort, _, _) =>
            {
                capturedModel = model;
                capturedEffort = effort;
                return Task.CompletedTask;
            };

        Exception? failure = null;
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore, sendOverride: capturingSend))
        {
            sessionStore.OrchestrationService = service;
            await session.Dispatch(async () =>
            {
                try
                {
                    await service.ManageChatsAsync("send", identifier: target.Id.ToString(), message: "go");
                    await service.WaitForRunsAsync();
                }
                catch (Exception ex) { failure = ex; }
            }, CancellationToken.None);
        }

        Assert.Null(failure);
        Assert.Null(capturedModel);
        Assert.Null(capturedEffort);
    }

    [Fact]
    public async Task Send_WhenRunFailsSynchronously_DoesNotWedgeChatBusy()
    {
        using var session = HeadlessTestSession.Start();
        var target = new Chat { Title = "Flaky worker" };
        var (store, registry, sessionStore) = CreateEnvironment(CreateData(target));

        // A send that faults synchronously (an already-faulted task) reproduces the exact shape that used to
        // leak a permanent _runs entry: SendExternalMessageAsync throwing at its own busy-guard before its
        // first await, so RunCoreAsync's finally ran (removing nothing) before StartRun recorded the run.
        var sends = 0;
        Func<ChatViewModel, Chat, string, string, string?, string?, ChatRunOptions, CancellationToken, Task> failingSend =
            (_, _, _, _, _, _, _, _) => { Interlocked.Increment(ref sends); return Task.FromException(new InvalidOperationException("boom")); };

        var secondBusyRejected = false;
        Exception? failure = null;

        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore, sendOverride: failingSend))
        {
            sessionStore.OrchestrationService = service;

            await session.Dispatch(async () =>
            {
                try
                {
                    _ = await service.ManageChatsAsync("send", identifier: target.Id.ToString(), message: "go");
                    await service.WaitForRunsAsync();

                    // A synchronously-failing run must still leave the chat sendable — a second send is NOT
                    // rejected as "already running" (which would prove a stale busy entry wedged it forever).
                    var second = await service.ManageChatsAsync("send", identifier: target.Id.ToString(), message: "again");
                    secondBusyRejected = second.Contains("already running", StringComparison.Ordinal);
                    await service.WaitForRunsAsync();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }, CancellationToken.None);
        }

        Assert.Null(failure);
        Assert.False(secondBusyRejected);
        Assert.Equal(2, sends);
    }

    [Fact]
    public async Task UnknownAction_ReturnsGuidance()
    {
        using var session = HeadlessTestSession.Start();
        var (store, registry, sessionStore) = CreateEnvironment(CreateData());
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            var result = await RunAsync(session, service, "frobnicate");

            Assert.Contains("Unknown manage_chats action", result);
        }
    }

    [Fact]
    public async Task Create_InvokesOnChatLinkedWithCreatedChat()
    {
        using var session = HeadlessTestSession.Start();
        var (store, registry, sessionStore) = CreateEnvironment(CreateData());
        using (registry)
        using (sessionStore)
        using (var service = new ChatOrchestrationService(store, registry, sessionStore))
        {
            sessionStore.OrchestrationService = service;

            (Guid Id, string Title)? captured = null;
            Exception? failure = null;
            await session.Dispatch(async () =>
            {
                try
                {
                    await service.ManageChatsAsync(
                        "create",
                        title: "Linky",
                        onChatLinked: (id, title) => captured = (id, title),
                        cancellationToken: CancellationToken.None);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }, CancellationToken.None);

            Assert.Null(failure);
            var created = Assert.Single(store.Data.Chats);
            Assert.NotNull(captured);
            Assert.Equal(created.Id, captured!.Value.Id);
            Assert.Equal("Linky", captured.Value.Title);
        }
    }

    [Fact]
    public async Task AcquireChat_WithoutConfigure_SeedsModelCatalogFromPopulatedSurface()
    {
        // Regression guard for the effort-override drop on orchestrated sends. Orchestration executors
        // are resolved via AcquireChatAsync with NO configure callback (unlike MainViewModel, which always
        // passes PrepareChatSurface -> CopyModelCatalogFrom). Without seeding, such surfaces start with an
        // empty reasoning-effort catalog, so ModelSelectionHelper.NormalizeEffort() returns null and a
        // per-send reasoning-effort override (manage_chats) is silently dropped even though the model is
        // preserved. CreateTrackedSurface must copy the catalog from an already-populated surface.
        using var session = HeadlessTestSession.Start();
        var seedChat = new Chat { Title = "Seed" };
        var targetChat = new Chat { Title = "Target" };
        var (store, registry, sessionStore) = CreateEnvironment(CreateData(seedChat, targetChat));

        string[]? seedModels = null;
        string[]? acquiredModels = null;
        string[]? acquiredQualityLevels = null;
        Exception? failure = null;

        using (registry)
        using (sessionStore)
        {
            await session.Dispatch(async () =>
            {
                try
                {
                    // Populate a first tracked surface's catalog (mirrors the primary window's _chatVM).
                    var seed = await sessionStore.AcquireChatAsync(seedChat);
                    seed.UpdateModelCapabilities([CreateModelWithEfforts("test-model")]);
                    seed.AvailableModels.Add("test-model");
                    seedModels = seed.AvailableModels.ToArray();

                    // Orchestration path: acquire WITHOUT a configure callback.
                    var acquired = await sessionStore.AcquireChatAsync(targetChat);
                    acquiredModels = acquired.AvailableModels.ToArray();

                    // Setting SelectedModel recomputes QualityLevels from the (copied) effort catalog.
                    // An empty catalog would yield no quality levels -> the effort-override bug.
                    acquired.SelectedModel = "test-model";
                    acquiredQualityLevels = acquired.QualityLevels;
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }, CancellationToken.None);
        }

        Assert.Null(failure);
        Assert.NotNull(seedModels);
        Assert.NotNull(acquiredModels);
        Assert.Contains("test-model", acquiredModels!);
        Assert.Equal(seedModels, acquiredModels);
        Assert.NotNull(acquiredQualityLevels);
        Assert.Equal(3, acquiredQualityLevels!.Length);
    }

    [Theory]
    [InlineData(ChatLifecycleEventTypes.Idle, nameof(ChatOrchestrationService.ExternalTurnOutcomeKind.Completed))]
    [InlineData(ChatLifecycleEventTypes.Error, nameof(ChatOrchestrationService.ExternalTurnOutcomeKind.Failed))]
    [InlineData(ChatLifecycleEventTypes.Aborted, nameof(ChatOrchestrationService.ExternalTurnOutcomeKind.Interrupted))]
    public async Task WaitForExternalTurnCompletionAsync_WaitsUntilTerminalLifecycleEvent(
        string terminalEvent,
        string expectedKindName)
    {
        var expectedKind = Enum.Parse<ChatOrchestrationService.ExternalTurnOutcomeKind>(expectedKindName);
        var chat = new Chat { Title = "Worker" };
        var events = new ChatEventHub();
        var busy = false;

        var waitTask = ChatOrchestrationService.WaitForExternalTurnCompletionAsync(
            chat,
            events,
            isStillBusy: () => busy,
            dispatchAsync: markTurnStarted =>
            {
                // Stale terminal event from a previous turn before this turn starts must be ignored.
                events.Publish(new ChatLifecycleEvent(chat.Id, chat.Title, ChatLifecycleEventTypes.Idle, DateTimeOffset.UtcNow));
                events.PublishReplyFinished(chat.Id, ChatReplyCompletionKind.Completed);
                chat.IsRunning = true;
                chat.IsSessionActive = true;
                busy = true;
                markTurnStarted();
                // Mirrors session.SendAsync returning immediately once Copilot accepts the prompt.
                return Task.CompletedTask;
            },
            CancellationToken.None);

        // Non-terminal events or events for other chats must not release the waiter prematurely.
        events.Publish(new ChatLifecycleEvent(chat.Id, chat.Title, ChatLifecycleEventTypes.TurnStart, DateTimeOffset.UtcNow));
        events.Publish(new ChatLifecycleEvent(Guid.NewGuid(), "Other", terminalEvent, DateTimeOffset.UtcNow));
        events.PublishReplyFinished(Guid.NewGuid(), ChatReplyCompletionKind.Completed);
        await Task.Delay(25);
        Assert.False(waitTask.IsCompleted);

        // Publish while chat/busy state is still active so completion is driven exclusively by OnLifecycleEvent.
        events.Publish(new ChatLifecycleEvent(chat.Id, chat.Title, terminalEvent, DateTimeOffset.UtcNow, "detail"));

        var outcome = await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(expectedKind, outcome.Kind);
        Assert.Equal("detail", outcome.Detail);
    }

    [Fact]
    public async Task WaitForExternalTurnCompletionAsync_CompletesWhenTerminalEventFiresDuringDispatch()
    {
        var chat = new Chat { Title = "Fast worker" };
        var events = new ChatEventHub();

        var outcome = await ChatOrchestrationService.WaitForExternalTurnCompletionAsync(
            chat,
            events,
            isStillBusy: () => true,
            dispatchAsync: markTurnStarted =>
            {
                chat.IsRunning = true;
                chat.IsSessionActive = true;
                markTurnStarted();
                events.PublishReplyFinished(chat.Id, ChatReplyCompletionKind.Completed);
                return Task.CompletedTask;
            },
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(ChatOrchestrationService.ExternalTurnOutcomeKind.Completed, outcome.Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitForExternalTurnCompletionAsync_EndsForATurnStoppedDuringDispatchOnceTheChatIsFree(bool isStopping)
    {
        var chat = new Chat { Title = "Stopped worker" };
        var executorState = new FakeExecutorState();
        var repliesRead = 0;

        var waitTask = ChatOrchestrationService.WaitForExternalTurnCompletionAsync(
            chat,
            new ChatEventHub(),
            isStillBusy: () => false,
            dispatchAsync: markTurnStarted =>
            {
                // Stopped before Copilot answers the send, so no event is left to end the wait.
                markTurnStarted();
                return Task.CompletedTask;
            },
            CancellationToken.None,
            executorState: executorState,
            isStopping: () => isStopping,
            wasStopRequested: () => true,
            onReplyEnded: _ => repliesRead++);

        if (isStopping)
        {
            await Task.Delay(25);
            Assert.False(waitTask.IsCompleted);
            isStopping = false;
            executorState.RaiseStopFinished();
        }

        var outcome = await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(ChatOrchestrationService.ExternalTurnOutcomeKind.Interrupted, outcome.Kind);
        Assert.Equal(1, repliesRead);
    }

    [Fact]
    public async Task WaitForExternalTurnCompletionAsync_CompletesAtReplyFinishedWhileBackgroundSessionWorkRemainsActive()
    {
        // On the UI thread, as in the app: a chat stops running just before its reply is announced, and only the
        // announcement tells a finished reply from one that was cut short.
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var chat = new Chat { Title = "Background worker" };
            var events = new ChatEventHub();
            var busy = false;
            var lifecycleEvents = new List<ChatLifecycleEvent>();
            events.EventPublished += lifecycleEvents.Add;

            var waitTask = ChatOrchestrationService.WaitForExternalTurnCompletionAsync(
                chat,
                events,
                isStillBusy: () => busy,
                dispatchAsync: markTurnStarted =>
                {
                    chat.IsRunning = true;
                    chat.IsSessionActive = true;
                    busy = true;
                    markTurnStarted();
                    return Task.CompletedTask;
                },
                CancellationToken.None);

            // Mirrors AssistantIdleEvent finalizing the reply while a background subagent or shell keeps the session active.
            busy = false;
            chat.IsRunning = false;
            events.PublishReplyFinished(chat.Id, ChatReplyCompletionKind.Completed);

            var outcome = await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(ChatOrchestrationService.ExternalTurnOutcomeKind.Completed, outcome.Kind);
            Assert.True(chat.IsSessionActive);
            Assert.DoesNotContain(lifecycleEvents, e => e.EventType == ChatLifecycleEventTypes.Idle);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task WaitForExternalTurnCompletionAsync_PropagatesInterruptedReplyFinished()
    {
        var chat = new Chat { Title = "Interrupted worker" };
        var events = new ChatEventHub();
        var busy = false;

        var waitTask = ChatOrchestrationService.WaitForExternalTurnCompletionAsync(
            chat,
            events,
            isStillBusy: () => busy,
            dispatchAsync: markTurnStarted =>
            {
                chat.IsRunning = true;
                chat.IsSessionActive = true;
                busy = true;
                markTurnStarted();
                return Task.CompletedTask;
            },
            CancellationToken.None);

        events.PublishReplyFinished(chat.Id, ChatReplyCompletionKind.Interrupted, "Stopped");
        busy = false;
        chat.IsRunning = false;

        var outcome = await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(ChatOrchestrationService.ExternalTurnOutcomeKind.Interrupted, outcome.Kind);
        Assert.Equal("Stopped", outcome.Detail);
    }

    [Fact]
    public async Task WaitForExternalTurnCompletionAsync_CompletesWhenPausedChatClearsExecutorBusyAfterChatStopsRunning()
    {
        var chat = new Chat { Title = "Paused worker" };
        var events = new ChatEventHub();
        var executorState = new FakeExecutorState();
        var runtimeBusy = false;

        var waitTask = ChatOrchestrationService.WaitForExternalTurnCompletionAsync(
            chat,
            events,
            isStillBusy: () => runtimeBusy || executorState.IsBusy || executorState.IsStreaming,
            dispatchAsync: markTurnStarted =>
            {
                chat.IsRunning = true;
                chat.IsSessionActive = true;
                runtimeBusy = true;
                executorState.IsBusy = true;
                executorState.IsStreaming = true;
                markTurnStarted();
                return Task.CompletedTask;
            },
            CancellationToken.None,
            executorState: executorState);

        await Task.Delay(25);
        Assert.False(waitTask.IsCompleted);

        // Mirrors StopGenerationWithIntentAsync(preservePause: true) on a displayed or background-surface chat:
        // pause suppresses Idle/Aborted publication, Chat.IsRunning turns false before ChatViewModel.IsBusy,
        // and kept detached shells may leave Chat.IsSessionActive true.
        chat.IsPaused = true;
        chat.IsPausePending = true;
        runtimeBusy = false;
        chat.IsRunning = false;
        events.PublishReplyFinished(chat.Id, ChatReplyCompletionKind.Completed);
        await Task.Delay(25);
        Assert.False(waitTask.IsCompleted);

        executorState.IsBusy = false;
        executorState.IsStreaming = false;
        await Task.Delay(25);
        // Must not settle while StopRemainingSessionTasksAsync is still pending (pause could still roll back).
        Assert.False(waitTask.IsCompleted);

        chat.IsPausePending = false;
        var outcome = await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(ChatOrchestrationService.ExternalTurnOutcomeKind.Interrupted, outcome.Kind);
    }

    [Fact]
    public async Task WaitForExternalTurnCompletionAsync_DoesNotSettleDuringSwitchNowModelSwitch()
    {
        var chat = new Chat { Title = "Model switch worker" };
        var events = new ChatEventHub();
        var busy = false;
        var switchingModel = false;
        Action<Guid>? modelSwitchChanged = null;

        var waitTask = ChatOrchestrationService.WaitForExternalTurnCompletionAsync(
            chat,
            events,
            isStillBusy: () => busy,
            dispatchAsync: markTurnStarted =>
            {
                chat.IsRunning = true;
                chat.IsSessionActive = true;
                busy = true;
                markTurnStarted();
                return Task.CompletedTask;
            },
            CancellationToken.None,
            isSwitchingModel: () => switchingModel,
            subscribeModelSwitchChanged: handler =>
            {
                modelSwitchChanged += handler;
                return () => modelSwitchChanged -= handler;
            });

        // Mirrors TrySwitchModelNowAsync: pause half completes while IsSwitchingModel is true.
        switchingModel = true;
        chat.IsPaused = true;
        busy = false;
        chat.IsRunning = false;
        chat.IsSessionActive = false;
        events.PublishReplyFinished(chat.Id, ChatReplyCompletionKind.Interrupted, "Switch in progress");
        events.Publish(new ChatLifecycleEvent(chat.Id, chat.Title, ChatLifecycleEventTypes.Aborted, DateTimeOffset.UtcNow));
        await Task.Delay(25);
        Assert.False(waitTask.IsCompleted);

        // Mirrors resume half starting the turn on the new model before IsSwitchingModel clears.
        chat.IsPaused = false;
        chat.IsRunning = true;
        chat.IsSessionActive = true;
        busy = true;
        switchingModel = false;
        modelSwitchChanged?.Invoke(chat.Id);
        await Task.Delay(25);
        Assert.False(waitTask.IsCompleted);

        // If a subsequent switch fails to resume and leaves the chat paused, clearing IsSwitchingModel settles it.
        switchingModel = true;
        chat.IsPaused = true;
        busy = false;
        chat.IsRunning = false;
        await Task.Delay(25);
        Assert.False(waitTask.IsCompleted);

        switchingModel = false;
        modelSwitchChanged?.Invoke(chat.Id);
        var outcome = await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(ChatOrchestrationService.ExternalTurnOutcomeKind.Interrupted, outcome.Kind);
    }

    [Fact]
    public async Task WaitForExternalTurnCompletionAsync_CompletesWhenSessionCleanupEndsRunningChat()
    {
        var chat = new Chat { Title = "Deleted worker", IsRunning = true, IsSessionActive = true };
        var data = CreateData(chat);
        using var session = HeadlessTestSession.Start();
        Exception? failure = null;

        await session.Dispatch(async () =>
        {
            try
            {
                var dataStore = new DataStore(data);
                using var chatVm = new ChatViewModel(dataStore, TestCopilot.Shared);
                await chatVm.LoadChatAsync(chat);

                // Seed live runtime state as SendExternalMessageAsync does when a turn is in flight.
                var getRuntime = typeof(ChatViewModel).GetMethod(
                    "GetOrCreateRuntimeState",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(getRuntime);
                var runtime = getRuntime!.Invoke(chatVm, [chat.Id])!;
                runtime.GetType().GetProperty("IsBusy")!.SetValue(runtime, true);

                var waitTask = ChatOrchestrationService.WaitForExternalTurnCompletionAsync(
                    chat,
                    chatVm.ChatEvents,
                    isStillBusy: () => chatVm.IsAssistantBusy(chat.Id),
                    dispatchAsync: markTurnStarted =>
                    {
                        markTurnStarted();
                        return Task.CompletedTask;
                    },
                    CancellationToken.None,
                    executorState: chatVm);

                await Task.Delay(25);
                Assert.False(waitTask.IsCompleted);

                // Mirrors PerformDeleteChatAsync: ClearChat + CleanupSession without publishing a lifecycle event.
                chatVm.ClearChat();
                chatVm.CleanupSession(chat.Id);

                var outcome = await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(ChatOrchestrationService.ExternalTurnOutcomeKind.Interrupted, outcome.Kind);
                Assert.False(chat.IsRunning);
                Assert.False(chat.IsSessionActive);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }, CancellationToken.None);

        Assert.Null(failure);
    }

    [Fact]
    public async Task WaitForExternalTurnCompletionAsync_ReturnsQueuedImmediatelyWhenTurnWasQueuedWithoutStarting()
    {
        var chat = new Chat { Title = "Queued worker" };
        var events = new ChatEventHub();

        var outcome = await ChatOrchestrationService.WaitForExternalTurnCompletionAsync(
            chat,
            events,
            isStillBusy: () => true,
            dispatchAsync: _ => Task.CompletedTask,
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(ChatOrchestrationService.ExternalTurnOutcomeKind.Queued, outcome.Kind);
    }

    [Fact]
    public void DescribeReply_DistinguishesQueuedInterruptedFailedAndCompletedAndScopesToDelegatedTurn()
    {
        var earlierUser = new ChatMessage { Role = "user", Content = "Earlier question" };
        var earlierAssistant = new ChatMessage { Role = "assistant", Content = "Earlier turn answer" };
        var earlierError = new ChatMessage { Role = "error", Content = "Earlier turn error" };
        var delegatedUser = new ChatMessage { Role = "user", Content = "Delegated prompt" };
        var chat = new Chat
        {
            Title = "Scoped worker",
            Messages = [earlierUser, earlierAssistant, earlierError, delegatedUser]
        };

        // Queued send must never report turn completion or leak earlier-turn text.
        var queued = ChatOrchestrationService.DescribeReply(
            chat,
            new ChatOrchestrationService.ExternalTurnOutcome(ChatOrchestrationService.ExternalTurnOutcomeKind.Queued),
            delegatedUser.Id);
        Assert.Contains("queued this message behind active session work", queued);
        Assert.Contains("did not start a turn", queued);
        Assert.DoesNotContain("finished", queued, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Earlier turn answer", queued);
        Assert.DoesNotContain("Earlier turn error", queued);

        // Interrupted before any new text must never report completion or leak earlier-turn text.
        var interruptedEmpty = ChatOrchestrationService.DescribeReply(
            chat,
            new ChatOrchestrationService.ExternalTurnOutcome(ChatOrchestrationService.ExternalTurnOutcomeKind.Interrupted, "Run aborted"),
            delegatedUser.Id);
        Assert.Contains("was interrupted before completing this turn (Run aborted)", interruptedEmpty);
        Assert.Contains("produced no new reply", interruptedEmpty);
        Assert.DoesNotContain("finished", interruptedEmpty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Earlier turn answer", interruptedEmpty);
        Assert.DoesNotContain("Earlier turn error", interruptedEmpty);

        // Failed without a new error message uses the outcome detail and never leaks earlier turns.
        var failed = ChatOrchestrationService.DescribeReply(
            chat,
            new ChatOrchestrationService.ExternalTurnOutcome(ChatOrchestrationService.ExternalTurnOutcomeKind.Failed, "Request failed"),
            delegatedUser.Id);
        Assert.Contains("ended this turn with an error", failed);
        Assert.Contains("Error details:\nRequest failed", failed);
        Assert.DoesNotContain("Earlier turn answer", failed);
        Assert.DoesNotContain("Earlier turn error", failed);

        // Completed with no assistant message after delegatedUser must not fall back to earlier turns.
        var completedEmpty = ChatOrchestrationService.DescribeReply(
            chat,
            new ChatOrchestrationService.ExternalTurnOutcome(ChatOrchestrationService.ExternalTurnOutcomeKind.Completed),
            delegatedUser.Id);
        Assert.Contains("finished this turn.\nIt produced no text reply", completedEmpty);
        Assert.DoesNotContain("Earlier turn answer", completedEmpty);

        // Missing delegated message id must also refuse to fall back to earlier turns.
        var missingAnchor = ChatOrchestrationService.DescribeReply(
            chat,
            new ChatOrchestrationService.ExternalTurnOutcome(ChatOrchestrationService.ExternalTurnOutcomeKind.Completed),
            Guid.NewGuid());
        Assert.Contains("finished this turn.\nIt produced no text reply", missingAnchor);
        Assert.DoesNotContain("Earlier turn answer", missingAnchor);

        // Partial text appended after delegatedUser is surfaced for interrupted runs.
        var partialAssistant = new ChatMessage { Role = "assistant", Content = "Partial delegated reply" };
        chat.Messages.Add(partialAssistant);
        var interruptedPartial = ChatOrchestrationService.DescribeReply(
            chat,
            new ChatOrchestrationService.ExternalTurnOutcome(ChatOrchestrationService.ExternalTurnOutcomeKind.Interrupted, "Stopped"),
            delegatedUser.Id);
        Assert.Contains("was interrupted before completing this turn (Stopped)", interruptedPartial);
        Assert.Contains("Partial delegated reply", interruptedPartial);
        Assert.DoesNotContain("Earlier turn answer", interruptedPartial);

        // In-turn steer + reply remain in scope, while a subsequent independent turn is excluded.
        chat.Messages.Add(new ChatMessage
        {
            Role = "user",
            Content = "In-turn steer",
            SteerDelivery = MessageSteerState.Steered
        });
        chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Final delegated reply" });
        chat.Messages.Add(new ChatMessage { Role = "user", Content = "Later unrelated turn" });
        chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Later turn reply" });

        var completedScoped = ChatOrchestrationService.DescribeReply(
            chat,
            new ChatOrchestrationService.ExternalTurnOutcome(ChatOrchestrationService.ExternalTurnOutcomeKind.Completed),
            delegatedUser.Id);
        Assert.Contains("finished this turn", completedScoped);
        Assert.Contains("Final delegated reply", completedScoped);
        Assert.DoesNotContain("Earlier turn answer", completedScoped);
        Assert.DoesNotContain("Later turn reply", completedScoped);
    }

    private sealed class FakeExecutorState : INotifyPropertyChanged
    {
        private bool _isBusy;
        private bool _isStreaming;

        public event PropertyChangedEventHandler? PropertyChanged;

        public void RaiseStopFinished()
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChatViewModel.IsSessionActive)));

        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                if (_isBusy == value)
                    return;
                _isBusy = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChatViewModel.IsBusy)));
            }
        }

        public bool IsStreaming
        {
            get => _isStreaming;
            set
            {
                if (_isStreaming == value)
                    return;
                _isStreaming = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChatViewModel.IsStreaming)));
            }
        }
    }

    private static ModelInfo CreateModelWithEfforts(string id)
        => new()
        {
            Id = id,
            Name = id,
            SupportedReasoningEfforts = ["low", "medium", "high"],
            DefaultReasoningEffort = "high",
            Capabilities = new ModelCapabilities
            {
                Limits = new ModelLimits { MaxContextWindowTokens = 128_000 },
                Supports = new ModelSupports()
            }
        };
}
