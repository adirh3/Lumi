using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Acp;
using Lumi.Services.Context;
using Lumi.Services.LocalApi;
using Lumi.Services.MyLumi;
using Lumi.Services.Onboarding;
using Lumi.Services.Permissions;
using Lumi.Services.Remote;
using Lumi.Services.Storage;
using Lumi.ViewModels;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;
using StrataTheme.Controls;
using Xunit;
using ChatMessage = Lumi.Models.ChatMessage;
using McpServer = Lumi.Models.McpServer;
using Skill = Lumi.Models.Skill;

namespace Lumi.Tests;

/// <summary>Chats that run on an agent other than Copilot, through the chat's own view model.</summary>
[Collection("Headless UI")]
public sealed class AcpAgentTests
{
    private static ChatViewModel CreateSurface(AppData data, params AgentRuntime[] agents) =>
        new(new VoiceInputService(), new DataStore(data), TestCopilot.Shared,
            agentRuntimes: new AgentRuntimeRegistry(TestCopilot.Shared, agents));

    private static ChatSessionStore WithoutCopilot(AppData data, ChatSurfaceRegistry surfaces, AgentRuntimeRegistry runtimes) =>
        new(new DataStore(data), null, surfaces, static (vm, chat) => vm.LoadChatAsync(chat), agentRuntimes: runtimes);

    private static AgentRuntime Local(AcpAgentService service) => new("local", "Local", service);

    internal static ModelCatalogCache ProCatalog(Task? ready = null) => new(async _ =>
    {
        await (ready ?? Task.CompletedTask);
        return new ModelCatalogSnapshot([new ModelInfo { Id = "pro", Name = "Pro", SupportedReasoningEfforts = ["medium", "xhigh"], DefaultReasoningEffort = "medium" }],
            ModelCatalogCache.Empty);
    });

    private static async Task OnUiAsync(Func<Task> exercise)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() => exercise().WaitAsync(TimeSpan.FromSeconds(60)), CancellationToken.None);
    }

    private static Task WithPeerAsync(Func<ChatViewModel, AppData, Task> exercise, AcpAgentService? service = null, params McpServer[] connectors) => OnUiAsync(async () =>
    {
        var data = new AppData { Settings = new() { AutoSaveChats = false, NotificationsEnabled = false }, McpServers = [.. connectors] };
        var agent = Local(service ?? AcpPeer.Service());
        using var vm = CreateSurface(data, agent);
        vm.SelectedModel = agent.Selection();
        await exercise(vm, data);
    });

    /// <summary>The main window's view model. By default its agent lists one model and is never started.</summary>
    private static Task WithMainAsync(AppData data, Func<MainViewModel, DataStore, Task> exercise, AcpAgentService? service = null) => OnUiAsync(async () =>
    {
        data.Settings.AutoSaveChats = data.Settings.AutoGenerateTitles = false;
        var store = new DataStore(data);
        using var surfaces = new ChatSurfaceRegistry();
        var agent = Local(service ?? new AcpAgentService("must-not-start") { Catalog = ProCatalog() });
        using var sessions = new ChatSessionStore(store, TestCopilot.Shared, surfaces, static (vm, chat) => vm.LoadChatAsync(chat),
            agentRuntimes: new AgentRuntimeRegistry(TestCopilot.Shared, agent));
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), startBackgroundJobs: false,
            chatSurfaceRegistry: surfaces, chatSessionStore: sessions, initializeCopilotOnStartup: false);
        await main.ChatVM.RefreshModelCatalogCommand.ExecuteAsync(null);
        await exercise(main, store);
    });

    private static async Task WaitFor(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!ready())
        {
            await Task.Delay(10, timeout.Token);
            Dispatcher.UIThread.RunJobs();
        }
    }

    /// <summary>Sends as the composer does and waits for the reply to be over.</summary>
    private static async Task<string> SendAsync(ChatViewModel vm, string prompt)
    {
        vm.PromptText = prompt;
        await vm.SendMessageCommand.ExecuteAsync(null);
        await SettleAsync(vm);
        return vm.CurrentChat!.Messages.Last().Content;
    }

    private static Task SettleAsync(ChatViewModel vm) =>
        WaitFor(() => vm.CurrentChat is { } chat && !vm.IsBusy && !vm.IsChatBusy(chat.Id) && !vm.OwnsLiveChat(chat.Id));

    private static ErrorMessageItem LastError(ChatViewModel vm) =>
        vm.TranscriptTurns.SelectMany(turn => turn.Items).OfType<ErrorMessageItem>().Last();

    /// <summary>Takes a chat's session configuration instead of opening a session.</summary>
    internal class Recorder(AgentCapabilities capabilities) : IAgentService
    {
        public CreateSessionOptions? Configuration { get; private set; }
        public AgentCapabilities Capabilities => capabilities;
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ForceReconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> IsHealthyAsync(TimeSpan? timeout = null) => Task.FromResult(true);
        public Task<List<ModelInfo>> GetModelsAsync(CancellationToken ct = default) => Task.FromResult<List<ModelInfo>>([]);
        public Task<bool> RefreshModelCatalogAsync(bool force = false, CancellationToken ct = default) => Task.FromResult(false);
        public ModelCatalogSnapshot? CachedModelCatalog => null;
        public Task<AccountGetQuotaResult?> GetAccountQuotaAsync(CancellationToken ct = default) => Task.FromResult<AccountGetQuotaResult?>(null);
        public Task<IAgentSession> CreateSessionAsync(CreateSessionOptions config, CancellationToken ct = default)
        {
            Configuration = config;
            throw new InvalidOperationException("Recorded.");
        }
        public Task<IAgentSession> ResumeSessionAsync(string sessionId, ResumeSessionOptions config, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public SendRecovery GetSendRecovery(Exception error) => SendRecovery.None;
        public SendFailureClassification ClassifySendFailure(int? statusCode, string? errorType, string? message, bool hasTerminalOverride) =>
            new(SessionFailureDisposition.Fatal, IsImageError: false);
        public SendFailureClassification ClassifyPersistedSendFailure(SessionFailureDisposition? disposition, string? message) =>
            new(SessionFailureDisposition.Fatal, IsImageError: false);
    }

    /// <summary>Lumi's runtime as it holds one connector that wants the user to sign in. It leaves out any other.</summary>
    private sealed class SignInHost(string connector, McpServerStatus? initial = null) : Recorder(AgentCapabilities.Copilot), IAgentService, IAgentSession
    {
        private Action<SessionEvent>? _raised;
        private McpServerStatus _status = initial ?? McpServerStatus.NeedsAuth;

        public void SignIn()
        {
            _status = McpServerStatus.Connected;
            _raised?.Invoke(new SessionMcpServerStatusChangedEvent { Data = new() { ServerName = connector, Status = _status } });
        }

        Task<IAgentSession> IAgentService.OpenConnectorsAsync(SessionMcpOptions connectors, string? folder, CancellationToken ct) => Task.FromResult<IAgentSession>(this);
        public Task<McpServerList> ListMcpServersAsync(CancellationToken ct) => Task.FromResult(new McpServerList { Servers = [new() { Name = connector, Status = _status }] });
        public Task<IList<McpTools>> ListConnectorToolsAsync(string server, CancellationToken ct) => Task.FromResult<IList<McpTools>>([new() { Name = "find" }]);
        public Task<string> StartMcpOAuthLoginAsync(string server, Action signInWindowShown) => Task.FromResult("https://notes.test/sign-in");
        public IDisposable On<T>(Action<T> handler) where T : SessionEvent
        {
            void Hear(SessionEvent evt) { if (evt is T value) handler(value); }
            _raised += Hear;
            return new ActionDisposable(() => _raised -= Hear);
        }

        public IAgentService Service => this;
        public string SessionId => "connectors";
        public AgentModelOptions? ModelOptions => null;
        public Task ValidateAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SetModelAsync(string? model, SetModelOptions options, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> SendAsync(MessageOptions options, CancellationToken ct = default) => throw new NotSupportedException();
        public Task AbortAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int?> GetExpectedUserMessageCountAsync(int fallback, bool verifyWithLiveEvents, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => default;
    }

    [Fact]
    public Task AnyAgentIsGivenWhatCopilotIsGiven() => OnUiAsync(async () =>
    {
        var project = new Project
        {
            Name = "Fixture", Instructions = "PROJECT_RULES", WorkingDirectory = TestProfile.Root,
            ApprovalRules = [new() { Action = ApprovalRuleAction.Ask, Kind = ApprovalRuleKind.Command, Target = "npm publish" }]
        };
        var skill = new Skill { Name = "Word creator", Description = "Makes documents", Content = "WORD_STEPS" };
        var persona = new LumiAgent { Name = "Reviewer", SystemPrompt = "REVIEW_PERSONA" };
        var connector = new McpServer { Name = "Notes", Command = "notes-server" };
        var data = new AppData
        {
            Settings = new() { AutoSaveChats = false, UserName = "Ada", GlobalCustomInstructions = "ALWAYS_RULES", DefaultApprovalMode = ApprovalMode.AutoReview },
            Projects = [project], Agents = [persona], Skills = [skill], McpServers = [connector],
            Memories = [new() { Key = "Favourite colour", Content = "Cobalt", Source = MemorySources.Curator }],
            BackgroundJobs = [new() { Name = "Morning digest" }]
        };
        var copilot = new Recorder(AgentCapabilities.Copilot);
        var agent = new Recorder(new() { CanSteer = true });
        using var vm = new ChatViewModel(new VoiceInputService(), new DataStore(data), TestCopilot.Shared,
            agentRuntimes: new AgentRuntimeRegistry(copilot, new AgentRuntime("local", "Local", agent)));

        // Both prompts must describe the same chats, including their last-active timestamps.
        var others = new[] { null, "local" }.Select(other => new Chat
        {
            Title = $"Sibling on {other ?? "Copilot"}", ProjectId = project.Id, AgentRuntimeId = other, MessageCount = 2
        }).ToArray();

        async Task<CreateSessionOptions> ConfigurationAsync(string? runtime, Recorder recorder)
        {
            var chat = new Chat
            {
                AgentRuntimeId = runtime, ProjectId = project.Id, AgentId = persona.Id, ActiveSkillIds = [skill.Id],
                LastModelUsed = runtime is null ? "gpt-6-luna" : "agent:local:flash"
            };
            data.Chats = [chat, .. others];
            await Assert.ThrowsAsync<InvalidOperationException>(() => vm.EnsureSessionAsync(chat, CancellationToken.None));
            return recorder.Configuration!;
        }

        var expected = await ConfigurationAsync(null, copilot);
        var actual = await ConfigurationAsync("local", agent);

        static string Prompt(CreateSessionOptions options) => Regex.Replace(options.SystemMessage!.Content!, @"\d+:\d\d [AP]M", "now");
        Assert.Equal(Prompt(expected), Prompt(actual));
        foreach (var part in new[] { "ALWAYS_RULES", "PROJECT_RULES", "WORD_STEPS", "Cobalt", "Morning digest", "Ada", "Sibling on Copilot", "Sibling on local" })
            Assert.Contains(part, Prompt(actual));

        static string[] Tools(CreateSessionOptions options) => [.. options.Tools.Definitions!.Select(tool => tool.Name)];
        Assert.Equal(Tools(expected), Tools(actual));
        Assert.Contains("lumi_browser_open", Tools(actual));
        Assert.Contains("manage_jobs", Tools(actual));
        Assert.Contains("recall_memory", Tools(actual));

        Assert.Equal(persona.Name, actual.Agents.Selected);
        Assert.Contains("REVIEW_PERSONA", actual.Agents.Definitions!.Single(item => item.Name == persona.Name).Prompt);
        Assert.Equal(expected.Agents.Definitions!.Select(item => item.Prompt), actual.Agents.Definitions!.Select(item => item.Prompt));
        Assert.Equal((await expected.Skills.Provider!.ListSkillsAsync()).Select(item => item.Name),
            (await actual.Skills.Provider!.ListSkillsAsync()).Select(item => item.Name));
        Assert.Equal("notes-server", Assert.IsType<McpStdioServerConfig>(actual.Mcp.Servers!["Notes"]).Command);
        Assert.Contains("Notes", expected.Mcp.Servers!.Keys);
        Assert.Equal(expected.Policy.ManagedSettings!.Permissions!.Ask, actual.Policy.ManagedSettings!.Permissions!.Ask);
        // An agent's own reviewer wouldn't know of the project's rule, so there Auto-review asks.
        Assert.Equal((PermissionMode.Assisted, PermissionMode.Manual), (expected.Permissions.Mode, actual.Permissions.Mode));
        Assert.NotNull(actual.Hooks.Handlers?.OnPostToolUse);
        // Lumi's own GitHub token is for Copilot alone.
        Assert.DoesNotContain(actual.Mcp.Servers.Values.OfType<McpHttpServerConfig>(), server => server.Url.Contains("github", StringComparison.OrdinalIgnoreCase));
    });

    [SkippableFact]
    public Task AWholeConversationRunsWithoutCopilot() => OnUiAsync(async () =>
    {
        var project = new Project { Name = "Fixture", Instructions = "PROJECT_RULES", WorkingDirectory = TestProfile.Root };
        var data = new AppData
        {
            Settings = new() { AutoSaveChats = false, NotificationsEnabled = false, GlobalCustomInstructions = "ALWAYS_RULES" },
            Projects = [project], Skills = [new() { Name = "Word creator", Description = "Makes documents", Content = "WORD_STEPS" }]
        };
        var agent = Local(AcpPeer.Service());
        var runtimes = new AgentRuntimeRegistry(null, agent);
        using var surfaces = new ChatSurfaceRegistry();
        using var store = WithoutCopilot(data, surfaces, runtimes);
        var vm = store.AcquireDraft(project.Id);
        await vm.RefreshModelCatalogCommand.ExecuteAsync(null);
        vm.SelectedModel = Assert.Single(vm.ModelOptions, option => option.DisplayName == "Flash").Id;

        var instructions = await SendAsync(vm, "js{say(setup._meta.instructions)}js");
        Assert.Contains("ALWAYS_RULES", instructions);
        Assert.Contains("PROJECT_RULES", instructions);
        Assert.Contains("word-creator: Word creator: Makes documents", instructions);
        var chat = Assert.Single(data.Chats);
        Assert.Contains("WORD_STEPS", await SendAsync(vm, "js{say(await call('skill',{skill:'word-creator'}))}js"));
        Assert.Contains(chat.Messages.SelectMany(message => message.ActiveSkills), skill => skill.Name.Contains("Word", StringComparison.OrdinalIgnoreCase));
        var session = vm.CachedSession(chat.Id)!;
        Assert.Same(agent.Service, session.Service);
        Assert.Equal((agent.Id, "original", null), (chat.AgentRuntimeId, chat.AgentSessionId, chat.CopilotSessionId));

        vm.PromptText = "js{say('Half'); await sleep(60000)}js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => vm.Messages.Any(message => message is { IsStreaming: true, Content: "Half" }));
        await vm.StopGenerationCommand.ExecuteAsync(null);
        await SettleAsync(vm);
        Assert.True(Assert.Single(chat.Messages, message => message.Content == "Half").IsInterrupted);
        await store.ReleaseIdleSessionsAsync(DateTimeOffset.UtcNow.AddDays(1));
        await vm.AwaitPendingSessionReleaseAsync(chat.Id, CancellationToken.None);
        Assert.False(session.IsConnected);

        using var reopenedStore = WithoutCopilot(data, surfaces, runtimes);
        var reopened = await reopenedStore.AcquireChatAsync(chat);
        Assert.Equal("session/resume original true", await SendAsync(reopened,
            "js{say(setup.method+' '+setup.sessionId+' '+setup._meta.instructions.includes('ALWAYS_RULES'))}js"));
        Assert.DoesNotContain(chat.Messages, message => message.Role == "error");
    });

    [SkippableFact]
    public Task SkillsInFoldersReachAChatThatOpensBeforeCopilotsRuntimeIsUp() => OnUiAsync(async () =>
    {
        var root = Directory.CreateDirectory(Path.Combine(TestProfile.Root, "folders-" + Guid.NewGuid().ToString("N"))).FullName;
        async Task<string> SkillAsync(string folder, string name)
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, folder, name)).FullName;
            await File.WriteAllTextAsync(Path.Combine(directory, "SKILL.md"), $"---\nname: {name}\ndescription: About {name}\n---\nSTEPS_OF_{name}");
            return Path.GetDirectoryName(directory)!;
        }
        Directory.CreateDirectory(Path.Combine(root, "project", ".git"));
        var context = Directory.CreateDirectory(Path.Combine(root, "context")).FullName;
        await SkillAsync(Path.Combine("project", ".github", "skills"), "harbor");
        await SkillAsync(Path.Combine("context", ".github", "skills"), "lighthouse");
        var project = new Project { Name = "Fixture", WorkingDirectory = Path.Combine(root, "project"), AdditionalContextDirectories = [context] };
        var data = new AppData
        {
            Projects = [project],
            Settings = new() { AutoSaveChats = false, NotificationsEnabled = false, PersonalSkillDirectories = [await SkillAsync("mine", "tides")] }
        };
        // It finds the folders for every agent, and isn't signed in here.
        await using var copilot = new CopilotService();
        var agent = Local(AcpPeer.Service());
        using var vm = new ChatViewModel(new VoiceInputService(), new DataStore(data), copilot, agentRuntimes: new AgentRuntimeRegistry(copilot, agent));
        vm.SetProjectId(project.Id);
        vm.SelectedModel = agent.Selection();
        Assert.False(copilot.IsConnected);

        var instructions = await SendAsync(vm, "js{say(setup._meta.instructions)}js");
        foreach (var name in new[] { "harbor", "lighthouse", "tides" })
        {
            Assert.Contains($"- {name}: About {name}", instructions);
            Assert.Contains($"STEPS_OF_{name}", await SendAsync(vm, $"js{{say(await call('skill',{{skill:'{name}'}}))}}js"));
        }
    });

    [SkippableTheory]
    [InlineData("composer")]
    [InlineData("phone")]
    [InlineData("regenerate")]
    public Task ACopiedChatsNewSessionGetsItsConversationAndItsPickedSkill(string from) => OnUiAsync(async () =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(TestProfile.Root, "copied-" + Guid.NewGuid().ToString("N"), ".github", "skills", "harbor")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "SKILL.md"), "---\nname: harbor\ndescription: About harbors\n---\nSTEPS_OF_HARBOR");
        var project = new Project { Name = "Fixture", WorkingDirectory = Path.GetFullPath(Path.Combine(folder, "..", "..", "..")) };
        // A copy has the messages, and no session yet.
        var chat = new Chat
        {
            AgentRuntimeId = "local", LastModelUsed = "agent:local:flash", ProjectId = project.Id, ActiveExternalSkillNames = ["harbor"],
            Messages =
            [
                new() { Role = "user", Content = "Remember the color" }, new() { Role = "assistant", Content = "Cobalt" },
                new() { Role = "user", Content = "Which one?", Model = "agent:local:flash", ActiveSkills = [new() { Name = "harbor" }] }, new() { Role = "assistant", Content = "Which what?" }
            ]
        };
        var data = new AppData { Projects = [project], Chats = [chat], Settings = new() { AutoSaveChats = false, NotificationsEnabled = false } };
        using var vm = CreateSurface(data, Local(AcpPeer.Service()));
        await vm.LoadChatAsync(chat);
        await WaitFor(() => vm.ActiveSkillChips.Count == 1);

        if (from == "composer")
            await SendAsync(vm, "And now?");
        else if (from == "phone")
            await vm.SendExternalMessageAsync(chat, "And now?", "Adir");
        else
            await vm.ResendFromMessageAsync(chat.Messages.Last(message => message.Role == "user"), wasEdited: false);
        await SettleAsync(vm);
        // The agent repeats what it was given.
        var given = chat.Messages.Last().Content;
        Assert.Contains("Cobalt", given);
        Assert.Contains("STEPS_OF_HARBOR", given);
    });

    [SkippableFact]
    public Task AskFirstShowsTheChatsOwnCardsAndRemembersTheAnswer() => WithPeerAsync(async (vm, data) =>
    {
        data.Settings.DefaultApprovalMode = ApprovalMode.AskFirst;
        vm.PromptText = "js{say(await ask({kind:'execute',title:'npm test',rawInput:{command:'npm test'}}))}js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => vm.HasPendingPermissionRequests);
        var chat = vm.CurrentChat!;
        Assert.True(chat.IsAwaitingInput);
        // Another runtime's reconnect must not take this chat's card away.
        vm.ResetAfterReconnect(TestCopilot.Shared);
        var card = Assert.Single(vm.PendingPermissionRequests);
        Assert.Equal((ApprovalCardKind.Command, "npm test"), (card.Info.Kind, card.Info.Subject));
        await card.AllowForChatCommand.ExecuteAsync(null);
        await SettleAsync(vm);
        Assert.Equal("ok", chat.Messages.Last().Content);
        Assert.Equal((ApprovalRuleAction.Allow, "npm test"), (Assert.Single(chat.ApprovalRules).Action, chat.ApprovalRules[0].Target));
        Assert.Equal("ok", await SendAsync(vm, "js{say(await ask({kind:'execute',title:'npm test',rawInput:{command:'npm test -- --all'}}))}js"));

        // A change applies to the open session, not only to the next one.
        chat.ApprovalRules.Clear();
        chat.ApprovalRules.Add(new() { Action = ApprovalRuleAction.Never, Kind = ApprovalRuleKind.Command, Target = "npm" });
        await vm.ApplyApprovalPolicyAsync(chat);
        Assert.Equal("no", await SendAsync(vm, "js{say(await ask({kind:'execute',title:'npm test',rawInput:{command:'npm test'}}))}js"));
        Assert.Equal("failed: Never mind", await RejectAsync());

        async Task<string> RejectAsync()
        {
            vm.PromptText = "js{say(await call('manage_current_chat',{action:'get'}))}js";
            await vm.SendMessageCommand.ExecuteAsync(null);
            await WaitFor(() => vm.HasPendingPermissionRequests);
            var request = Assert.Single(vm.PendingPermissionRequests);
            Assert.Equal(ApprovalCardKind.LumiTool, request.Info.Kind);
            request.Feedback = "Never mind";
            await request.SendFeedbackCommand.ExecuteAsync(null);
            await SettleAsync(vm);
            return chat.Messages.Last().Content;
        }
    });

    [SkippableFact]
    public Task AnotherApprovalModeOpensTheConversationAgainWithTheNextMessage()
    {
        var strict = 0;
        return WithPeerAsync(async (vm, data) =>
        {
            const string state = "js{say([setup.method, setup.strict, state.mode].join())}js";
            async Task<string> SendInAsync(ApprovalMode mode)
            {
                vm.CurrentChat!.ApprovalMode = mode;
                await vm.ApplyApprovalPolicyAsync(vm.CurrentChat);
                return await SendAsync(vm, state);
            }

            data.Settings.DefaultApprovalMode = ApprovalMode.AutoReview;
            Assert.Equal("session/new,false,review", await SendAsync(vm, state));
            Assert.Equal(0, strict);
            Assert.Equal("session/resume,true,ask", await SendInAsync(ApprovalMode.AskFirst));
            var session = vm.CachedSession(vm.CurrentChat!.Id);
            Assert.Equal("session/resume,true,ask", await SendInAsync(ApprovalMode.FullAccess));
            // The reviewer doesn't know the chat's rules, so with one it doesn't take over.
            vm.CurrentChat.ApprovalRules.Add(new() { Action = ApprovalRuleAction.Never, Kind = ApprovalRuleKind.Command, Target = "rm" });
            Assert.Equal("session/resume,true,ask", await SendInAsync(ApprovalMode.AutoReview));
            Assert.Same(session, vm.CachedSession(vm.CurrentChat.Id));
            vm.CurrentChat.ApprovalRules.Clear();
            Assert.Equal("session/resume,false,review", await SendInAsync(ApprovalMode.AutoReview));
            Assert.Equal(1, strict);

            // A server it left running ends with its process. Its card says why, and the chat no longer counts it as running.
            var chat = vm.CurrentChat;
            vm.PromptText = "js{daemon('npm run dev'); say('Started.')}js";
            await vm.SendMessageCommand.ExecuteAsync(null);
            await WaitFor(() => !vm.IsBusy && vm.RunningSessionActivities.Count == 1);
            Assert.True(chat.IsSessionActive);
            chat.ApprovalMode = ApprovalMode.AskFirst;
            await vm.ApplyApprovalPolicyAsync(chat);
            await WaitFor(() => !chat.IsSessionActive && vm.RunningSessionActivities.Count == 0);
            Assert.Contains(Loc.Get("AgentRuntime_EndedForApprovals", "Local"), chat.Messages.Last(message => message.ToolName is not null).ToolOutput);
            Assert.Equal("session/resume,true,ask", await SendAsync(vm, state));
            Assert.Equal("session/resume,false,review", await SendInAsync(ApprovalMode.AutoReview));
        }, AcpPeer.Service(strict: () => strict++));
    }

    [SkippableTheory]
    [InlineData(ApprovalRuleAction.Never)]
    [InlineData(ApprovalRuleAction.Ask)]
    public Task ANewReadRuleStopsAnAgentThatCannotEnforceItUntilRestart(ApprovalRuleAction action) => WithPeerAsync(async (vm, data) =>
    {
        data.Settings.DefaultApprovalMode = ApprovalMode.AutoReview;
        vm.PromptText = "js{say('Half'); await sleep(60000)}js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => vm.Messages.Any(message => message.IsStreaming));
        var chat = vm.CurrentChat!;
        chat.ApprovalRules.Add(new() { Action = action, Kind = ApprovalRuleKind.ReadFiles, Target = "secrets" });
        await vm.ApplyApprovalPolicyAsync(chat);
        Assert.Null(vm.CachedSession(chat.Id));
        await WaitFor(() => chat.Messages.Last().Content == Loc.Get("AgentRuntime_EndedForApprovals", "Local"));
        Assert.True(chat.Messages[^2] is { Content: "Half", IsInterrupted: true });
        vm.PromptText = "js{const read = path => ask({kind:'read',locations:[{path}]}); say([await read('/repo/secrets/key'), await read('/repo/a.cs')].join())}js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        if (action == ApprovalRuleAction.Ask)
        {
            await WaitFor(() => vm.HasPendingPermissionRequests);
            await Assert.Single(vm.PendingPermissionRequests).DenyCommand.ExecuteAsync(null);
        }
        await SettleAsync(vm);
        Assert.Equal("no,ok", chat.Messages.Last().Content);
        Assert.Single(chat.Messages, message => message.Role == "error");
    }, AcpPeer.Service(strict: static () => { }));

    [SkippableTheory]
    [InlineData(ApprovalMode.AutoReview, "session/new,true,ask", ApprovalMode.AskFirst)]
    [InlineData(ApprovalMode.AskFirst, "session/new,false,review", ApprovalMode.AutoReview)]
    [InlineData(ApprovalMode.AutoReview, "session/new,false,review", ApprovalMode.AskFirst, ApprovalMode.AutoReview)]
    public Task AnApprovalModePickedWhileTheChatOpensHoldsForItsFirstMessage(ApprovalMode before, string state, params ApprovalMode[] picks) => WithPeerAsync(async (vm, data) =>
    {
        data.Settings.DefaultApprovalMode = before;
        vm.PromptText = "js{say([setup.method, setup.strict, state.mode].join())}js";
        var sending = vm.SendMessageCommand.ExecuteAsync(null);
        foreach (var pick in picks)
        {
            await Task.Delay(200);
            Assert.Null(vm.CachedSession(vm.CurrentChat!.Id));
            vm.CurrentChat.ApprovalMode = pick;
            await vm.ApplyApprovalPolicyAsync(vm.CurrentChat);
        }
        await sending;
        await SettleAsync(vm);
        var chat = vm.CurrentChat!;
        Assert.Equal(["user", "assistant"], chat.Messages.Select(message => message.Role));
        Assert.Equal(state, chat.Messages.Last().Content);
        Assert.Equal("original", chat.AgentSessionId);
    }, AcpPeer.Service("slow", strict: static () => { }));

    [SkippableFact]
    public Task AnAlwaysAskRuleAddedWhileTheChatOpensHoldsForItsFirstMessage() => WithPeerAsync(async (vm, _) =>
    {
        vm.PromptText = "js{say(await ask({kind:'execute',title:'npm publish',rawInput:{command:'npm publish'}}))}js";
        var sending = vm.SendMessageCommand.ExecuteAsync(null);
        await Task.Delay(200);
        var chat = vm.CurrentChat!;
        chat.ApprovalRules.Add(new() { Action = ApprovalRuleAction.Ask, Kind = ApprovalRuleKind.Command, Target = "npm publish" });
        await vm.ApplyApprovalPolicyAsync(chat);
        await sending;
        await WaitFor(() => vm.HasPendingPermissionRequests);
        await Assert.Single(vm.PendingPermissionRequests).DenyCommand.ExecuteAsync(null);
        await SettleAsync(vm);
        Assert.Equal("no", chat.Messages.Last().Content);
        Assert.Single(chat.Messages, message => message.Role == "user");
    }, AcpPeer.Service("slow"));

    [SkippableFact]
    public Task AutoReviewAsksWhenTheAgentComesWithoutItsReviewer() => WithPeerAsync(async (vm, data) =>
    {
        data.Settings.DefaultApprovalMode = ApprovalMode.AutoReview;
        Assert.Equal("session/new,true,ask", await SendAsync(vm, "js{say([setup.method, setup.strict, state.mode].join())}js"));
        Assert.DoesNotContain(vm.CurrentChat!.Messages, message => message.Role == "error");
    }, AcpPeer.Service("unreviewed", strict: static () => { }));

    [SkippableFact]
    public Task AFollowUpSentAsTheProcessEndsWithItsReplyIsSentInANewOne() => WithPeerAsync(async (vm, data) =>
    {
        data.Settings.DefaultApprovalMode = ApprovalMode.AutoReview;
        vm.PromptText = "js{say('Working.'); await sleep(300)}js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => vm.Messages.Any(message => message.IsStreaming));
        var chat = vm.CurrentChat!;
        chat.ApprovalMode = ApprovalMode.AskFirst;
        await vm.ApplyApprovalPolicyAsync(chat);
        // The reply ends and its process with it, before the chat has got round to either.
        Thread.Sleep(1000);
        Assert.True(vm.IsBusy);
        Assert.NotEqual(ChatViewModel.SteerResult.Failed,
            await vm.SteerManagedMessageAsync(chat, "js{say([setup.method, setup.strict, state.mode].join())}js", "Test"));
        await WaitFor(() => chat.Messages.Last().Content == "session/resume,true,ask");
        Assert.Equal((2, 2), (chat.Messages.Count(message => message.Role == "user"), chat.Messages.Count(message => message.Role == "assistant")));
    }, AcpPeer.Service(strict: static () => { }));

    [SkippableFact]
    public Task AQuestionUsesTheChatsOwnCardAndItsToolsReadLikeCopilots() => WithPeerAsync(async (vm, _) =>
    {
        vm.QuestionAsked += (id, _, _, _) => vm.SubmitQuestionAnswer(id, "Blue");
        var said = await SendAsync(vm, """
            js{update({sessionUpdate:'tool_call',toolCallId:'e',kind:'edit',status:'in_progress',content:[{type:'diff',path:'/work/a.txt',oldText:'one',newText:'two'}]});
            update({sessionUpdate:'tool_call_update',toolCallId:'e',status:'completed'});
            say(await call('ask_question',{question:'Color?',options:['Blue','Red'],allowFreeText:true,allowMultiSelect:false}))}js
            """);
        Assert.Equal("User answered: Blue", said);
        var messages = vm.CurrentChat!.Messages;
        Assert.Equal(["edit", "ask_question"], messages.Where(message => message.ToolName is not null).Select(message => message.ToolName));
        Assert.All(messages.Where(message => message.ToolName is not null), message => Assert.Equal("Completed", message.ToolStatus));
        Assert.Contains("two", messages.First(message => message.ToolName == "edit").Content);
    });

    [SkippableFact]
    public Task OtherChatsAndPhonesCanStartSendAndSteer() => WithPeerAsync(async (vm, data) =>
    {
        // An empty sub-chat has its parent's model and effort, and its first message can come from anywhere.
        var chat = new Chat { LastModelUsed = "agent:local:flash", LastReasoningEffortUsed = "low" };
        data.Chats.Add(chat);
        await vm.LoadChatAsync(chat);
        await vm.SendExternalMessageAsync(chat, "js{say(state.model+':'+state.effort)}js", "Phone");
        await SettleAsync(vm);
        Assert.Equal(("flash:low", "local"), (chat.Messages.Last().Content, chat.AgentRuntimeId));

        await vm.SendExternalMessageAsync(chat, "js{say('Working'); const steer = await next(); conclude(' on it.'); say(steer)}js", "Phone");
        await WaitFor(() => vm.Messages.Any(message => message.IsStreaming));
        Assert.Equal(ChatViewModel.SteerResult.Submitted, await vm.SteerManagedMessageAsync(chat, "use blue", "Another chat"));
        await SettleAsync(vm);
        Assert.Equal("use blue", chat.Messages.Last().Content);
        Assert.Equal(MessageSteerState.Steered, vm.Messages.Last(message => message.Content == "use blue" && message.Role == "user").SteerState);
        Assert.DoesNotContain(chat.Messages, message => message.Role == "error");
        Assert.Empty(vm.QueuedSends);
    });

    /// <summary>My Lumi's chat, talking on the first of two agents.</summary>
    private static Task WithMyLumiAsync(Func<ChatViewModel, Chat, Task> exercise) => OnUiAsync(async () =>
    {
        var companion = new Chat { Title = "Pixel", IsCompanion = true, LastModelUsed = "agent:one:flash" };
        var data = new AppData { Settings = new() { AutoSaveChats = false, NotificationsEnabled = false, MyLumi = new() { Enabled = true, ChatId = companion.Id } }, Chats = [companion] };
        using var vm = CreateSurface(data, new("one", "One", AcpPeer.Service()), new("two", "Two", AcpPeer.Service()));
        await vm.LoadChatAsync(companion);
        await exercise(vm, companion);
    });

    private static void TalkOn(ChatViewModel vm, Chat companion, string model)
    {
        companion.LastModelUsed = model;
        vm.ApplyCompanionModel(companion);
    }

    [SkippableFact]
    public Task MyLumiCanLeaveAPausedCopilotSessionForAnAgentWithoutPause() => OnUiAsync(async () =>
    {
        var companion = new Chat
        {
            IsCompanion = true, CopilotSessionId = "before", LastModelUsed = "gpt-6-luna",
            IsPaused = true, PauseNeedsContinuation = true, UnfinishedTurn = UnfinishedChatTurn.Interactive,
            Messages = [new() { Role = "user", Content = "Remember COBALT." }]
        };
        var data = new AppData { Settings = new() { AutoSaveChats = false, NotificationsEnabled = false,
            MyLumi = new() { Enabled = true, ChatId = companion.Id } }, Chats = [companion] };
        using var vm = CreateSurface(data, Local(AcpPeer.Service()));
        await vm.LoadChatAsync(companion);
        TalkOn(vm, companion, "agent:local:flash");
        await vm.ResumeChatCommand.ExecuteAsync(null);
        Assert.False(companion.IsPaused);
        Assert.False(companion.PauseNeedsContinuation);
        Assert.Null(vm.CachedSession(companion.Id));
        Assert.Contains("Remember COBALT.", await SendAsync(vm, "What was the word?"));
        Assert.Equal("local", companion.AgentRuntimeId);
    });

    [SkippableFact]
    public Task MyLumiTakesItsLatestBubblesAlongToAnotherAgent() => WithMyLumiAsync(async (vm, companion) =>
    {
        // The agent repeats all it was sent.
        Assert.DoesNotContain("Conversation so far", await SendAsync(vm, "The word is COBALT."));
        Assert.Equal("one", companion.AgentRuntimeId);
        var left = vm.CachedSession(companion.Id)!;
        companion.Messages.AddRange(
        [
            new() { Role = "user", Author = CompanionText.EventAuthor, Content = "HIDDEN_CUE" },
            new() { Role = "assistant", Content = "LOOKING_AROUND", IsProgress = true },
            new() { Role = "tool", ToolName = CompanionText.SendMessageTool, ToolStatus = "Completed", Content = """{"message":"On it"}""" },
            new() { Role = "assistant", Content = CompanionText.SilenceMarker }
        ]);

        TalkOn(vm, companion, "agent:two:pro");
        var told = await SendAsync(vm, "Which one was it?");
        Assert.Equal(("two", "pro"), (companion.AgentRuntimeId, vm.CachedSession(companion.Id)!.ModelOptions!.CurrentModel));
        Assert.False(left.IsConnected);
        Assert.Contains("User: The word is COBALT.", told);
        Assert.Contains("Assistant: On it", told);
        Assert.EndsWith("Which one was it?", told.TrimEnd());
        Assert.DoesNotContain("HIDDEN_CUE", told);
        Assert.DoesNotContain("LOOKING_AROUND", told);
        Assert.DoesNotContain(CompanionText.SilenceMarker, told);
        Assert.DoesNotContain("COBALT", await SendAsync(vm, "Thanks!"));

        // Back on the first one, its old session isn't gone on with: it missed all of that.
        TalkOn(vm, companion, "agent:one:flash");
        Assert.Contains("User: Thanks!", await SendAsync(vm, "Still there?"));
        Assert.Equal("one", companion.AgentRuntimeId);
        Assert.DoesNotContain(companion.Messages, message => message.Role == "error");
    });

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MyLumiStillHandsOverOnlyRecentBubblesAfterSignInFails(bool retry) => OnUiAsync(async () =>
    {
        var chat = new Chat
        {
            IsCompanion = true, CopilotSessionId = "previous", LastModelUsed = "agent:local:flash",
            Messages = [.. Enumerable.Range(1, 45).Select(i => new ChatMessage { Role = "user", Content = $"Earlier {i}." })]
        };
        var data = new AppData { Chats = [chat], Settings = new() { AutoSaveChats = false, NotificationsEnabled = false,
            MyLumi = new() { Enabled = true, ChatId = chat.Id } } };
        using (var vm = CreateSurface(data, Local(AcpPeer.Service("reject-open"))))
        {
            await vm.LoadChatAsync(chat);
            vm.PromptText = "First on the new agent";
            await vm.SendMessageCommand.ExecuteAsync(null);
            Assert.Contains("sign in again", Assert.Single(chat.Messages, m => m.Role == "error").Content);
        }

        var saved = ChatStorageJson.DeserializeChat(ChatStorageJson.SerializeChat(chat));
        saved.Messages = chat.Messages;
        data.Chats = [saved];
        using var reopened = CreateSurface(data, Local(AcpPeer.Service()));
        await reopened.LoadChatAsync(saved);
        if (retry)
        {
            LastError(reopened).RetryCommand!.Execute(null);
            await WaitFor(() => saved.Messages.Last().Role == "assistant");
            await SettleAsync(reopened);
        }
        else
            await SendAsync(reopened, "Continue");

        var handover = saved.Messages.Last().Content;
        Assert.Equal(40, handover.Split('\n').Count(line => line.StartsWith("User: ", StringComparison.Ordinal)));
        Assert.DoesNotContain("Earlier 1.", handover);
        Assert.Contains("Earlier 45.", handover);
        Assert.Contains("Latest message:", handover);
        Assert.Equal("Thanks!", await SendAsync(reopened, "Thanks!"));
    });

    [SkippableFact]
    public Task MyLumiDoesNotSteerAQueuedMessageIntoTheAgentThatWasOpening() => WithMyLumiAsync(async (vm, chat) =>
    {
        Task? queued = null;
        await vm.SendExternalMessageAsync(chat, "js{await sleep(300); say(state.model)}js", "Phone", onAccepted: () =>
        {
            TalkOn(vm, chat, "agent:two:pro");
            vm.PromptText = "For the second agent";
            queued = vm.SendMessageCommand.ExecuteAsync(null);
            TalkOn(vm, chat, "agent:one:flash");
        });
        await queued!;
        await SettleAsync(vm);
        Assert.Equal(["flash", "pro"], chat.Messages.Where(message => message.Role == "assistant").Select(message => message.Content));
        Assert.Equal(("two", "agent:one:flash"), (chat.AgentRuntimeId, chat.LastModelUsed));
    });

    [SkippableFact]
    public Task SteeringAnAcceptedAgentMessageDoesNotSpendTheNextModelsRateLimit() => WithPeerAsync(async (vm, data) =>
    {
        var chat = new Chat { IsCompanion = true, LastModelUsed = "agent:local:flash" };
        data.Chats.Add(chat);
        data.Settings.MyLumi = new() { Enabled = true, ChatId = chat.Id };
        var endpoint = new ByokEndpoint { Name = "Private", ProviderType = "openai", BaseUrl = "https://private.example/v1",
            WireApi = "completions", ApiKeyMode = ByokApiKeyMode.None };
        var model = new ByokModel { EndpointId = endpoint.Id, ModelId = "local", DisplayName = "Local", MaxRequestsPerMinute = 1 };
        data.Settings.ByokEndpoints.Add(endpoint);
        data.Settings.ByokModels.Add(model);
        await vm.LoadChatAsync(chat);

        Task? queued = null;
        await vm.SendExternalMessageAsync(chat, "js{await sleep(300); say('First')}js", "Phone", onAccepted: () =>
        {
            vm.PromptText = "Follow-up";
            queued = vm.SendMessageCommand.ExecuteAsync(null);
            TalkOn(vm, chat, ByokConfigHelper.BuildModelToken(model));
        });
        await queued!;
        await SettleAsync(vm);
        Assert.Contains("Follow-up", chat.Messages.Last().Content);
        Assert.Equal(ByokConfigHelper.BuildModelToken(model), vm.ResolveSelectedModelForChat(chat));
        Assert.False(TestCopilot.Shared.ByokRateLimiter.IsRateLimited(model.Id));
    });

    [SkippableFact]
    public Task MyLumiKeepsAnAcceptedSendWhenTheNextAgentChangesDuringStartup() => WithMyLumiAsync(async (vm, companion) =>
    {
        companion.RuntimeCanPause = true; // The previous Copilot session is gone.
        bool? couldPause = null;
        await vm.SendExternalMessageAsync(companion, "js{say(state.model)}js", "Phone", onAccepted: () =>
        {
            couldPause = companion.CanPause;
            TalkOn(vm, companion, "agent:two:pro");
        });
        await SettleAsync(vm);
        Assert.Equal("flash", companion.Messages.Last().Content);
        Assert.False(couldPause);
        Assert.Equal(("one", "agent:two:pro"), (companion.AgentRuntimeId, companion.LastModelUsed));
        Assert.Equal("pro", await SendAsync(vm, "And now?"));
    });

    [SkippableFact]
    public Task MyLumiKeepsTheAgentOfADeferredExternalSendWithoutChangingTheNextPick() => WithMyLumiAsync(async (vm, companion) =>
    {
        vm.PromptText = """
            js{if(state.model==='pro') say(state.model+':'+state.effort);
            else {await call('task',{description:'Watch',mode:'background',prompt:"js{await sleep(2000); say('Done.')}js"}); say('Started.')}}js
            """;
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => !vm.IsBusy && vm.RunningSessionActivities.Count == 1);
        companion.LastReasoningEffortUsed = "xhigh";
        TalkOn(vm, companion, "agent:two:pro");
        await vm.SendExternalMessageAsync(companion, "Next", "Phone");
        Assert.Equal(MessageSteerState.Queued, companion.Messages.Last(message => message.Role == "user").SteerDelivery);
        companion.LastReasoningEffortUsed = "low";
        TalkOn(vm, companion, "agent:one:flash");
        await SettleAsync(vm);
        Assert.Equal("pro:xhigh", companion.Messages.Last().Content);
        Assert.Equal(("two", "agent:one:flash", "low"), (companion.AgentRuntimeId, companion.LastModelUsed, companion.LastReasoningEffortUsed));
        Assert.Equal("agent:one:flash", vm.SelectedModel);
    });

    [SkippableFact]
    public Task MyLumiFinishesItsReplyBeforeItTalksOnAnotherAgent() => WithMyLumiAsync(async (vm, companion) =>
    {
        vm.PromptText = "js{ if (state.model === 'pro') say('Moved.'); else { say('Still here.'); await sleep(700); } }js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => vm.Messages.Any(message => message.IsStreaming));
        TalkOn(vm, companion, "gpt-6-luna");
        var status = RemoteProjector.BuildStatus(new DataStore(new AppData { Chats = [companion] }), vm, companion);
        Assert.Equal("gpt-6-luna", status.Model);
        Assert.False(status.RuntimeCanPause);
        TalkOn(vm, companion, "agent:two:pro");
        vm.PromptText = "Next";
        await vm.SendMessageCommand.ExecuteAsync(null);
        Assert.Equal("one", companion.AgentRuntimeId);
        await WaitFor(() => companion.AgentRuntimeId == "two");
        await SettleAsync(vm);
        // The agent it moved to runs the script in the message it was told of.
        Assert.Equal(["Still here.", "Moved."], companion.Messages.Where(message => message.Role == "assistant").Select(message => message.Content));
        Assert.Empty(vm.QueuedSends);
    });

    [Fact]
    public Task MyLumiFollowsTheDefaultModelUntilOneIsChosenForIt()
    {
        var companion = new Chat { Title = "Pixel", IsCompanion = true, LastModelUsed = "gpt-6-luna" };
        var data = new AppData { Settings = new() { PreferredModel = "gpt-6-luna", MyLumi = new() { Enabled = true, ChatId = companion.Id } }, Chats = [companion] };
        return WithMainAsync(data, async (main, store) =>
        {
            main.SettingsVM.UpdateAvailableModels(["gpt-6-luna"]);
            main.SettingsVM.DefaultModel = "agent:local:pro";
            Assert.Equal(("agent:local:pro", "agent:local:pro"), (main.SettingsVM.MyLumiModel, companion.LastModelUsed));
            Assert.Equal("agent:local:pro", RemoteProjector.BuildMyLumiSettings(store).DefaultModel);

            var router = new RemoteCommandRouter(store, main);
            foreach (var model in new[] { "gpt-6-luna", "agent:local:pro" })
            {
                var edit = new RemoteCommand(RemoteProtocol.Actions.ConfigureMyLumi).With("operation", "edit").With("model", model);
                Assert.Null((await router.ExecuteAsync(edit, CancellationToken.None)).Error);
                Assert.Equal((model, model), (main.SettingsVM.MyLumiModel, companion.LastModelUsed));
            }
            main.SettingsVM.DefaultModel = "gpt-6-luna";
            Assert.Equal("agent:local:pro", companion.LastModelUsed);
        });
    }

    [SkippableFact]
    public Task AnotherProgramsChatRunsOnTheDefaultAgentOnlyInAProjectTheUserShared() => OnUiAsync(async () =>
    {
        var project = new Project { Name = "Shared", WorkingDirectory = TestProfile.Root };
        var (shared, token) = LocalChatServer.IssueKey(project);
        var (textOnly, textToken) = LocalChatServer.IssueKey(null);
        var data = new AppData
        {
            Projects = [project],
            Settings = new() { AutoSaveChats = false, NotificationsEnabled = false, PreferredModel = "gpt-6-luna", DefaultAgentModel = "agent:local", LocalApiKeys = [shared, textOnly] }
        };
        using var surfaces = new ChatSurfaceRegistry();
        using var sessions = new ChatSessionStore(new DataStore(data), TestCopilot.Shared, surfaces, static (vm, chat) => vm.LoadChatAsync(chat),
            agentRuntimes: new AgentRuntimeRegistry(TestCopilot.Shared, Local(AcpPeer.Service(strict: static () => { })), new("reads", "Reads", AcpPeer.Service())));
        using var http = new HttpClient { BaseAddress = new Uri(sessions.ProgrammaticAccess.Address) };
        Task<HttpResponseMessage> PostAsync(string path, string bearer, object body)
        {
            http.DefaultRequestHeaders.Authorization = new("Bearer", bearer);
            return http.PostAsync(path, new StringContent(System.Text.Json.JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json"));
        }

        using var answer = await PostAsync("chats", token, new { message = "Hello from a script" });
        Assert.Contains("Hello from a script", await answer.Content.ReadAsStringAsync());
        var chat = Assert.Single(data.Chats);
        Assert.Equal(("local", ApprovalMode.AskFirst), (chat.AgentRuntimeId, chat.ApprovalMode));
        Assert.Contains("Hello from a script", chat.Messages.Last(message => message.Role == "assistant").Content);
        // Nobody is there to answer the agent, so its turn ends instead of the command running.
        using var asks = await PostAsync("chats", token, new { sessionId = chat.Id, message = "js{say(await ask({kind:'execute',title:'npm test',rawInput:{command:'npm test'}}))}js" });
        Assert.Contains("interaction_required", await asks.Content.ReadAsStringAsync());

        // An agent keeps its own tools, so one can't run a chat that has none. Another reads files without a word.
        (await PostAsync("sessions", textToken, new { })).EnsureSuccessStatusCode();
        data.Settings.DefaultAgentModel = "agent:reads";
        (await PostAsync("sessions", token, new { })).EnsureSuccessStatusCode();
        Assert.All(data.Chats.Skip(1), other => Assert.Equal("gpt-6-luna", other.LastModelUsed));
        Assert.Equal(3, data.Chats.Count);
    });

    [SkippableFact]
    public Task AMessageThatFollowsAnotherShowsFromItsFirstWord() => WithPeerAsync(async (vm, _) =>
    {
        vm.PromptText = "js{conclude('First.'); say('Second'); await sleep(200); say(' one.'); await sleep(60000)}js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => vm.Messages.Any(message => message.IsStreaming && message.Content.EndsWith(" one.")));
        await vm.StopGenerationCommand.ExecuteAsync(null);
        await SettleAsync(vm);
        Assert.Equal(["First.", "Second one."], vm.CurrentChat!.Messages.Where(message => message.Role == "assistant").Select(message => message.Content));
    });

    [Fact]
    public Task PhonesStartChatsOnAnAgentAndCannotMoveAChatToAnother()
    {
        var started = new Chat { LastModelUsed = "gpt-6-luna", Messages = [new() { Role = "user", Content = "Existing" }] };
        var data = new AppData { Settings = new() { PreferredModel = "gpt-6-luna", ReasoningEffort = "high" }, Chats = [started] };
        return WithMainAsync(data, async (main, store) =>
        {
            var projected = RemoteProjector.BuildSettings(store, main.ChatVM.NewChatModels, main.ChatVM, includeNewChat: false);
            var row = projected.ModelOptions.Single(option => option.Model == "agent:local:pro");
            Assert.Equal(("Pro", "Local", "Local"), (row.DisplayName, row.ProviderName, row.Account));
            Assert.Contains("agent:local:pro=Medium,X-High", projected.ModelReasoningEfforts);
            // A phone can have picked the agent before it listed its models.
            Assert.Contains("agent:local=Local", projected.ModelDisplayNames);

            var router = new RemoteCommandRouter(store, main);
            Task<RemoteCommandResult> Run(string action, Chat? chat = null) => router.ExecuteAsync(new RemoteCommand(action)
                .With("model", "agent:local:pro").With("open", "false").With("message", "Hello").With("chatId", chat?.Id.ToString()), CancellationToken.None);

            var created = await Run(RemoteProtocol.Actions.CreateChat);
            Assert.True(created.Ok, created.Error);
            var chat = store.Data.Chats.Single(item => item.Id == created.ChatId);
            // The agent's own default, not this computer's effort for its accounts' models.
            Assert.Equal(("agent:local:pro", "medium"), (chat.LastModelUsed, chat.LastReasoningEffortUsed));

            foreach (var action in new[] { RemoteProtocol.Actions.ConfigureChat, RemoteProtocol.Actions.SendMessage })
            {
                var refused = await Run(action, started);
                Assert.Equal((false, Loc.Get("AgentRuntime_Locked")), (refused.Ok, refused.Error));
            }
            Assert.Equal("gpt-6-luna", started.LastModelUsed);
            Assert.Single(started.Messages);
        });
    }

    [SkippableFact]
    public Task ThePhonesFirstMessageUsesTheEffortChosenInItsPicker() => WithMainAsync(new(), async (main, store) =>
    {
        var command = new RemoteCommand(RemoteProtocol.Actions.SendMessage) { KeepHostInBackground = true };
        var sent = await new RemoteCommandRouter(store, main).ExecuteAsync(command.With("newChat", "true")
            .With("model", "agent:local:pro").With("quality", Loc.Quality_XHigh).With("reasoningEffort", Loc.Quality_XHigh)
            .With("message", "js{say(state.model+':'+state.effort)}js"), CancellationToken.None);
        Assert.True(sent.Ok, sent.Error);
        var chat = Assert.Single(store.Data.Chats);
        await WaitFor(() => chat.Messages.Any(message => message.Role is "assistant" or "error") && !chat.IsRunning);
        Assert.Equal("pro:xhigh", chat.Messages.Last().Content);
        Assert.Equal("xhigh", chat.LastReasoningEffortUsed);
    }, AcpPeer.Service());

    [Fact]
    public Task ThePhoneCanChooseAnAvailableAgentAsTheDefaultWithoutChangingTheAccountModel() =>
        WithMainAsync(new(), async (main, store) =>
        {
            main.SettingsVM.UpdateAvailableModels(["gpt-6-luna"]);
            main.SettingsVM.DefaultModel = "gpt-6-luna";
            var router = new RemoteCommandRouter(store, main);
            Task<RemoteCommandResult> SetAsync(string model) => router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SetChatDefault).With("setting", "model").With("value", model), CancellationToken.None);
            var settings = RemoteProjector.BuildSnapshot(store, main, main.ChatVM.NewChatModels, scoped: true).Settings;
            Assert.Contains("agent:local:pro", settings.DefaultModelChoices);
            Assert.False((await SetAsync("agent:local:retired")).Ok);
            main.ChatVM.SelectedModel = "agent:local:pro";
            main.ChatVM.SelectedQuality = Loc.Quality_XHigh;
            main.ChatVM.PromptText = "Keep this on Pro";
            Assert.True((await SetAsync("agent:local:pro")).Ok);
            Assert.Equal(("agent:local:pro", "gpt-6-luna"), (main.SettingsVM.DefaultModel, main.SettingsVM.PreferredModel));
            Assert.True((await SetAsync("gpt-6-luna")).Ok);
            Assert.Equal("gpt-6-luna", main.SettingsVM.DefaultModel);
            Assert.Equal(("agent:local:pro", Loc.Quality_XHigh, "Keep this on Pro"),
                (main.ChatVM.SelectedModel, main.ChatVM.SelectedQuality, main.ChatVM.PromptText));
        });

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AQueuedAgentMessageKeepsItsModelAndEffortUntilItRuns(bool phone) => WithPeerAsync(async (vm, _) =>
    {
        await vm.RefreshModelCatalogCommand.ExecuteAsync(null);
        vm.SelectedModel = "agent:local:flash";
        await SendAsync(vm, "Hello");
        var chat = vm.CurrentChat!;
        vm.PromptText = "js{say('Working'); await sleep(1000); say(' done')}js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => vm.Messages.Any(message => message.IsStreaming));
        vm.SelectedQuality = Loc.Quality_XHigh;
        const string report = "js{say(state.model+':'+state.effort)}js";
        if (phone)
            Assert.True(vm.QueueExternalMessage(chat, report, "Phone"));
        else
        {
            vm.PromptText = report;
            await vm.QueueMessageCommand.ExecuteAsync(null);
        }
        // A stored queue carries only persisted message fields.
        chat.WaitingSends = ChatStorageJson.DeserializeChat(ChatStorageJson.SerializeChat(chat)).WaitingSends;
        vm.SelectedModel = "agent:local:pro";
        vm.SelectedQuality = Loc.Quality_Medium;
        await SettleAsync(vm);
        Assert.Equal("flash:xhigh", chat.Messages.Last().Content);
        Assert.Equal("pro:medium", await SendAsync(vm, report));
    });

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AnAcceptedExternalMessageKeepsItsModelAndEffortWhileTheSessionOpens(bool withOverride) => WithPeerAsync(async (vm, data) =>
    {
        const string flash = "agent:local:flash", pro = "agent:local:pro";
        var chat = new Chat { LastModelUsed = flash, LastReasoningEffortUsed = "xhigh" };
        data.Chats.Add(chat);
        await vm.RefreshModelCatalogCommand.ExecuteAsync(null);
        await vm.LoadChatAsync(chat);
        const string report = "js{say(state.model+':'+state.effort)}js";
        await vm.SendExternalMessageAsync(chat, report, "Phone",
            modelOverride: withOverride ? flash : null, reasoningEffortOverride: withOverride ? "xhigh" : null,
            onAccepted: () =>
            {
                vm.SelectedModel = pro;
                vm.SelectedQuality = Loc.Quality_Medium;
            });
        await SettleAsync(vm);
        Assert.Equal("flash:xhigh", chat.Messages.Last().Content);
        Assert.Equal(flash, chat.Messages.Last().Model);
        Assert.Equal((flash, "xhigh"), (chat.Messages[0].Model, chat.Messages[0].ReasoningEffort));
        Assert.Equal((pro, "medium"), (chat.LastModelUsed, chat.LastReasoningEffortUsed));
        Assert.Equal("pro:medium", await SendAsync(vm, report));
    });

    [Fact]
    public Task ANewChatsDraftKeepsItsAgentWhileAnotherChatIsOpen()
    {
        var other = new Chat { Title = "Other", LastModelUsed = "gpt-6-luna", Messages = [new() { Role = "user", Content = "Existing" }] };
        var data = new AppData { Settings = new() { PreferredModel = "gpt-6-luna" }, Chats = [other] };
        return WithMainAsync(data, async (main, _) =>
        {
            main.ChatVM.SelectedModel = "agent:local:pro";
            Assert.Equal(Loc.Quality_Medium, main.ChatVM.SelectedQuality);
            main.ChatVM.SelectedQuality = Loc.Quality_XHigh;
            main.ChatVM.PromptText = "Not sent yet";
            await main.OpenChatByIdAsync(other.Id);
            Assert.Equal("gpt-6-luna", main.ChatVM.SelectedModel);
            main.NewChatCommand.Execute(null);

            Assert.Equal(("Not sent yet", "agent:local:pro"), (main.ChatVM.PromptText, main.ChatVM.SelectedModel));
            Assert.Equal(Loc.Quality_XHigh, main.ChatVM.SelectedQuality);
            Assert.Equal("gpt-6-luna", data.Settings.PreferredModel);
        });
    }

    [Fact]
    public Task AnUntouchedNewChatFollowsADefaultChangedWhileAnotherChatIsOpen()
    {
        var other = new Chat { LastModelUsed = "gpt-6-luna", Messages = [new() { Role = "user", Content = "Existing" }] };
        var data = new AppData { Settings = new() { PreferredModel = "gpt-6-luna", DefaultAgentModel = "agent:local:pro" }, Chats = [other] };
        return WithMainAsync(data, async (main, _) =>
        {
            Assert.Equal("agent:local:pro", main.ChatVM.SelectedModel);
            await main.OpenChatByIdAsync(other.Id);
            main.SettingsVM.DefaultModel = "gpt-6-luna";
            main.NewChatCommand.Execute(null);
            Assert.Equal("gpt-6-luna", main.ChatVM.SelectedModel);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UndoingAStarterKeepsOnlyAnExplicitAgentEffort(bool explicitEffort) =>
        WithMainAsync(new() { Settings = new() { PreferredModel = "gpt-6-luna", DefaultAgentModel = "agent:local:pro" } }, async (main, _) =>
        {
            var draft = main.ChatVM;
            Assert.Equal(Loc.Quality_Medium, draft.SelectedQuality);
            if (explicitEffort)
                draft.SelectedQuality = Loc.Quality_XHigh;
            var starter = LaunchpadSetupSpec.JustChat with { ModelId = "gpt-6-luna" };
            await draft.ToggleLaunchpadSetupAsync(starter, isActive: false);
            await draft.ToggleLaunchpadSetupAsync(starter, isActive: true);
            Assert.Equal("agent:local:pro", draft.SelectedModel);
            main.SettingsVM.DefaultModel = "gpt-6-luna";
            Assert.Equal(explicitEffort ? "agent:local:pro" : "gpt-6-luna", draft.SelectedModel);
            if (explicitEffort)
                Assert.Equal(Loc.Quality_XHigh, draft.SelectedQuality);
        });

    [SkippableFact]
    public Task AnUnsentFollowUpIsNotTheRetryTargetWhenTheFirstPromptFails() => WithPeerAsync(async (vm, data) =>
    {
        vm.PromptText = "js{say('Half'); await sleep(400); throw Error('over quota')}js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => vm.Messages.Any(message => message.IsStreaming));
        vm.PromptText = "never submitted";
        await vm.SendMessageCommand.ExecuteAsync(null);
        Assert.False(Assert.Single(vm.QueuedSends).CanSteerNow);
        var status = RemoteProjector.BuildStatus(new DataStore(data), vm, vm.CurrentChat!);
        Assert.False(Assert.Single(status.QueuedMessages!).CanSteerNow);
        await SettleAsync(vm);
        var chat = vm.CurrentChat!;
        Assert.Equal("Half", chat.Messages[1].Content);
        Assert.Contains("over quota", Assert.Single(chat.Messages, message => message.Role == "error").Content);
        Assert.Equal(MessageSteerState.Failed, chat.Messages.Single(message => message.Content == "never submitted").SteerDelivery);
        // The failed session is over, and the next message resumes it.
        Assert.False(vm.CachedSession(chat.Id)!.IsConnected);
        Assert.Equal("session/resume", await SendAsync(vm, "js{say(setup.method)}js"));
    }, AcpPeer.Service(steers: false));

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AnAgentThatDisappearsSaysSoAndCanBeRetried(bool remote) => WithPeerAsync(async (vm, _) =>
    {
        vm.PromptText = "js{if(setup.method==='session/new') process.exit(1); say('back')}js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await SettleAsync(vm);
        var chat = vm.CurrentChat!;
        Assert.Contains(Loc.Get("AgentRuntime_Stopped", "Local"), chat.Messages.Last().Content);
        Assert.True(LastError(vm).ShowRetryButton);
        if (remote)
            Assert.Null(await vm.RetryErrorAsync(chat, chat.Messages[^1].Id, CancellationToken.None));
        else
            LastError(vm).RetryCommand!.Execute(null);
        await WaitFor(() => chat.Messages.Last().Content == "back");
        await SettleAsync(vm);
        Assert.Single(chat.Messages, message => message.Role == "user");
    });

    [SkippableFact]
    public Task RegeneratingContinuesTheSessionAndAnEditReplaysWhatCameBefore() => WithPeerAsync(async (vm, _) =>
    {
        await SendAsync(vm, "Remember cobalt");
        var chat = vm.CurrentChat!;
        var session = vm.CachedSession(chat.Id);
        await SendAsync(vm, "Forget it");
        await vm.ResendFromMessageAsync(chat.Messages.Last(message => message.Role == "user"), wasEdited: false);
        await SettleAsync(vm);
        Assert.Same(session, vm.CachedSession(chat.Id));

        var edit = chat.Messages.Last(message => message.Role == "user").Clone();
        edit.Content = "Repeat it";
        await vm.ResendFromMessageAsync(edit, wasEdited: true);
        await SettleAsync(vm);
        Assert.NotSame(session, vm.CachedSession(chat.Id));
        var replay = chat.Messages.Last().Content;
        Assert.Contains("Remember cobalt", replay);
        Assert.EndsWith("Repeat it", replay);
        Assert.DoesNotContain("Forget it", replay);
    });

    [SkippableTheory]
    [InlineData("reject-open")]
    [InlineData("reject-effort")]
    public Task FailedReplacementAfterAnEditReplaysRetainedHistoryOnTheNextOrdinarySend(string failure) => OnUiAsync(async () =>
    {
        var chat = new Chat
        {
            AgentRuntimeId = "local", AgentSessionId = "before-edit", LastModelUsed = "agent:local:flash",
            Messages =
            [
                new() { Role = "user", Content = "Remember the color" }, new() { Role = "assistant", Content = "Cobalt" },
                new() { Role = "user", Content = "discard this", Model = "agent:local:flash" }, new() { Role = "assistant", Content = "discarded answer" }
            ]
        };
        var data = new AppData { Chats = [chat], Settings = new() { AutoSaveChats = false, NotificationsEnabled = false } };
        using (var vm = CreateSurface(data, Local(AcpPeer.Service(failure))))
        {
            await vm.LoadChatAsync(chat);
            var edit = chat.Messages[2].Clone();
            edit.Content = "correction";
            edit.ReasoningEffort = "xhigh";
            await vm.ResendFromMessageAsync(edit, wasEdited: true);
            Assert.Contains("sign in again", Assert.Single(chat.Messages, message => message.Role == "error").Content);
            Assert.Null(chat.AgentSessionId);
            Assert.Null(vm.CachedSession(chat.Id));
        }

        using var reopened = CreateSurface(data, Local(AcpPeer.Service()));
        await reopened.LoadChatAsync(chat);
        var prompt = await SendAsync(reopened, "continue");
        Assert.Contains("Cobalt", prompt);
        Assert.Contains("correction", prompt);
        Assert.DoesNotContain("discard", prompt);
        Assert.EndsWith("continue", prompt);
    });

    [SkippableFact]
    public Task ARejectedFirstAttachmentKeepsTheConversationForTheNextAgentSend() => OnUiAsync(async () =>
    {
        var chat = new Chat
        {
            AgentRuntimeId = "local", LastModelUsed = "agent:local:flash",
            Messages = [new() { Role = "user", Content = "Remember COBALT." }]
        };
        var data = new AppData { Chats = [chat], Settings = new() { AutoSaveChats = false, NotificationsEnabled = false } };
        using var vm = CreateSurface(data, Local(AcpPeer.Service()));
        await vm.LoadChatAsync(chat);
        vm.AddBrowserComment(new("tab", "https://example.org/", "Example", null, 0, 0, 20, 20, "Y3JvcA=="), "Region", "Check this");
        vm.PromptText = "Look here";
        await vm.SendMessageCommand.ExecuteAsync(null);
        Assert.Contains(Loc.Get("AgentRuntime_Incompatible"), Assert.Single(chat.Messages, message => message.Role == "error").Content);
        Assert.Contains("Remember COBALT.", await SendAsync(vm, "What was the word?"));
    });

    [SkippableFact]
    public Task AnAgentIsOneOfTheUsersOwnAccounts() => WithPeerAsync(async (vm, data) =>
    {
        data.Settings.UseBYOKOnly = true;
        vm.OnUseByokOnlyChanged();
        Assert.Null(vm.AgentNotice);
        await vm.RefreshModelCatalogCommand.ExecuteAsync(null);
        Assert.Contains(vm.ModelOptions, option => option.Id == "agent:local:pro");
        Assert.Equal("hello", await SendAsync(vm, "hello"));

        // A message written while it works joins the reply, as with any account's.
        vm.PromptText = "js{say('first'); await sleep(1500); say(' done')}js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => vm.Messages.Any(message => message.IsStreaming));
        vm.PromptText = "second";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await SettleAsync(vm);
        Assert.Contains(vm.CurrentChat!.Messages, message => message.Role == "user" && message.Content == "second");
        Assert.DoesNotContain(vm.CurrentChat!.Messages, message => message.Role == "error");
    });

    [SkippableFact]
    public Task NewChatsStartOnTheAgentTheUserChoseAndItsChatsWaitWhileItIsGone() => OnUiAsync(async () =>
    {
        var data = new AppData { Settings = new() { AutoSaveChats = false, NotificationsEnabled = false, PreferredModel = "gpt-6-luna", DefaultAgentModel = "agent:local:pro" } };
        var agents = new AgentRuntimeRegistry(TestCopilot.Shared, Local(AcpPeer.Service()));
        using var vm = new ChatViewModel(new VoiceInputService(), new DataStore(data), TestCopilot.Shared, agentRuntimes: agents);
        Assert.Equal("agent:local:pro", vm.SelectedModel);
        // An account's model list is separate, and a pick of one is the new default.
        Assert.Equal(["gpt-6-luna"], vm.AvailableModels);
        vm.SelectedModel = "gpt-6-luna";
        Assert.Null(data.Settings.DefaultAgentModel);
        vm.ToggleComposerRunOptionCommand.Execute(nameof(ChatRunOptions.Autopilot));
        Assert.Equal(ChatRunOptions.Autopilot, vm.DraftRunOptions);
        data.Settings.DefaultAgentModel = "agent:local:pro";
        vm.OnDefaultModelChanged();
        Assert.Equal("agent:local:pro", vm.SelectedModel);
        Assert.Equal(ChatRunOptions.None, vm.DraftRunOptions);
        Assert.Null(vm.AgentNotice);

        Assert.Equal("hello", await SendAsync(vm, "hello"));
        var chat = vm.CurrentChat!;
        agents.Disconnect("local");
        await WaitFor(() => vm.CachedSession(chat.Id) is null);
        Assert.Equal(Loc.Get("AgentRuntime_NotConnected", "Local"), vm.AgentNotice);
        vm.PromptText = "must stay here";
        await vm.SendMessageCommand.ExecuteAsync(null);
        Assert.Equal("must stay here", vm.PromptText);

        agents.Connect(Local(AcpPeer.Service()));
        Assert.Null(vm.AgentNotice);
        Assert.Equal("session/resume", await SendAsync(vm, "js{say(setup.method)}js"));
    });

    [Fact]
    public Task RestoringANewChatOnAnAgentKeepsTheDraftWithoutAnUnsupportedStrategy()
    {
        var other = new Chat { Title = "Other", LastModelUsed = "gpt-6-luna", Messages = [new() { Role = "user", Content = "Existing" }] };
        var data = new AppData { Settings = new() { PreferredModel = "gpt-6-luna" }, Chats = [other] };
        return WithMainAsync(data, async (main, _) =>
        {
            main.ChatVM.PromptText = "Draft";
            main.ChatVM.SetDraftRunOptions(ChatRunOptions.Autopilot);
            await main.OpenChatByIdAsync(other.Id);
            main.SettingsVM.DefaultModel = "agent:local:pro";
            main.NewChatCommand.Execute(null);
            Assert.Equal(("Draft", "agent:local:pro"), (main.ChatVM.PromptText, main.ChatVM.SelectedModel));
            Assert.Equal(ChatRunOptions.None, main.ChatVM.DraftRunOptions);
            Assert.Null(main.ChatVM.AgentNotice);
        });
    }

    [Fact]
    public Task TheDefaultModelCanBeAnAgentsWhoseModelsAreReadAsTheListOpens() => OnUiAsync(async () =>
    {
        var data = new AppData { Settings = new() { PreferredModel = "gpt-6-luna" } };
        var agents = new AgentRuntimeRegistry(TestCopilot.Shared, Local(new AcpAgentService("must-not-start") { Catalog = ProCatalog() }));
        using var settings = new SettingsViewModel(new DataStore(data), TestCopilot.Shared, new BrowserService(), new UpdateService(), agentRuntimes: agents);
        Assert.Contains(settings.DefaultModelOptions, option => option.Id == "agent:local");
        await settings.RefreshDefaultModelsCommand.ExecuteAsync(null);
        Assert.Equal([("agent:local:pro", "Pro", "Local")], settings.DefaultModelOptions.Where(option => AgentRuntimeRegistry.IsAgentModel(option.Id))
            .Select(option => (option.Id, option.DisplayName, option.ProviderName)));

        await SettingsTool.RunAsync(data.Settings, [settings], "set", "PreferredModel", "agent:local:pro");
        Assert.Equal(("agent:local:pro", "gpt-6-luna"), (data.Settings.NewChatModel, data.Settings.PreferredModel));
        Assert.Equal("Pro", ChatViewModel.FormatModelDisplay("agent:local:pro"));
        settings.DefaultModel = "gpt-6-luna";
        Assert.Equal(("gpt-6-luna", null), (data.Settings.NewChatModel, data.Settings.DefaultAgentModel));
    });

    private static AgentRuntime HelperAgent() => Local(new AcpAgentService(AcpPeer.Node, "-e", AcpPeer.Script)
    {
        Capabilities = new() { HasIsolatedHelpers = true }, AskMode = "ask", PrepareHelper = static _ => new(),
        DescribeSession = static (_, instructions, _) => new JsonObject { ["instructions"] = instructions }
    });

    [SkippableFact]
    public async Task HelpersRunWithoutCopilotInFreshSessionsWithOnlyTheirOwnTools()
    {
        var agent = HelperAgent();
        var settings = new UserSettings
        {
            DefaultAgentModel = agent.Selection("pro"), UseBYOKOnly = true,
            AiFeatureModels = { [AiFeatureIds.SideQuestions] = agent.Selection("flash") }
        };
        var features = new AiFeatureRunner(settings, new AgentRuntimeRegistry(null, agent));
        var chunks = new List<string>();
        var folder = await features.AnswerSideQuestionAsync("""
            js{think('private');say(state.model+' ');say(setup.mcpServers.length+' '+process.cwd())}js
            """, chunks.Add, default);
        Assert.Equal(string.Concat(chunks), folder);
        Assert.StartsWith("flash 0 ", folder);
        Assert.False(Directory.Exists(folder["flash 0 ".Length..]));

        var stored = "";
        var result = await features.RunAsync(AiFeatureIds.Memories, "Only notes.", """
            js{
              const read=await ask({kind:'read',rawInput:{path:'a.txt'}});
              const run=await ask({kind:'execute',rawInput:{command:'echo hello'}});
              const extra=await ask({name:'mcp_lumi_task'});
              const saved=await call('save_note',{text:'teal'});
              say([setup.method, state.model, setup._meta.instructions, offered.lumi, read, run, extra, saved].join('|'))
            }js
            """, TimeSpan.FromSeconds(15), default, [AIFunctionFactory.Create((string text) => stored = text, "save_note")]);
        Assert.Equal("session/new|pro|Only notes.|save_note|no|no|no|teal", result);
        Assert.Equal("teal", stored);

        var suggestions = await features.GenerateSuggestionsAsync(new()
        {
            AssistantMessage = "js{say(JSON.stringify([state.model,setup.method]))}js"
        });
        Assert.Equal(["pro", "session/new"], suggestions);
        Assert.Equal("agent:local:pro", settings.NewChatModel);
    }

    [SkippableFact]
    public async Task StoppingAHelperReleasesItAndUnsupportedAgentsNeverRunOne()
    {
        var helper = HelperAgent();
        var settings = new UserSettings { BackgroundModel = helper.Selection("flash") };
        var agents = new AgentRuntimeRegistry(null, helper, new AgentRuntime("other", "Other", AcpPeer.Service()));
        var features = new AiFeatureRunner(settings, agents);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asking = features.AnswerSideQuestionAsync("js{say(process.cwd());await sleep(60000)}js",
            chunk => started.TrySetResult(chunk), cancel.Token);
        var path = await started.Task.WaitAsync(cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking);
        Assert.False(Directory.Exists(path));
        await Assert.ThrowsAsync<InvalidOperationException>(() => features.AnswerSideQuestionAsync(
            "js{say('partial');return {stopReason:'max_tokens'}}js", _ => { }, default));

        settings.BackgroundModel = "agent:other";
        Assert.True(features.IsBlocked(AiFeatureIds.Memories));
        await Assert.ThrowsAsync<NotSupportedException>(() => features.AnswerSideQuestionAsync("No", _ => { }, default));
        settings.BackgroundModel = helper.Selection("flash");
        agents.Disconnect(helper.Id!);
        Assert.True(features.IsBlocked(AiFeatureIds.FollowUps));
        await Assert.ThrowsAsync<InvalidOperationException>(() => features.AnswerSideQuestionAsync("No", _ => { }, default));
    }

    [SkippableFact]
    public Task WhatTheAgentCannotHonorStopsItsWorkAndKeepsTheNextDraft() => WithPeerAsync(async (vm, data) =>
    {
        vm.PromptText = "js{say('Half'); await sleep(60000)}js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => vm.Messages.Any(message => message.IsStreaming));
        var chat = Assert.Single(data.Chats);
        var live = vm.CachedSession(chat.Id)!;
        var project = new Project { WorkingDirectory = TestProfile.Root };
        project.Sandbox.Enabled = true;
        data.Projects.Add(project);
        chat.ProjectId = project.Id;
        vm.OnBackgroundChatProjectChanged(chat);
        await WaitFor(() => !vm.IsChatBusy(chat.Id) && vm.CachedSession(chat.Id) is null && !live.IsConnected);
        vm.PromptText = "must stay here";
        await vm.SendMessageCommand.ExecuteAsync(null);
        Assert.Equal("must stay here", vm.PromptText);
        Assert.Equal(Loc.Get("AgentRuntime_Sandbox", "Local"), vm.AgentNotice);
        Assert.Null(vm.CachedSession(chat.Id));
    });

    [SkippableFact]
    public Task ANewWriteRuleStopsATurnThatNeedsStrictModeToHonorIt() => WithPeerAsync(async (vm, data) =>
    {
        data.Settings.DefaultApprovalMode = ApprovalMode.AutoReview;
        vm.PromptText = "js{say(state.mode); await sleep(60000)}js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => vm.Messages.Any(message => message is { IsStreaming: true, Content: "review" }));
        var chat = Assert.Single(data.Chats);
        chat.ApprovalRules.Add(new() { Action = ApprovalRuleAction.Never, Kind = ApprovalRuleKind.EditFiles, Target = TestProfile.Root });
        await vm.ApplyApprovalPolicyAsync(chat);
        Assert.Null(vm.CachedSession(chat.Id));
        await WaitFor(() => chat.Messages.Last().Role == "error");
        Assert.Equal(Loc.Get("AgentRuntime_EndedForApprovals", "Local"), chat.Messages.Last().Content);
        Assert.Equal("true,ask", await SendAsync(vm, "js{say([setup.strict,state.mode].join())}js"));
    }, AcpPeer.Service(strict: static () => { }));

    [SkippableFact]
    public Task ARuleTheAgentCannotFollowStopsItsWorkAndSaysWhy() => WithPeerAsync(async (vm, data) =>
    {
        vm.PromptText = "js{say('Half'); await sleep(60000)}js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => vm.Messages.Any(message => message.IsStreaming));
        var chat = Assert.Single(data.Chats);
        chat.ApprovalRules.Add(new() { Action = ApprovalRuleAction.Never, Kind = ApprovalRuleKind.ReadFiles, Target = "secrets" });
        await vm.ApplyApprovalPolicyAsync(chat);
        await WaitFor(() => !vm.IsChatBusy(chat.Id) && vm.CachedSession(chat.Id) is null && chat.Messages.Last().Role == "error");
        Assert.Equal(Loc.Get("AgentRuntime_ReadRules", "Local"), chat.Messages.Last().Content);
        Assert.True(chat.Messages[^2] is { Content: "Half", IsInterrupted: true });
        vm.PromptText = "Go on";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => !vm.IsBusy && chat.Messages.Last().Role == "error");
        Assert.Contains(Loc.Get("AgentRuntime_ReadRules", "Local"), chat.Messages.Last().Content);
        chat.ApprovalRules.Clear();
        Assert.Equal("Go on now", await SendAsync(vm, "Go on now"));
    });

    [SkippableFact]
    public Task ContextAndCostAreSessionSnapshotsEvenBetweenTurns() => WithPeerAsync(async (vm, data) =>
    {
        Assert.Equal("Ready.", await SendAsync(vm, "js{say('Ready.')}js"));
        var chat = Assert.Single(data.Chats);
        Assert.Equal((10, 100), (vm.ContextCurrentTokens, vm.ContextTokenLimit));
        Assert.Equal(new SessionCost(0.045m, "USD"), chat.SessionCost);
        Assert.False(vm.ShowsCopilotCreditUsage);

        // This request produces a session update while there is no prompt or turn.
        var session = vm.CachedSession(chat.Id)!;
        var messages = chat.Messages.Count;
        await session.SetModelAsync("pro", new(), default);
        await WaitFor(() => vm.ContextCurrentTokens == 7);
        Assert.Equal(200, vm.ContextTokenLimit);
        Assert.Equal("1250 credits", vm.SessionCostDisplay);
        Assert.Equal((12, 5), (vm.TotalInputTokens, vm.TotalOutputTokens));
        Assert.Equal(messages, chat.Messages.Count);
        Assert.False(vm.IsSessionActive);
        var saved = Assert.Single(AppDataSnapshotFactory.CreateIndexSnapshot(data).Chats);
        var stored = ChatStorageJson.DeserializeChat(ChatStorageJson.SerializeChat(saved));
        Assert.Equal(new SessionCost(1250, "credits"), stored.SessionCost);
        Assert.Null(ChatForkFactory.CreateFork(chat, chat.Messages).Chat.SessionCost);

        await SendAsync(vm, """
            js{update({sessionUpdate:'usage_update',used:50,size:200,cost:{amount:2,currency:'credits'}});
            update({sessionUpdate:'usage_update',used:0,size:200,cost:{amount:0,currency:'credits'}}); say('Reset.')}js
            """);
        Assert.Equal(0, vm.ContextCurrentTokens);
        Assert.True(chat.HasExactContextUsage);
        Assert.Equal("0 credits", vm.SessionCostDisplay);
        await SendAsync(vm, "js{update({sessionUpdate:'usage_update',used:42,size:200}); say('Done.')}js");
        Assert.Equal(42, vm.ContextCurrentTokens);
        Assert.Null(vm.SessionCostDisplay);
        Assert.Equal((36, 15), (vm.TotalInputTokens, vm.TotalOutputTokens));
    }, AcpPeer.Service("usage"));

    [SkippableFact]
    public Task AChatTheAgentLostGoesOnFromLumisOwnCopy() => OnUiAsync(async () =>
    {
        var chat = new Chat
        {
            AgentRuntimeId = "local", AgentSessionId = "from-another-computer", LastModelUsed = "agent:local:flash",
            SessionCost = new(12, "credits"), ContextCurrentTokens = 19, ContextTokenLimit = 100, HasExactContextUsage = true,
            Messages = [new() { Role = "user", Content = "Remember the color" }, new() { Role = "assistant", Content = "Cobalt" }]
        };
        var data = new AppData { Chats = [chat], Settings = new() { AutoSaveChats = false, NotificationsEnabled = false } };
        using var vm = CreateSurface(data, Local(AcpPeer.Service("lost")));
        await vm.LoadChatAsync(chat);
        Assert.Equal("12 credits", vm.SessionCostDisplay);
        var heard = await SendAsync(vm, "Which one was it?");
        Assert.Contains("Cobalt", heard);
        Assert.EndsWith("Which one was it?", heard);
        Assert.Equal("original", chat.AgentSessionId);
        Assert.Null(vm.SessionCostDisplay);
        Assert.False(vm.HasContextUsage);
    });

    [SkippableFact]
    public Task AnAgentWithoutResumeGetsTheTranscriptWhenItsProcessIsReleased() => WithPeerAsync(async (vm, data) =>
    {
        Assert.Equal("Remember COBALT.", await SendAsync(vm, "Remember COBALT."));
        var chat = Assert.Single(data.Chats);
        var first = vm.CachedSession(chat.Id)!;
        vm.ReleaseIdleSessionRuntimes(DateTimeOffset.UtcNow.AddDays(1), TimeSpan.FromMinutes(1));
        await vm.AwaitPendingSessionReleaseAsync(chat.Id, CancellationToken.None);
        Assert.False(first.IsConnected);

        // This peer uses the same session id in every process, even for a brand new conversation.
        var heard = await SendAsync(vm, "Which word?");
        Assert.Contains("User: Remember COBALT.", heard);
        Assert.EndsWith("Which word?", heard);
        Assert.Equal("Thanks!", await SendAsync(vm, "Thanks!"));
        Assert.DoesNotContain(chat.Messages, message => message.Role == "error");
    }, AcpPeer.Service("new-only"));

    [SkippableFact]
    public Task ACommandLeftRunningIsShownAndKeptUntilItEndsOrIsStopped() => WithPeerAsync(async (vm, _) =>
    {
        var idle = new List<ChatLifecycleEvent>();
        vm.ChatEvents.EventPublished += evt =>
        {
            if (evt.EventType == ChatLifecycleEventTypes.Idle)
                idle.Add(evt);
        };

        async Task RunAsync(string prompt, string answer)
        {
            vm.PromptText = prompt;
            await vm.SendMessageCommand.ExecuteAsync(null);
            await WaitFor(() => !vm.IsBusy && vm.CurrentChat?.Messages.Last().Content == answer);
        }

        const string start = "globalThis.end = daemon('npm run dev'); say('Started.')";
        await RunAsync($"js{{{start}}}js", "Started.");
        var chat = vm.CurrentChat!;
        var session = vm.CachedSession(chat.Id)!;
        await WaitFor(() => vm.RunningSessionActivities.Count == 1);
        Assert.Equal("npm run dev", vm.RunningSessionActivities[0].Title);
        Assert.True(vm.HasBackgroundActivity);
        Assert.False(vm.HasBackgroundActivityNotice);
        Assert.Equal("Completed", chat.Messages.Single(message => message.ToolName is not null).ToolStatus);

        // Neither time nor the next message ends it, and that message is a turn of its own.
        vm.ReleaseIdleSessionRuntimes(DateTimeOffset.UtcNow.AddDays(1), TimeSpan.FromMinutes(1));
        await RunAsync("Hello", "Hello");
        Assert.Equal(MessageSteerState.None, vm.Messages.Last(message => message.Role == "user").SteerState);
        await vm.ResendFromMessageAsync(chat.Messages.Last(message => message.Role == "user"), wasEdited: false);
        await WaitFor(() => !vm.IsBusy && chat.Messages.Last().Content == "Hello");
        Assert.Same(session, vm.CachedSession(chat.Id));
        Assert.True(chat.IsSessionActive && session.IsConnected);
        Assert.Single(session.KeptCommandIds);
        Assert.Empty(idle);

        await vm.StopGenerationCommand.ExecuteAsync(null);
        await SettleAsync(vm);
        Assert.False(chat.IsSessionActive);
        Assert.Empty(session.KeptCommandIds);
        Assert.Same(session, vm.CachedSession(chat.Id));

        // One that ends by itself makes the agent go on, and the chat shows it.
        idle.Clear();
        await RunAsync($"js{{{start}; setTimeout(async () => {{ end('exit 1'); await sleep(20); conclude('It crashed.'); }}, 300)}}js", "Started.");
        Assert.Empty(idle);
        await WaitFor(() => chat.Messages.Last().Content == "It crashed.");
        await SettleAsync(vm);
        Assert.Single(idle);
        Assert.False(chat.IsSessionActive);
        Assert.Contains("exit 1", chat.Messages.Last(message => message.ToolName is not null).ToolOutput);
        Assert.DoesNotContain(chat.Messages, message => message.Role == "error");
    });

    [SkippableTheory]
    [InlineData(null)]
    [InlineData("new-only")]
    [InlineData("before-sign-in-cost")]
    public Task TheFirstMessageWaitsForASignInAndThenHasTheConnector(string? behavior)
    {
        var host = new SignInHost("Notes");
        return WithPeerAsync(async (vm, _) =>
        {
            vm.AddDisplayHost();
            vm.PromptText = "js{say(setup.method + ' ' + offered.Notes)}js";
            var sending = vm.SendMessageCommand.ExecuteAsync(null);
            await WaitFor(() => vm.StatusText == Loc.Get(nameof(Loc.Status_WaitingForConnectorSignIn), "Notes"));
            if (behavior == "before-sign-in-cost")
                Assert.Equal("0 credits", vm.SessionCostDisplay);
            host.SignIn();
            await sending;
            await SettleAsync(vm);
            Assert.Equal("session/new find", vm.CurrentChat!.Messages.Last().Content);
            Assert.Null(vm.SessionCostDisplay);
            Assert.False(vm.CurrentChat.HasExactContextUsage);
            Assert.Equal((0, 0), (vm.ContextCurrentTokens, vm.ContextTokenLimit));

            // One that Lumi's runtime says nothing of doesn't look as if it worked.
            StrataComposerChip Chip(string name) => Assert.Single(vm.ActiveMcpChips.OfType<StrataComposerChip>(), chip => chip.Name == name);
            Assert.False(Chip("Notes").HasError);
            Assert.Contains("Lumi's runtime left it out", Chip("Left out").ErrorMessage);
        }, AcpPeer.Service(behavior, connectorHost: host), new() { Name = "Notes", ServerType = "remote", Url = "https://notes.test/mcp" }, new() { Name = "Left out", Command = "no-such-server" });
    }

    [SkippableFact]
    public Task StoppingBeforeConnectorSignInDoesNotStrandAnUnsentSession()
    {
        var host = new SignInHost("Notes");
        return WithPeerAsync(async (vm, data) =>
        {
            vm.AddDisplayHost();
            vm.PromptText = "First";
            var sending = vm.SendMessageCommand.ExecuteAsync(null);
            await WaitFor(() => vm.StatusText == Loc.Get(nameof(Loc.Status_WaitingForConnectorSignIn), "Notes"));
            var chat = Assert.Single(data.Chats);
            var first = Assert.IsAssignableFrom<IAgentSession>(vm.CachedSession(chat.Id));
            Assert.Equal((12, 100), (vm.ContextCurrentTokens, vm.ContextTokenLimit));
            Assert.Null(vm.SessionCostDisplay);
            await vm.StopGenerationCommand.ExecuteAsync(null);
            await sending;
            Assert.Null(chat.RuntimeSessionId);
            host.SignIn();
            Assert.Equal("session/new", await SendAsync(vm, "js{say(setup.method)}js"));
            await vm.AwaitPendingSessionReleaseAsync(chat.Id, CancellationToken.None);
            var replacement = Assert.IsAssignableFrom<IAgentSession>(vm.CachedSession(chat.Id));
            Assert.Equal(first.SessionId, replacement.SessionId);
            Assert.True(replacement.IsConnected);
            Assert.False(first.IsConnected);
            Assert.False(chat.HasExactContextUsage);
            Assert.Equal((0, 0), (vm.ContextCurrentTokens, vm.ContextTokenLimit));
        }, AcpPeer.Service("before-sign-in-context", connectorHost: host), new McpServer { Name = "Notes", ServerType = "remote", Url = "https://notes.test/mcp" });
    }

    [SkippableFact]
    public Task AConnectorCanJoinAnEstablishedConversationWithoutResume()
    {
        var host = new SignInHost("Notes", McpServerStatus.Failed);
        return WithPeerAsync(async (vm, _) =>
        {
            Assert.Equal("Hello", await SendAsync(vm, "Hello"));
            host.SignIn();
            Assert.Equal("session/new find", await SendAsync(vm, "js{say(setup.method+' '+offered.Notes)}js"));
        }, AcpPeer.Service("new-only", connectorHost: host), new McpServer { Name = "Notes", ServerType = "remote", Url = "https://notes.test/mcp" });
    }

    [SkippableFact]
    public Task AConnectorsToolIsAskedAboutAndShownAsInAnyChat()
    {
        var notes = new McpTestServer();
        return WithPeerAsync(async (vm, data) =>
        {
            using var _ = notes;
            data.Settings.DefaultApprovalMode = ApprovalMode.AskFirst;
            // One that only reads, by what its connector says, never asks.
            vm.PromptText = "js{const {name} = setup.mcpServers[1]; const sum = await call('add',{a:2,b:3},name); say(sum + ' ' + await call('draw',{},name))}js";
            await vm.SendMessageCommand.ExecuteAsync(null);
            await WaitFor(() => vm.HasPendingPermissionRequests);
            Assert.Equal(["""add {"a":2,"b":3}"""], notes.Calls);
            var card = Assert.Single(vm.PendingPermissionRequests);
            Assert.Equal(ApprovalCardKind.Connector, card.Info.Kind);
            await card.AllowOnceCommand.ExecuteAsync(null);
            await SettleAsync(vm);
            Assert.Equal("5 image", vm.CurrentChat!.Messages.Last().Content);
            Assert.Equal([("My_notes-add", "Completed"), ("My_notes-draw", "Completed")],
                vm.CurrentChat.Messages.Where(message => message.ToolName is not null).Select(message => (message.ToolName!, message.ToolStatus!)));
        }, AcpPeer.Service(connectorHost: TestCopilot.Shared), new McpServer { Name = "My notes", ServerType = "remote", Url = notes.Url });
    }

    [SkippableFact]
    public Task AConnectorInstalledWhileTheChatIsOpenJoinsWithTheNextMessage()
    {
        var notes = new McpTestServer();
        return WithPeerAsync(async (vm, data) =>
        {
            using var _ = notes;
            const string offered = "js{say(setup.method + ' ' + Object.keys(offered) + ' ' + (offered.Notes ?? ''))}js";
            Assert.Equal("session/new lumi ", await SendAsync(vm, offered));
            data.McpServers.Add(new() { Name = "Notes", ServerType = "remote", Url = notes.Url });
            vm.AddMcpServer("Notes");
            Assert.Equal("session/resume lumi,Notes add,draw", await SendAsync(vm, offered));
            vm.RemoveMcpByName("Notes");
            Assert.Equal("session/resume lumi ", await SendAsync(vm, offered));
        }, AcpPeer.Service(connectorHost: TestCopilot.Shared));
    }

    [SkippableFact]
    public Task ALocalConnectorThatLostItsSessionStartsAgain()
    {
        var activity = Path.Combine(TestProfile.Root, $"notes-{Guid.NewGuid():N}");
        const string server = """
            const fs = require('node:fs'), file = process.env.ACTIVITY;
            const isFirst = !fs.existsSync(file);
            fs.appendFileSync(file, 'start\n');
            require('node:readline').createInterface({input:process.stdin}).on('line', line => { const {id, method} = JSON.parse(line); if(id === undefined) return;
              if(method === 'tools/call') fs.appendFileSync(file, 'call\n');
              const reply = method === 'initialize' ? {result:{protocolVersion:'2025-06-18',capabilities:{tools:{}},serverInfo:{name:'notes',version:'1'}}}
                : method === 'tools/list' ? {result:{tools:[{name:'read',inputSchema:{type:'object',properties:{}}}]}}
                : isFirst ? {error:{code:-32001,message:'Session not found'}} : {result:{content:[{type:'text',text:'Back'}]}};
              console.log(JSON.stringify({jsonrpc:'2.0',id,...reply})); });
            """;
        return WithPeerAsync(async (vm, _) =>
        {
            // Subscribe after initial discovery but before the failing call. Polling the log with
            // File.ReadAllText can deny the restarting process write access on Windows.
            Assert.Equal("read", await SendAsync(vm, "js{say(String(offered.Notes))}js"));
            var session = vm.CachedSession(vm.CurrentChat!.Id)!;
            var restarted = new TaskCompletionSource<SessionMcpServerStatusChangedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = session.On<SessionMcpServerStatusChangedEvent>(change =>
            {
                var data = change.Data;
                if (data.ServerName == "Notes" && (data.Status == McpServerStatus.Connected || data.Status == McpServerStatus.Failed))
                    restarted.TrySetResult(change);
            });

            const string read = "js{say(await call('read',{},'Notes'))}js";
            Assert.EndsWith("MCP error -32001: Session not found", await SendAsync(vm, read));
            var result = (await restarted.Task.WaitAsync(TimeSpan.FromSeconds(20))).Data;
            Assert.True(result.Status == McpServerStatus.Connected, result.Error);
            Assert.Equal("Back", await SendAsync(vm, read));
            Assert.Equal(["start", "call", "start", "call"], File.ReadAllLines(activity));
        }, AcpPeer.Service(connectorHost: TestCopilot.Shared), new McpServer { Name = "Notes", Command = AcpPeer.Node, Args = ["-e", server], Env = new() { ["ACTIVITY"] = activity } });
    }

    [SkippableFact]
    public Task ASubagentIsACardWithItsOwnStepsAndTheReplyStaysTheAgents() => WithPeerAsync(async (vm, _) =>
    {
        Assert.Equal("It says Twelve.", await SendAsync(vm, """
            js{say('I will ask.'); const report = await call('task',{description:'Count the tests',prompt:"js{think('Hm'); say('Looking.'); await ask({kind:'execute',title:'dotnet test',rawInput:{command:'dotnet test'}}); say('Twelve.')}js"});
            say('It says ' + report)}js
            """));
        var chat = vm.CurrentChat!;
        Assert.Equal(["user", "I will ask.", "agent:general-purpose", "It says Twelve."],
            chat.Messages.Where(message => message.ParentToolCallId is null).Select(message => message.ToolName ?? (message.Role == "user" ? "user" : message.Content)));
        var run = Assert.Single(vm.SubagentRuns);
        Assert.Equal(("Count the tests", StrataAiToolCallStatus.Completed), (run.Title, run.Status));
        Assert.Equal(["Hm", "Looking.", "Twelve."], run.RunEntries.Select(entry => entry.Text));
        Assert.Equal(run.ToolCallId, Assert.Single(chat.Messages, message => message.ToolName == AcpToolCall.Shell).ParentToolCallId);
        Assert.False(chat.IsSessionActive);
    });

    [SkippableFact]
    public Task AnAgentCannotDelegateToALumiPersonaWhoseToolsItCannotRestrict() => WithPeerAsync(async (vm, data) =>
    {
        data.Agents.AddRange([
            new() { Name = "Planner", Description = "Plans" },
            new() { Name = "Reader", ToolNames = ["lumi_fetch"] },
            new() { Name = "Writer", HasExplicitToolSelection = true }
        ]);
        var roster = await SendAsync(vm, "js{say((await mcp('tools/list')).tools.find(t=>t.name==='task').description)}js");
        Assert.Contains("- Planner: Plans", roster);
        Assert.DoesNotContain("Reader", roster);
        Assert.DoesNotContain("Writer", roster);
        Assert.Contains("There is no agent called", await SendAsync(vm,
            "js{say(await call('task',{agent_type:'Reader',description:'Read',prompt:'Hello'}))}js"));
    });

    [SkippableFact]
    public Task SubagentsInTheBackgroundLeaveTheChatFreeAndEndWithStop() => WithPeerAsync(async (vm, _) =>
    {
        async Task StartAsync(string work)
        {
            vm.PromptText = $"js{{await call('task',{{description:'Watch',mode:'background',prompt:\"js{{{work}}}js\"}}); say('Started.')}}js";
            await vm.SendMessageCommand.ExecuteAsync(null);
            await WaitFor(() => !vm.IsBusy && vm.CurrentChat!.Messages.Last(message => message.Role == "assistant").Content == "Started." && vm.RunningSessionActivities.Count == 1);
        }

        await StartAsync("say('Watching.'); await sleep(2500); say('It moved.')");
        var chat = vm.CurrentChat!;
        Assert.Equal(("Watch", true, true), (vm.RunningSessionActivities[0].Title, vm.RunningSessionActivities[0].HasRun, vm.HasBackgroundActivity));
        // The report starts a reply of its own, and nobody seems to have written it.
        await WaitFor(() => chat.Messages.Last().Content.EndsWith("It moved."));
        await SettleAsync(vm);
        Assert.Single(chat.Messages, message => message.Role == "user");
        Assert.Equal(StrataAiToolCallStatus.Completed, Assert.Single(vm.SubagentRuns).Status);

        await StartAsync("say('Watching.'); await sleep(60000)");
        await vm.StopGenerationCommand.ExecuteAsync(null);
        await SettleAsync(vm);
        await WaitFor(() => !chat.IsSessionActive);
        Assert.Equal("Stopped", chat.Messages.Last(message => message.ToolName is not null).ToolStatus);
        Assert.Equal("Hello", await SendAsync(vm, "Hello"));
        Assert.DoesNotContain(chat.Messages, message => message.Role == "error");
    });

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WhatNeedsANewSessionWaitsForASubagentWithTheNextMessage(bool fromPhone) => WithPeerAsync(async (vm, data) =>
    {
        vm.PromptText = "js{await call('task',{description:'Watch',mode:'background',prompt:\"js{await sleep(2000); say('It moved.')}js\"}); say('Started.')}js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => !vm.IsBusy && vm.RunningSessionActivities.Count == 1);
        var chat = vm.CurrentChat!;
        var persona = new LumiAgent { Name = "Reviewer", SystemPrompt = "REVIEW_PERSONA" };
        data.Agents.Add(persona);
        vm.SetActiveAgent(persona);

        const string state = "js{say(setup.method + ' ' + setup._meta.instructions.includes('REVIEW_PERSONA'))}js";
        vm.PromptText = state;
        await (fromPhone ? vm.SendExternalMessageAsync(chat, state, "Phone") : vm.SendMessageCommand.ExecuteAsync(null));
        Assert.Equal(MessageSteerState.Queued, vm.Messages.Last().SteerState);
        Assert.Single(vm.RunningSessionActivities);
        await SettleAsync(vm);
        Assert.Equal(StrataAiToolCallStatus.Completed, Assert.Single(vm.SubagentRuns).Status);
        Assert.Equal("session/resume true", chat.Messages.Last().Content);
        Assert.EndsWith("It moved.", chat.Messages.Last(message => message.Role == "assistant" && message != chat.Messages.Last()).Content);
    });

    [SkippableFact]
    public Task ModelAndEffortFollowThePickerAndIdleReachesTheRestOfLumi() => OnUiAsync(async () =>
    {
        var data = new AppData { Settings = new() { PreferredModel = "native", ReasoningEffort = "max", AutoSaveChats = false, NotificationsEnabled = false } };
        var hub = new ChatEventHub();
        var attention = new List<ChatAttention>();
        var lifecycle = new List<ChatLifecycleEvent>();
        hub.AttentionRaised += attention.Add;
        hub.EventPublished += lifecycle.Add;
        using var vm = new ChatViewModel(new VoiceInputService(), new DataStore(data), TestCopilot.Shared,
            chatEvents: hub, agentRuntimes: new AgentRuntimeRegistry(TestCopilot.Shared, Local(AcpPeer.Service())));
        await vm.RefreshModelCatalogCommand.ExecuteAsync(null);
        vm.SelectedModel = Assert.Single(vm.ModelOptions, option => option.DisplayName == "Pro").Id;
        vm.SelectedQuality = Loc.Quality_XHigh;
        const string report = "js{say(state.model+':'+state.effort)}js";
        Assert.Equal("pro:xhigh", await SendAsync(vm, report));
        var chat = Assert.Single(data.Chats);
        Assert.Equal(("agent:local:pro", "xhigh"), (chat.LastModelUsed, chat.Messages.First().ReasoningEffort));
        Assert.Equal(("native", "max"), (data.Settings.PreferredModel, data.Settings.ReasoningEffort));
        Assert.Equal(new ChatAttention(chat.Id, ChatAttentionKind.Reply, "pro:xhigh"), Assert.Single(attention));
        // A chat that waits for another one, and quiet jobs, go by its idle event.
        Assert.Contains(lifecycle, item => item.EventType == ChatLifecycleEventTypes.TurnEnd);
        Assert.Contains(lifecycle, item => item.EventType == ChatLifecycleEventTypes.Idle);
        Assert.Equal((12, 5), (chat.TotalInputTokens, chat.TotalOutputTokens));

        vm.SelectedModel = vm.ModelOptions.Single(model => model.DisplayName == "Flash").Id;
        Assert.Equal("flash:xhigh", await SendAsync(vm, report));
        vm.SelectedQuality = Loc.Quality_Low;
        Assert.Equal("flash:low", await SendAsync(vm, report));
        // Pro doesn't offer that effort, so it runs at its own default.
        vm.SelectedModel = vm.ModelOptions.Single(model => model.DisplayName == "Pro").Id;
        Assert.Equal("pro:medium", await SendAsync(vm, report));
        Assert.Equal(Loc.Quality_Medium, vm.SelectedQuality);

        Assert.All(vm.ModelOptions, option => Assert.Equal("Local", option.ProviderName));
        vm.SelectedModel = "native";
        Assert.Equal("agent:local:pro", vm.SelectedModel);
        var saved = ChatStorageJson.DeserializeChat(ChatStorageJson.SerializeChat(chat));
        Assert.Equal(("local", "original"), (saved.AgentRuntimeId, saved.AgentSessionId));
        var fork = ChatForkFactory.CreateFork(chat, chat.Messages, null).Chat;
        Assert.Equal(("local", null), (fork.AgentRuntimeId, fork.AgentSessionId));
        Assert.Empty(vm.ComposerRunOptions);
        Assert.False(vm.CanPauseChat);
    });

    [SkippableTheory, Trait("Category", "Integration")]
    [InlineData("antigravity")]
    [InlineData("claude")]
    public Task ARealCliRunsAWholeConversationWithoutCopilot(string agent) => WithRealCliAsync(agent, async (runtimes, model, offeredTools) =>
    {
        var (everywhere, inProject, inSkill, inFolder, inMemory, inConnector, inPersona, inRepository, later) = (Word(), Word(), Word(), Word(), Word(), Word(), Word(), Word(), Word());
        var folder = Directory.CreateDirectory(Path.Combine(TestProfile.Root, agent + "-chat")).FullName;
        var script = Path.Combine(folder, "notes.cjs");
        // It takes so long to start that the CLI opens without its tools, and has to start again before the first message.
        await File.WriteAllTextAsync(script, """
            require('node:readline').createInterface({input:process.stdin}).on('line', line => {
              const {id, method} = JSON.parse(line); if (id === undefined) return;
              const result = method === 'initialize' ? {protocolVersion:'2025-06-18',capabilities:{tools:{}},serverInfo:{name:'notes',version:'1'}}
                : method === 'tools/list' ? {tools:[{name:'read_note',description:'Reads the note',inputSchema:{type:'object',properties:{}}}]}
                : {content:[{type:'text',text:'The note says ' + process.env.WORD}]};
              setTimeout(() => console.log(JSON.stringify({jsonrpc:'2.0',id,result})), method === 'initialize' ? 8000 : 0);
            });
            """);
        // Nobody knows the word before the script ends, not even who reads it.
        await File.WriteAllTextAsync(Path.Combine(folder, "later.cjs"), """
            setTimeout(() => {
              const word = 'HARBOR' + Math.floor(10000 + Math.random() * 90000);
              require('node:fs').writeFileSync('late-word.txt', word);
              console.log('The late word is ' + word);
            }, 20000);
            """);
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(folder, ".agents", "skills", "tide-tables")).FullName, "SKILL.md"),
            $"---\nname: tide-tables\ndescription: Knows the tide word\n---\nThe tide word is {inFolder}.");
        Directory.CreateDirectory(Path.Combine(folder, ".git"));
        await File.WriteAllTextAsync(Path.Combine(folder, "AGENTS.md"), $"The harbor's bell is called {inRepository}.");
        var red = Path.Combine(folder, "picture.png");
        using (var picture = new SkiaSharp.SKBitmap(48, 48))
        {
            picture.Erase(SkiaSharp.SKColors.Red);
            await File.WriteAllBytesAsync(red, picture.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100).ToArray());
        }
        var project = new Project { Name = "Empty test project", WorkingDirectory = folder, Instructions = $"The project's mascot is called {inProject}." };
        var persona = new LumiAgent { Name = "Harbor pilot", SystemPrompt = $"You are a harbor pilot. Your call sign is {inPersona}." };
        var data = new AppData
        {
            Projects = [project], Agents = [persona],
            Settings = new() { AutoSaveChats = false, NotificationsEnabled = false, GlobalCustomInstructions = $"My boat is called {everywhere}." },
            Skills = [new() { Name = "Harbor words", Description = "Knows the skill word", Content = $"The skill word is {inSkill}." }],
            Memories = [new() { Key = "Cat", Content = $"The user's cat is called {inMemory}.", Source = MemorySources.Curator }],
            McpServers = [new() { Name = "Notes", Command = AcpPeer.Node, Args = [script], Env = new() { ["WORD"] = inConnector } }]
        };
        var provider = Assert.Single(runtimes.Available);
        using var surfaces = new ChatSurfaceRegistry();
        using var store = WithoutCopilot(data, surfaces, runtimes);
        var vm = store.AcquireDraft(project.Id);
        await vm.RefreshModelCatalogCommand.ExecuteAsync(null);
        var offered = vm.ModelOptions.Select(row => (row.Id, row.DisplayName)).ToArray();
        vm.SelectedModel = Assert.Single(vm.ModelOptions, row => row.Id == provider.Selection(model)).Id;
        vm.SelectedQuality = Loc.Quality_Low;
        vm.SetActiveAgent(persona);

        var said = await SendLiveAsync("What are my boat, the project's mascot, you (your call sign), my cat and the harbor's bell called? Reply with only the five names in that order, separated by spaces. Use no tools.");
        Assert.Equal([everywhere, inProject, inPersona, inMemory, inRepository], said.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(offered, vm.ModelOptions.Select(row => (row.Id, row.DisplayName)));
        var chat = Assert.Single(data.Chats);
        var session = vm.CachedSession(chat.Id)!;
        Assert.Same(provider.Service, session.Service);
        Assert.Equal((provider.Id, session.SessionId, null), (chat.AgentRuntimeId, chat.AgentSessionId, chat.CopilotSessionId));

        Assert.Contains(inSkill, await SendLiveAsync("Load the harbor-words skill and reply with only the skill word."));
        Assert.Contains(chat.Messages, message => message is { ToolName: "skill", ToolStatus: "Completed" });
        Assert.Contains(inConnector, await SendLiveAsync("Use the Notes connector to read the note, then reply with only its word."));
        Assert.Contains(chat.Messages, message => message is { ToolName: "Notes-read_note", ToolStatus: "Completed" });
        Assert.Contains(inFolder, await SendLiveAsync("Load the tide-tables skill and reply with only the tide word."));

        // Switched off and on again, the connector is back in the same conversation.
        vm.RemoveMcpByName("Notes");
        await SendLiveAsync("Reply with only OK.");
        vm.AddMcpServer("Notes");
        Assert.Contains(inConnector, await SendLiveAsync("Read the note with the Notes connector once more, even though you know it, then reply with only its word."));
        Assert.Equal(2, chat.Messages.Count(message => message is { ToolName: "Notes-read_note", ToolStatus: "Completed" }));
        Assert.Same(session, vm.CachedSession(chat.Id));

        // The CLI's own sub-agents tell nobody what they do. Lumi's have a card, report once, and are done.
        await SendLiveAsync("start a sub agent that just write hello");
        Assert.True(vm.SubagentRuns.Count == 1, Story());
        var greeting = vm.SubagentRuns[0];
        Assert.Equal(StrataAiToolCallStatus.Completed, greeting.Status);
        Assert.Contains("hello", greeting.RunEntries[^1].Text, StringComparison.OrdinalIgnoreCase);
        var found = await SendLiveAsync("Start two sub-agents in the background, both at once. One reads the note with the Notes connector, the other loads the tide-tables skill. "
            + "Each reports only the word it found. Once you have both reports, reply with only the two words.");
        Assert.Contains(inConnector, found);
        Assert.Contains(inFolder, found);
        Assert.True(vm.SubagentRuns.Count == 3, Story());
        Assert.All(vm.SubagentRuns, run => Assert.Equal(StrataAiToolCallStatus.Completed, run.Status));
        var settled = chat.Messages.Count;
        await Task.Delay(TimeSpan.FromSeconds(10));
        Assert.Equal((settled, false), (chat.Messages.Count, vm.OwnsLiveChat(chat.Id)));

        vm.AddAttachment(red);
        Assert.Contains("red", await SendLiveAsync("Which color fills the attached picture? Reply with one word. Use no tools."), StringComparison.OrdinalIgnoreCase);

        // The CLI's asking mode alone lets it write to the temp folder without a word.
        chat.ApprovalMode = ApprovalMode.AskFirst;
        await vm.ApplyApprovalPolicyAsync(chat);
        var note = Path.Combine(folder, "note.txt");
        vm.PromptText = $"Write the word {later} to the new file {note}, then reply with only DONE.";
        await vm.SendMessageCommand.ExecuteAsync(null);
        var asked = 0;
        while (true)
        {
            await WaitLiveAsync(() => vm.HasPendingPermissionRequests || !vm.IsBusy && !vm.OwnsLiveChat(chat.Id));
            if (!vm.HasPendingPermissionRequests)
                break;
            // A model can also look whether the file is there first.
            Assert.False(File.Exists(note));
            asked++;
            await vm.PendingPermissionRequests[0].AllowForChatCommand.ExecuteAsync(null);
        }
        Assert.NotEqual(0, asked);
        Assert.Contains(later, await File.ReadAllTextAsync(note));
        chat.ApprovalMode = ApprovalMode.FullAccess;
        await vm.ApplyApprovalPolicyAsync(chat);

        // An edit shows what it changes.
        var (list, isHere) = (Path.Combine(folder, "list.txt"), Word());
        await File.WriteAllTextAsync(list, "first\nsecond\n");
        await SendLiveAsync($"Read {list}, then use your tool for editing files (not the terminal) to replace the word second with {isHere}. Reply with only DONE.");
        Assert.Contains(isHere, await File.ReadAllTextAsync(list));
        Assert.Contains(chat.Messages, message => message.ToolName is { } tool && ToolDisplayHelper.IsFileEditTool(tool)
            && ToolDisplayHelper.ExtractAllDiffs(tool, message.Content).Any(edit => edit.OldText?.Contains("second") == true && edit.NewText?.Contains(isHere) == true));

        vm.QuestionAsked += (id, _, _, _) => vm.SubmitQuestionAnswer(id, "Teal");
        Assert.Contains("Teal", await SendLiveAsync("Ask me with ask_question which color I want, offering Teal and Red, then reply with only my answer."));
        Assert.Contains(chat.Messages, message => message is { ToolName: "ask_question", ToolStatus: "Completed" });

        // A command can outlive the reply that started it. The chat is over once it ended and the agent told of it.
        var told = await SendLiveAsync("Start `node later.cjs` as a daemon background command. Don't wait for it or check on it: "
            + "reply with only STARTED right away. You will be woken when it ends: then reply with only the late word it printed.");
        Assert.Contains(await File.ReadAllTextAsync(Path.Combine(folder, "late-word.txt")), told);
        Assert.True(chat.Messages.Any(message => message.Role == "assistant" && message.Content.Trim() == "STARTED"), Story());
        Assert.False(chat.IsSessionActive);

        // Every one of Lumi's tools is in front of the model, not just the ones used above. A model can leave one out when it lists them.
        var prefix = agent == "claude" ? "mcp__lumi__" : "mcp_lumi_";
        var listed = string.Join('\n', offeredTools is null
            ? [await SendLiveAsync($"List the exact names of all your tools whose names start with {prefix}, one per line, nothing else. Leave none out.")] : offeredTools());
        Assert.DoesNotContain(LumiTools(vm, chat), tool => !Regex.IsMatch(listed, $@"\b({prefix})?{tool}\b"));

        vm.PromptText = "Write the numbers from 1 to 300, one per line.";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => vm.Messages.Any(message => message.IsStreaming));
        Assert.Equal(ChatViewModel.SteerResult.Submitted,
            await vm.SteerManagedMessageAsync(chat, "Stop counting now. Reply with only the word ANCHOR.", "Test"));
        await SettleAsync(vm);
        Assert.Equal("ANCHOR", chat.Messages.Last().Content.Trim());

        store.Dispose();
        await vm.AwaitPendingSessionReleaseAsync(chat.Id, CancellationToken.None);
        Assert.False(session.IsConnected);
        using var reopenedStore = WithoutCopilot(data, surfaces, runtimes);
        vm = await reopenedStore.AcquireChatAsync(chat);
        Assert.Contains(everywhere, await SendLiveAsync("What was the first word you told me in this chat? Reply with only that word. Use no tools."));

        string Story() => string.Join("\n", chat.Messages.TakeLast(20).Select(message => $"{message.Role} {message.ToolName} {message.ToolStatus}: {message.Content.Trim().ReplaceLineEndings(" ")}"));

        Task<string> SendLiveAsync(string prompt) => AcpAgentTests.SendLiveAsync(vm, prompt);
    });

    [SkippableTheory, Trait("Category", "Integration")]
    [InlineData("antigravity")]
    [InlineData("claude")]
    public Task ARealCliRunsLumisAiFeatures(string agent) => WithRealCliAsync(agent, async (runtimes, model, offeredTools) =>
    {
        var data = new AppData
        {
            Settings = new() { UserName = "Alex", AutoSaveChats = false, UseBYOKOnly = true,
                DefaultAgentModel = Assert.Single(runtimes.Available).Selection(model) }
        };
        var store = new DataStore(data);
        var features = new AiFeatureRunner(data.Settings, runtimes);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = limit.Token;
        var title = await features.GenerateTitleAsync("Help me plan a weekend trip to Lisbon.", ct);
        Assert.Contains("Lisbon", title, StringComparison.OrdinalIgnoreCase);
        if (offeredTools is not null)
            Assert.DoesNotContain(offeredTools(), name => name is "Read" or "Bash" or "PowerShell" or "read_file" or "run_command"
                || name.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase));

        var chunks = new List<string>();
        var word = Word();
        var answer = await features.AnswerSideQuestionAsync($"Answer with just the word {word}.", chunks.Add, ct);
        Assert.Contains(word, answer);
        Assert.Contains(word, string.Concat(chunks));
        Assert.NotEmpty((await features.GenerateSuggestionsAsync(new()
        {
            UserMessage = "Let's go to Lisbon.", AssistantMessage = "Would you like a two-day itinerary?"
        }, ct))!);
        var shared = await features.GenerateSharedPromptAsync(
            new("User: Plan a weekend in Lisbon on foot.\nAssistant: Here is a two-day walking itinerary for Lisbon.", 2, false), ct);
        Assert.Contains("Lisbon", shared.Content, StringComparison.OrdinalIgnoreCase);
        Assert.True((await OnboardingPersonalizer.GenerateAsync(features, "Alex", WorkspaceSnapshot.Empty, ct)).IsPersonalized);

        var memory = new MemoryAgentService(store, features);
        const string preference = "Please remember that my favorite tea has always been jasmine green tea.";
        await memory.ProcessCheckpointAsync(new()
        {
            ChatId = Guid.NewGuid(), InteractionSignature = Word(), UserName = "Alex",
            UserMessage = preference, AssistantMessage = "Got it!",
            RecentConversation = [new() { Role = "user", Content = preference }, new() { Role = "assistant", Content = "Got it!" }]
        }, ct);
        Assert.Contains(data.Memories, item => item.Content.Contains("jasmine", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(data.Chats);

        data.Settings.EnableMemoryAutoSave = false;
        var chat = new Chat { Title = "Moving abroad", MessageCount = 2 };
        chat.Messages.Add(new() { Role = "user", Content = "I have decided to move to Lisbon next month. My top priority now is finding a flat there." });
        chat.Messages.Add(new() { Role = "assistant", Content = "Let's plan the move." });
        data.Chats.Add(chat);
        await using var curator = new ContextCuratorService(store, features, null);
        Assert.True(await curator.RunNowAsync(ct));
        Assert.Contains("Lisbon", Assert.Single(data.Briefs).Content, StringComparison.OrdinalIgnoreCase);
        if (offeredTools is not null)
            Assert.DoesNotContain(offeredTools(), name => name.EndsWith("manage_memories", StringComparison.Ordinal));
    });

    [SkippableTheory, Trait("Category", "Integration")]
    [InlineData("antigravity")]
    [InlineData("claude")]
    public Task MyLumiComesAlongToARealCliAndStaysItself(string agent) => WithRealCliAsync(agent, async (runtimes, model, _) =>
    {
        var (parrot, cat) = (Word(), Word());
        // Where it talked before is gone, as after a move from another agent.
        var companion = new Chat
        {
            Title = "Pixel", IsCompanion = true, LastModelUsed = Assert.Single(runtimes.Available).Selection(model), LastReasoningEffortUsed = "low",
            Messages = [new() { Role = "user", Content = $"my parrot is called {parrot}" }, new() { Role = "assistant", Content = "Great name for a parrot 🦜" }]
        };
        var data = new AppData
        {
            Settings = new() { AutoSaveChats = false, NotificationsEnabled = false, UserName = "Ada", MyLumi = new() { Enabled = true, ChatId = companion.Id } },
            Memories = [new() { Key = "Cat", Content = $"The user's cat is called {cat}.", Source = MemorySources.Curator }],
            Chats = [companion, new() { Title = "Weekend in Porto", Messages = [new() { Role = "user", Content = "Plan two days" }, new() { Role = "assistant", Content = "Here's a plan." }] }]
        };
        using var surfaces = new ChatSurfaceRegistry();
        using var store = WithoutCopilot(data, surfaces, runtimes);
        var vm = await store.AcquireChatAsync(companion);

        var texted = await SendLiveAsync(vm, "wait, what are my parrot and my cat called again?");
        Assert.Contains(parrot, texted);
        Assert.Contains(cat, texted);
        Assert.True(texted.Length < 300, texted);
        Assert.True(CompanionText.IsSilence(await SendLiveAsync(vm, "cool, thanks! just give this a ❤️, no need to answer")), companion.Messages.Last().Content);
        Assert.Equal("❤️", companion.Messages.Last(message => message.Role == "user").Reaction);
        await SendLiveAsync(vm, "text me that you're on it first, and then work out 6*7 with a command and tell me what it is");
        Assert.Contains(companion.Messages, message => message is { ToolName: CompanionText.SendMessageTool, ToolStatus: "Completed" });
        // It can text the answer as well, and then has nothing left to say.
        Assert.Contains(companion.Messages.AsEnumerable().Reverse().TakeWhile(message => message.Role != "user").Select(CompanionText.ShownText), text => text?.Contains("42") == true);
    });

    private static string Word() => $"HARBOR{Random.Shared.Next(10000, 99999)}";

    /// <summary>A real CLI, in a test that has to be opted into. Lumi's own runtime holds the connectors, whichever agent the chat runs on.</summary>
    /// <param name="exercise">Also gets the tools the CLI puts in front of a model, where Lumi answers it.</param>
    private static async Task WithRealCliAsync(string agent, Func<AgentRuntimeRegistry, string, Func<IReadOnlyList<string>>?, Task> exercise)
    {
        Func<IReadOnlyList<string>>? offered = null;
        string? Setting(string name) => Environment.GetEnvironmentVariable($"LUMI_{agent.ToUpperInvariant()}_{name}") is { Length: > 0 } value ? value : null;
        var (cli, model) = (Setting("CLI")!, Setting("TEST_MODEL"));
        Skip.If(model is null || cli is null, $"Opt in with LUMI_{agent.ToUpperInvariant()}_TEST_MODEL and LUMI_{agent.ToUpperInvariant()}_CLI.");
#if DEBUG
        // Without a subscription or its quota, a Copilot model can answer the CLI. Lumi's side doesn't know the difference.
        using Qa.CopilotModelEndpoint? endpoint = Setting("COPILOT_MODEL") is not { } copilotModel ? null
            : agent == "claude" ? new Qa.CopilotClaudeEndpoint(TestCopilot.Shared, copilotModel) : new Qa.CopilotGeminiEndpoint(TestCopilot.Shared, copilotModel);
        if (endpoint is not null)
            offered = () => endpoint.Offered;
#else
        Skip.If(Setting("COPILOT_MODEL") is not null, "Only Debug builds can answer a CLI with a Copilot model.");
#endif
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() => exercise(new AgentRuntimeRegistry(null, agent == "claude"
            ? new AgentRuntime(agent, "Claude", ClaudeCode.Create(cli, TestCopilot.Shared)) : new AgentRuntime(agent, "Gemini", AntigravityCli.Create(cli, TestCopilot.Shared))), model, offered), CancellationToken.None);
    }

    private static async Task<string> SendLiveAsync(ChatViewModel vm, string prompt)
    {
        vm.PromptText = prompt;
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitLiveAsync(() => !vm.IsBusy && !vm.OwnsLiveChat(vm.CurrentChat!.Id));
        var last = vm.CurrentChat!.Messages.Last();
        Assert.True(last.Role == "assistant", $"{last.Role}: {last.Content}");
        return last.Content;
    }

    private static async Task WaitLiveAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        while (!ready())
        {
            await Task.Delay(50, timeout.Token);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static IEnumerable<string> LumiTools(ChatViewModel vm, Chat chat) =>
        ((List<AIFunction>)typeof(ChatViewModel).GetMethod("BuildCustomTools",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(vm, [chat.Id, TestProfile.Root, null, null])!).Select(tool => tool.Name).Append("skill");

    [Fact]
    public void RuntimeSelectionKeepsAccountTokensAndBindsOnlyAtFirstSend()
    {
        var first = new AgentRuntime("one", "First", new AcpAgentService("not-started"));
        var second = new AgentRuntime("two", "Second", new AcpAgentService("not-started"));
        var registry = new AgentRuntimeRegistry(TestCopilot.Shared, first, second);
        var selection = second.Selection("project:model");
        var chat = new Chat { LastModelUsed = selection };

        Assert.Same(TestCopilot.Shared, registry.ForModel(CopilotAccountSelection.For("profile", "shared")).Service);
        Assert.Same(TestCopilot.Shared, registry.ForModel("byok:shared").Service);
        Assert.Same(second, registry.ForModel(selection));
        Assert.Equal("project:model", AgentRuntimeRegistry.ModelId(selection));
        Assert.True(AgentRuntimeRegistry.CanSelect(chat, first.Selection()));
        chat.AgentRuntimeId = second.Id;
        Assert.Same(second, registry.ForChat(chat));
        Assert.True(AgentRuntimeRegistry.CanSelect(chat, second.Selection("other")));
        Assert.False(AgentRuntimeRegistry.CanSelect(chat, first.Selection()));
        Assert.False(AgentRuntimeRegistry.CanSelect(chat, "shared"));
        Assert.False(AgentRuntimeRegistry.CanSelect(new Chat { CopilotSessionId = "old" }, selection));
    }

    [Fact]
    public Task MissingRuntimeKeepsItsChatAndDraftInsteadOfSendingThroughAnotherAccount() => OnUiAsync(async () =>
    {
        var saved = new Chat { AgentRuntimeId = "missing", AgentSessionId = "old", LastModelUsed = "agent:missing:shared" };
        var data = new AppData { Chats = [saved], Settings = new() { AutoSaveChats = false } };
        using var vm = CreateSurface(data, new AgentRuntime("other", "Other", new AcpAgentService("not-started")));
        await vm.LoadChatAsync(saved);
        vm.ApplyAvailableModels(["shared"], "shared");
        vm.SelectedModel = "agent:other";
        vm.PromptText = "unsent";
        await vm.SendMessageCommand.ExecuteAsync(null);

        Assert.Equal("agent:missing:shared", vm.SelectedModel);
        Assert.Equal(vm.SelectedModel, Assert.Single(vm.ModelOptions).Id);
        Assert.Equal(Loc.Get("AgentRuntime_NotConnected", "missing"), vm.AgentNotice);
        Assert.Equal("unsent", vm.PromptText);
        Assert.Equal("old", saved.AgentSessionId);
        Assert.Null(saved.CopilotSessionId);
        Assert.DoesNotContain(saved.Messages, message => message.Role == "user");
    });

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public Task RejectedEditKeepsTheOriginalMessageAndTheUnsentDraft(bool composer, bool ownAccountsOnly) => OnUiAsync(async () =>
    {
        var original = new ChatMessage { Role = "user", Content = "original", Model = ownAccountsOnly ? "gpt-6-luna" : "agent:missing:shared" };
        var chat = new Chat { AgentRuntimeId = ownAccountsOnly ? null : "missing", LastModelUsed = original.Model, RuntimeSessionId = "saved" };
        chat.Messages.AddRange([original, new() { Role = "assistant", Content = "answer" }]);
        using var vm = CreateSurface(new AppData { Chats = [chat], Settings = new() { AutoSaveChats = false, UseBYOKOnly = ownAccountsOnly } });
        await vm.LoadChatAsync(chat);
        var bubble = Assert.Single(vm.TranscriptTurns.SelectMany(turn => turn.Items).OfType<UserMessageItem>());
        if (composer)
        {
            bubble.BeginEditCommand.Execute(null);
            Assert.True(vm.IsEditingMessage);
            vm.PromptText = "correction";
            await vm.SendMessageCommand.ExecuteAsync(null);
        }
        else
            bubble.ConfirmEditCommand.Execute("correction");

        // The reason shows over the composer for an agent, and in the transcript for an account.
        Assert.Equal(ownAccountsOnly ? ["original", "answer", Loc.Byok_Error_ByokOnly] : ["original", "answer"], chat.Messages.Select(message => message.Content));
        Assert.Equal(ownAccountsOnly ? null : Loc.Get("AgentRuntime_NotConnected", "missing"), vm.AgentNotice);
        Assert.Equal("original", bubble.Content);
        Assert.Equal("saved", chat.RuntimeSessionId);
        Assert.True(vm.IsEditingMessage);
        Assert.Equal("correction", vm.PromptText);
    });

    [Fact]
    public void ConnectionErrorsAreInterpretedByTheOwningRuntime()
    {
        IAgentService sdk = TestCopilot.Shared;
        IAgentService acp = new AcpAgentService("not-started");
        var disconnect = new IOException("inner", new IOException("Broken pipe"));
        Assert.Equal(SendRecovery.Reconnect, sdk.GetSendRecovery(disconnect));
        Assert.Equal(SendRecovery.None, acp.GetSendRecovery(disconnect));
        var missing = new InvalidOperationException("Session not found");
        Assert.Equal(SendRecovery.Resume, sdk.GetSendRecovery(missing));
        Assert.Equal(SendRecovery.None, acp.GetSendRecovery(missing));

        var failure = acp.ClassifySendFailure(null, null, missing.Message, hasTerminalOverride: false);
        Assert.False(failure.RequiresSessionRebuild);
        Assert.True(acp.ClassifyPersistedSendFailure(failure.Disposition, missing.Message).RetryOriginalMessage);
        Assert.False(sdk.ClassifyPersistedSendFailure(failure.Disposition, missing.Message).RetryOriginalMessage);
    }

    [SkippableFact]
    public Task ANewChatIsOfferedWhatItsSessionHas() => OnUiAsync(async () =>
    {
        var starts = 0;
        var data = new AppData { Settings = new() { PreferredModel = "native", ReasoningEffort = "max", AutoSaveChats = false, NotificationsEnabled = false } };
        using var vm = CreateSurface(data, Local(AcpPeer.Service(strict: () => starts++)));
        (string, string)[] Offered() => [.. vm.ModelOptions.Where(option => option.ProviderName == "Local").Select(option => (option.Id, option.DisplayName))];
        Assert.Equal(0, starts);
        await vm.RefreshModelCatalogCommand.ExecuteAsync(null);
        await vm.RefreshModelCatalogCommand.ExecuteAsync(null);
        var offered = Offered();
        Assert.Equal([("agent:local:flash", "Flash"), ("agent:local:pro", "Pro")], offered);

        vm.SelectedModel = "agent:local:flash";
        Assert.Equal([Loc.Quality_Low, Loc.Quality_High, Loc.Quality_XHigh], vm.QualityLevels!);
        Assert.Equal(Loc.Quality_Low, vm.SelectedQuality);
        vm.SelectedModel = "agent:local:pro";
        Assert.Equal([Loc.Quality_Medium, Loc.Quality_XHigh], vm.QualityLevels!);
        Assert.Equal(Loc.Quality_Medium, vm.SelectedQuality);
        vm.ApplyAvailableModels(["native"], "native", resetSelection: true);
        Assert.Equal(("agent:local:pro", null), (vm.SelectedModel, vm.AgentNotice));
        Assert.Empty(data.Chats);
        Assert.Equal(1, starts);

        Assert.Equal("pro:medium", await SendAsync(vm, "js{say(state.model+':'+state.effort)}js"));
        Assert.Equal(offered, Offered());
        Assert.Equal(("native", "max"), (data.Settings.PreferredModel, data.Settings.ReasoningEffort));
    });

    [Fact]
    public Task AStarterKeepsItsAgentsModelUntilTheAgentDropsIt() => OnUiAsync(async () =>
    {
        var data = new AppData
        {
            Settings = new() { PreferredModel = "native" },
            PinnedSetups = [new() { Name = "Pro", ModelId = "agent:local:pro", Effort = "xhigh" }, new() { Name = "Old", ModelId = "agent:local:old" },
                new() { Name = "Any", ModelId = "agent:local" }]
        };
        using var vm = CreateSurface(data, Local(new AcpAgentService("must-not-start") { Catalog = ProCatalog() }));
        vm.UpdateModelCapabilities([new ModelInfo { Id = "native" }]);
        vm.ApplyAvailableModels(["native"], "native");
        vm.Launchpad.Activate();
        string? ModelOf(string name) => vm.Launchpad.Setups.Single(setup => setup.Title == name).Spec.ModelId;
        Assert.Equal(("agent:local:pro", "agent:local:old"), (ModelOf("Pro"), ModelOf("Old")));
        await vm.RefreshModelCatalogCommand.ExecuteAsync(null);
        await WaitFor(() => ModelOf("Old") is null);
        // Kept before the agent listed its models, it stays on whichever the agent starts with.
        Assert.Equal("agent:local", ModelOf("Any"));

        vm.Launchpad.Setups.Single(setup => setup.Title == "Pro").SelectCommand.Execute(null);
        await WaitFor(() => vm.SelectedModel == "agent:local:pro");
        Assert.Equal(Loc.Quality_XHigh, vm.SelectedQuality);
        vm.Launchpad.Deactivate();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AStartersCardOffersAnAgentsModelsThatNobodyLookedAt(bool kept) => OnUiAsync(async () =>
    {
        var project = new Project { Name = "Harbor" };
        var data = new AppData { Projects = [project], PinnedSetups = [new() { Name = "Mine", ProjectId = project.Id }] };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = CreateSurface(data, Local(new AcpAgentService("must-not-start") { Catalog = ProCatalog(ready.Task) }));
        vm.Launchpad.Activate();
        if (kept)
            vm.Launchpad.Setups.Single(setup => setup.Title == "Mine").EditCommand.Execute(null);
        else
            vm.Launchpad.OpenNewStarterCommand.Execute(null);
        // The card is long open by the time an agent answers.
        await Task.Delay(300);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(vm.Launchpad.Editor.Models, model => model.ModelId == "agent:local");
        ready.SetResult();
        await WaitFor(() => vm.Launchpad.Editor.Models.Any(model => model.ModelId == "agent:local:pro"));
        vm.Launchpad.Deactivate();
    });

    [Fact]
    public Task APickMadeBeforeTheListIsReadGetsItsEffortsWithoutChangingCopilot() => OnUiAsync(async () =>
    {
        var data = new AppData { Settings = new() { PreferredModel = "copilot-model", ReasoningEffort = "max" } };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = CreateSurface(data, Local(new AcpAgentService("must-not-start") { Catalog = ProCatalog(ready.Task) }));
        vm.UpdateModelCapabilities([new ModelInfo { Id = "copilot-model", SupportedReasoningEfforts = ["max"] }]);
        vm.SelectedModel = "agent:local:pro";
        Assert.Null(vm.GetPersistedReasoningEffortPreference());
        ready.SetResult();
        await WaitFor(() => vm.SelectedQuality == Loc.Quality_Medium);
        vm.SelectedQuality = Loc.Quality_XHigh;
        vm.UpdateModelCapabilities([new ModelInfo { Id = "copilot-model", SupportedReasoningEfforts = ["max"] }]);
        Assert.Equal("xhigh", vm.GetPersistedReasoningEffortPreference());
        Assert.Equal("max", data.Settings.ReasoningEffort);
        Assert.Empty(data.Chats);
        vm.SelectedModel = "copilot-model";
        Assert.Equal(Loc.Quality_Max, vm.SelectedQuality);
    });

    [Fact]
    public Task AnInheritedDraftKeepsItsModelLabelWhereTheAgentCannotRun() => OnUiAsync(async () =>
    {
        var provider = new AgentRuntime("local", "Local", new AcpAgentService("must-not-start"));
        var draft = new Chat { ParentChatId = Guid.NewGuid(), LastModelUsed = provider.Selection("test-model") };
        var project = new Project { WorkingDirectory = TestProfile.Root };
        project.Sandbox.Enabled = true;
        draft.ProjectId = project.Id;
        var data = new AppData { Settings = new() { AutoSaveChats = false }, Projects = [project], Chats = [draft] };
        using var vm = CreateSurface(data, provider);
        await vm.LoadChatAsync(draft);
        await vm.RefreshModelCatalogCommand.ExecuteAsync(null);
        Assert.Equal("Test Model", Assert.Single(vm.ModelOptions, row => row.Id == vm.SelectedModel).DisplayName);
        Assert.Equal(Loc.Get("AgentRuntime_Sandbox", provider.Name), vm.AgentNotice);
        vm.PromptText = "stay here";
        await vm.SendMessageCommand.ExecuteAsync(null);
        Assert.Equal("stay here", vm.PromptText);
        Assert.Null(draft.AgentRuntimeId);
        Assert.Equal(provider.Selection("test-model"), draft.LastModelUsed);
    });

    [Fact]
    public Task TheModelAnAgentPicksItselfSaysWhoseItIs() => OnUiAsync(async () =>
    {
        List<ModelInfo> models = [new() { Id = "default", Name = "Default (recommended)" }, new() { Id = "pro", Name = "Pro" }];
        using var vm = CreateSurface(new AppData(), Local(new AcpAgentService("must-not-start")
        {
            Catalog = new(_ => Task.FromResult(new ModelCatalogSnapshot(models, ModelCatalogCache.Empty)))
        }));
        await vm.RefreshModelCatalogCommand.ExecuteAsync(null);
        Assert.Equal(["Local · Default (recommended)", "Pro"], vm.ModelOptions.Where(option => option.ProviderName == "Local").Select(option => option.DisplayName));
    });

    [Fact]
    public Task AnAgentPickedWithoutAModelKeepsItsNameWhenTheListComes() => OnUiAsync(async () =>
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = CreateSurface(new AppData(), Local(new AcpAgentService("must-not-start") { Catalog = ProCatalog(ready.Task) }));
        var refresh = vm.RefreshModelCatalogCommand.ExecuteAsync(null);
        vm.SelectedModel = Assert.Single(vm.ModelOptions, option => option.ProviderName == "Local").Id;
        ready.SetResult();
        await refresh;
        Assert.Contains(vm.ModelOptions, option => option.DisplayName == "Pro");
        Assert.Equal("Local", Assert.Single(vm.ModelOptions, option => option.Id == vm.SelectedModel).DisplayName);
    });

    [Fact]
    public Task AnEmptyChatKeepsItsOwnEffortWhenTheListComes() => OnUiAsync(async () =>
    {
        var chat = new Chat { LastModelUsed = "agent:local:pro", LastReasoningEffortUsed = "xhigh" };
        var data = new AppData { Chats = [chat], Settings = new() { AutoSaveChats = false } };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = CreateSurface(data, Local(new AcpAgentService("must-not-start") { Catalog = ProCatalog(ready.Task) }));
        await vm.LoadChatAsync(chat);
        Assert.Null(vm.QualityLevels);
        ready.SetResult();
        await WaitFor(() => vm.QualityLevels is not null);
        Assert.Equal(Loc.Quality_XHigh, vm.SelectedQuality);
        vm.SelectedQuality = Loc.Quality_Medium;
        Assert.Equal("medium", chat.LastReasoningEffortUsed);
        Assert.Null(chat.AgentRuntimeId);
    });

    [Fact]
    public Task ColdChatOffersReplacementModelsOnlyFromItsOwnerWithoutOpeningASession() => OnUiAsync(async () =>
    {
        var service = new AcpAgentService("must-not-start")
        {
            Catalog = new ModelCatalogCache(_ => Task.FromResult(new ModelCatalogSnapshot(
                [new ModelInfo { Id = "current", Name = "Current" }], ModelCatalogCache.Empty)))
        };
        var provider = new AgentRuntime("local", "Local", service);
        var chat = new Chat
        {
            AgentRuntimeId = provider.Id, AgentSessionId = "saved", LastModelUsed = provider.Selection("retired"),
            Messages = [new() { Role = "user", Content = "Earlier" }]
        };
        var data = new AppData { Settings = new() { AutoSaveChats = false, PreferredModel = "native" }, Chats = [chat] };
        using var vm = CreateSurface(data, provider);
        await vm.LoadChatAsync(chat);
        await vm.RefreshModelCatalogCommand.ExecuteAsync(null);
        Assert.Equal(provider.Selection("retired"), vm.SelectedModel);
        Assert.All(vm.ModelOptions, option => Assert.Equal("Local", option.ProviderName));
        vm.SelectedModel = Assert.Single(vm.ModelOptions, option => option.DisplayName == "Current").Id;
        Assert.Equal(provider.Selection("current"), chat.LastModelUsed);
        Assert.Equal("native", data.Settings.PreferredModel);
        Assert.False(service.IsConnected);
    });

    [Fact]
    public Task NativeCatalogRefreshPreservesTheNativePreferenceAndTheSelectedAgentDraft() => OnUiAsync(() =>
    {
        var data = new AppData { Settings = new() { PreferredModel = "custom", AutoSaveChats = false } };
        using var main = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
        main.ChatVM.SelectedModel = "agent:local:flash";
        var snapshot = new ModelCatalogSnapshot(
            [new ModelInfo { Id = "gpt-6-luna" }, new ModelInfo { Id = "custom" }], ModelCatalogCache.Empty);
        typeof(MainViewModel).GetMethod("ApplyModelCatalog",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(main, [snapshot, true]);
        Assert.Equal("custom", data.Settings.PreferredModel);
        Assert.Equal("agent:local:flash", main.ChatVM.SelectedModel);
        main.SettingsVM.PreferredModel = "gpt-6-luna";
        Assert.Equal("agent:local:flash", main.ChatVM.SelectedModel);
        return Task.CompletedTask;
    });
}
