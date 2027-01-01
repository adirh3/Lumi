using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lumi.Localization;
using Lumi.Services;
using Lumi.Services.Acp;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lumi.Tests;

/// <summary>An ACP agent behind the session contract Copilot has.</summary>
public sealed class AcpSessionTests
{
    private sealed class Skills : ISkillProvider
    {
        public Task<IReadOnlyList<SkillProviderDescriptor>> ListSkillsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SkillProviderDescriptor>>([new() { Name = "word-creator", Description = "Makes documents" }]);
        public Task<string?> ReadSkillAsync(string name, CancellationToken ct) => Task.FromResult<string?>(name == "word-creator" ? "WORD_STEPS" : null);
    }

    internal sealed class Conversation(IAgentSession session) : IAsyncDisposable
    {
        private readonly List<SessionEvent> _events = [];
        public IAgentSession Session => session;

        public static Task<Conversation> OpenAsync(AcpAgentService service, PermissionMode mode) =>
            OpenAsync(service, options => options.Permissions.Mode = mode);

        public static async Task<Conversation> OpenAsync(AcpAgentService service, Action<CreateSessionOptions>? configure = null)
        {
            var options = Options<CreateSessionOptions>();
            configure?.Invoke(options);
            var conversation = new Conversation(await ((IAgentService)service).CreateSessionAsync(options));
            conversation.Session.On<SessionEvent>(evt =>
            {
                lock (conversation._events)
                    conversation._events.Add(evt);
            });
            return conversation;
        }

        public T[] Events<T>() where T : SessionEvent
        {
            lock (_events)
                return [.. _events.OfType<T>()];
        }

        public async Task<T> NextAsync<T>(int count = 1) where T : SessionEvent
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (Events<T>().Length < count)
                await Task.Delay(10, timeout.Token);
            return Events<T>()[count - 1];
        }

        /// <summary>Has the agent run a script and returns its last words.</summary>
        public Task<string> RunAsync(string script) => RunAsync<SessionIdleEvent>(script);

        public async Task<string> RunAsync<T>(string script) where T : SessionEvent
        {
            var turns = Events<T>().Length;
            await session.SendAsync(new() { Prompt = $"js{{{script}}}js" });
            await NextAsync<T>(turns + 1);
            return Events<AssistantMessageEvent>().LastOrDefault()?.Data.Content ?? "";
        }

        /// <summary>Gives the session other approvals, as the chat does when the user picks them.</summary>
        public async Task<PermissionMode> ApplyAsync(PermissionMode mode, params PermissionRule[] never)
        {
            var applied = await session.SetPermissionModeAsync(mode, default);
            Assert.True(applied.Success);
            await session.ConfigurePermissionsAsync(mode == PermissionMode.AllowAll, true, new() { Approved = [], Denied = never }, default);
            return applied.Mode;
        }

        public Task<bool> DecideAsync(PermissionRequestedEvent request, PermissionDecision decision) => session.DecidePermissionAsync(
            request.Data.RequestId, decision, new() { Source = PermissionDecisionSource.HumanResponse }, CancellationToken.None);

        public ValueTask DisposeAsync() => session.DisposeAsync();
    }

    private static T Options<T>() where T : SessionOptionsBase, new() => new()
    {
        WorkingDirectory = TestProfile.Root, SystemMessage = new() { Content = "LUMI_PROMPT" },
        Permissions = new() { OnRequest = static (_, _) => Task.FromResult(PermissionDecision.ApproveOnce()) }
    };

    internal static AIFunction Tool(Delegate method, string name) => AIFunctionFactory.Create(method, name, "A test tool.");

    internal static Func<PermissionRequest, PermissionInvocation, Task<PermissionDecision>> AskAPerson { get; } =
        static (_, _) => Task.FromResult(PermissionDecision.NoResult());

    [SkippableFact]
    public async Task TheWholeConfigurationReachesTheAgent()
    {
        var root = Directory.CreateDirectory(Path.Combine(TestProfile.Root, "acp-" + Guid.NewGuid().ToString("N"))).FullName;
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        Directory.CreateDirectory(Path.Combine(root, ".github", "skills", "release-notes"));
        await File.WriteAllTextAsync(Path.Combine(root, ".github", "copilot-instructions.md"), "REPOSITORY_RULES");
        await File.WriteAllTextAsync(Path.Combine(root, "CLAUDE.md"), "CLAUDE_RULES");
        Directory.CreateDirectory(Path.Combine(root, ".github", "instructions", "csharp"));
        await File.WriteAllTextAsync(Path.Combine(root, ".github", "instructions", "all.instructions.md"), "---\napplyTo: \"**\"\n---\nEVERYWHERE_RULES");
        await File.WriteAllTextAsync(Path.Combine(root, ".github", "instructions", "csharp", "style.instructions.md"), "---\napplyTo: \"**/*.cs\"\n---\nCSHARP_RULES");
        await File.WriteAllTextAsync(Path.Combine(root, ".github", "skills", "release-notes", "SKILL.md"),
            "---\nname: Release Notes\ndescription: Writes the notes\n---\nNOTES_STEPS");
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(), options =>
        {
            options.WorkingDirectory = root;
            options.Model = "pro";
            options.Inference = new() { ReasoningEffort = "xhigh" };
            options.Tools = new() { Definitions = [Tool(() => "pong", "ping")] };
            options.Agents = new() { Selected = "reviewer", Definitions = [new() { Name = "reviewer", DisplayName = "Reviewer", Prompt = "REVIEW_PERSONA", Skills = ["word-creator"] }] };
            options.Skills = new() { Enabled = true, Provider = new Skills() };
        });

        var seen = JsonNode.Parse(await chat.RunAsync("say(JSON.stringify({setup, state, tools: await tools()}))"))!;
        var instructions = (string)seen["setup"]!["_meta"]!["instructions"]!;
        foreach (var part in new[] { "LUMI_PROMPT", "REVIEW_PERSONA", "WORD_STEPS", "REPOSITORY_RULES", "CLAUDE_RULES", "EVERYWHERE_RULES",
                     ".github/instructions/csharp/style.instructions.md: for **/*.cs", "word-creator: Makes documents", "Release Notes: Writes the notes" })
            Assert.Contains(part, instructions);
        Assert.DoesNotContain("CSHARP_RULES", instructions);
        Assert.Equal(["ping", "skill", "task"], seen["tools"]!.AsArray().Select(name => (string)name!));
        Assert.Equal("""{"model":"pro","effort":"xhigh","mode":"ask"}""", seen["state"]!.ToJsonString());

        Assert.Equal("WORD_STEPS", await chat.RunAsync("say(await call('skill', {skill: 'word-creator'}))"));
        Assert.Contains("NOTES_STEPS", await chat.RunAsync("say(await call('skill', {skill: 'release-notes'}))"));
        Assert.Equal(["word-creator", "Release Notes"], chat.Events<SkillInvokedEvent>().Select(skill => skill.Data.Name));
        Assert.Equal(["word-creator", "Release Notes"], (await chat.Session.ListCommandsAsync(default)).Commands.Select(command => command.Name));
        var picked = Assert.IsType<SlashCommandInvocationResultAgentPrompt>(await chat.Session.InvokeCommandAsync("Release Notes", "", default));
        Assert.Contains("NOTES_STEPS", picked.Prompt);
    }

    [SkippableTheory]
    [InlineData(1_000, false)]
    [InlineData(20, true)]
    public async Task AnAgentsFileTheAgentWouldCutShortIsGivenWhole(long agentReads, bool given)
    {
        var root = Directory.CreateDirectory(Path.Combine(TestProfile.Root, "acp-" + Guid.NewGuid().ToString("N"))).FullName;
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        await File.WriteAllTextAsync(Path.Combine(root, "AGENTS.md"), "Some rules, and at their end LAST_RULE");
        await File.WriteAllTextAsync(Path.Combine(root, "CLAUDE.md"), "CLAUDE_COPY");
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(agentsFileLimit: agentReads), options => options.WorkingDirectory = root);
        var instructions = await chat.RunAsync("say(setup._meta.instructions)");
        Assert.Equal(given, instructions.Contains("LAST_RULE"));
        Assert.DoesNotContain("CLAUDE_COPY", instructions);
    }

    [SkippableFact]
    public async Task AnAgentWithoutInstructionsIsNotDroppedInSilence()
    {
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Conversation.OpenAsync(AcpPeer.Service(),
            options => options.Agents = new() { Selected = "ghost", Definitions = [new() { Name = "reviewer", Prompt = "REVIEW_PERSONA" }] }));
        Assert.Equal(Loc.Get("AgentRuntime_Persona", "Local", "ghost"), refused.Message);
    }

    [SkippableFact]
    public async Task AnUpdateLumiCannotReadDoesNotEndTheConversation()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        Assert.Equal("Fine.", await chat.RunAsync("""
            update('odd'); update({sessionUpdate:'tool_call',toolCallId:7,status:'in_progress'});
            update({sessionUpdate:'usage_update',used:7,size:100,cost:{amount:'unknown',currency:'USD'}}); say('Fine.')
            """));
        Assert.Equal(7, Assert.Single(chat.Events<SessionUsageInfoEvent>()).Data.CurrentTokens);
        Assert.Null(chat.Session.SessionCost);
        Assert.True(chat.Session.IsConnected);
    }

    [SkippableFact]
    public async Task ASendReturnsAtOnceAndTheTurnIsToldInCopilotsEvents()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(), options =>
            options.Tools = new() { Definitions = [Tool(([Description("Name")] string name) => "hello " + name, "greet")] });
        var release = chat.Session.SendAsync(new()
        {
            Prompt = """
                js{say('Checking.'); say(' ');
                update({sessionUpdate:'tool_call',toolCallId:'r',kind:'read',status:'in_progress',title:'File a.txt',locations:[{path:'/work/a.txt'}],rawInput:{Path:'/work/a.txt'}});
                update({sessionUpdate:'tool_call_update',toolCallId:'r',status:'completed',content:[{type:'content',content:{type:'text',text:'contents'}}]});
                say('Now greeting.'); const said = await call('greet',{name:'Ada'}); await sleep(200); say('It said '+said);}js
                """
        });
        var id = await release.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(chat.Events<SessionIdleEvent>());
        await chat.NextAsync<SessionIdleEvent>();

        Assert.Equal(id, Assert.Single(chat.Events<UserMessageEvent>()).Id.ToString());
        Assert.Equal(["Checking. ", "Now greeting.", "It said hello Ada"], chat.Events<AssistantMessageEvent>().Select(message => message.Data.Content));
        Assert.Equal(["commentary", "commentary", "final_answer"], chat.Events<AssistantMessageEvent>().Select(message => message.Data.Phase));
        var tools = chat.Events<ToolExecutionStartEvent>();
        Assert.Equal(["view", "greet"], tools.Select(tool => tool.Data.ToolName));
        Assert.Equal("/work/a.txt", tools[0].Data.Arguments!.Value.GetProperty("path").GetString());
        Assert.Equal("Ada", tools[1].Data.Arguments!.Value.GetProperty("name").GetString());
        Assert.Equal(tools.Select(tool => tool.Data.ToolCallId), chat.Events<ToolExecutionCompleteEvent>().Select(tool => tool.Data.ToolCallId));
        Assert.Equal(["contents", "hello Ada"], chat.Events<ToolExecutionCompleteEvent>().Select(tool => tool.Data.Result!.Content));
        Assert.Equal(12, Assert.Single(chat.Events<AssistantUsageEvent>()).Data.InputTokens);
        Assert.Equal(["user.message", "assistant.turn_start"], chat.Events<SessionEvent>().Take(2).Select(evt => evt.Type));
        Assert.Equal(["assistant.turn_end", "assistant.idle", "session.idle"], chat.Events<SessionEvent>().TakeLast(3).Select(evt => evt.Type));
    }

    [SkippableFact]
    public async Task ACallIsToldOnceItsArgumentsAreComplete()
    {
        // As OpenCode announces a command and a new file, for which it sends no diff.
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        await chat.RunAsync("""
            const tell = (sessionUpdate, status, fields) => update({sessionUpdate,status,...fields}), sh = {toolCallId:'a',kind:'execute'}, file = {toolCallId:'b',kind:'edit',title:'write'};
            tell('tool_call','pending',{...sh,title:'shell',rawInput:{cwd:'/work'}});
            tell('tool_call_update','in_progress',{...sh,title:'echo hi',rawInput:{command:'echo hi',workdir:'/work'}});
            tell('tool_call_update','completed',sh);
            tell('tool_call','pending',{...file,locations:[],rawInput:{}});
            tell('tool_call_update','in_progress',{...file,rawInput:{filePath:'/work/a.txt',content:'x'}});
            tell('tool_call_update','completed',file);
            tell('tool_call','pending',{...file,toolCallId:'c',rawInput:{file_path:'/work/a.txt',old_string:'x',new_string:'y'}});
            tell('tool_call_update','completed',{...file,toolCallId:'c'});
            """);
        Assert.Equal(
            [(AcpToolCall.Shell, """{"command":"echo hi"}"""), ("create", """{"path":"/work/a.txt","file_text":"x"}"""), ("edit", """{"path":"/work/a.txt","old_str":"x","new_str":"y"}""")],
            chat.Events<ToolExecutionStartEvent>().Select(tool => (tool.Data.ToolName, tool.Data.Arguments!.Value.GetRawText())));
    }

    [SkippableTheory]
    // An agent finishes what it is saying, or about to say, before it takes the message in.
    [InlineData("say('Working'); const steer = await next(); conclude(' on it.'); say('Now ' + steer)", "Working on it.|user|Now blue")]
    [InlineData("const steer = await next(); conclude('Red it is.'); say('Now ' + steer)", "Red it is.|user|Now blue")]
    [InlineData("think('Which one'); const steer = await next(); think(' to take?'); conclude('Red.'); think('Oh.'); say('Now ' + steer)", "(Which one to take?)|Red.|user|(Oh.)|Now blue")]
    [InlineData("const end = work('make'); say('While that'); const steer = await next(); conclude(' builds:'); end(); say('Now ' + steer)", "tool|While that builds:|user|Now blue")]
    // It can have said all it had to say.
    [InlineData("conclude('Done.'); const steer = await next(); say('Now ' + steer)", "Done.|user|Now blue")]
    [InlineData("const end = work('make'); const steer = await next(); end(); say('Now ' + steer)", "tool|user|Now blue")]
    // Its next step can be a call instead, or nothing.
    [InlineData("say('Let me look.'); const steer = await next(); conclude(''); work('ls')(); say('Now ' + steer)", "Let me look.|user|tool|Now blue")]
    [InlineData("const steer = await next()", "user")]
    public async Task AMessageDuringTheReplySteersItAndIsToldOnceTheAgentTakesIt(string script, string story)
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        const string work = "const work = title => { const call = {toolCallId:'w',kind:'execute',title,rawInput:{command:title}}; "
            + "update({sessionUpdate:'tool_call',status:'in_progress',...call}); return () => update({sessionUpdate:'tool_call_update',status:'completed',...call}); };";
        await chat.Session.SendAsync(new() { Prompt = $"js{{{work}{script}}}js" });
        await Task.Delay(100);
        var steer = await chat.Session.SendAsync(new() { Prompt = "blue" });
        await chat.NextAsync<SessionIdleEvent>();

        Assert.Equal(steer, chat.Events<UserMessageEvent>()[1].Id.ToString());
        Assert.Equal(story.Split('|'), chat.Events<SessionEvent>().Skip(1).Select(static evt => evt switch
        {
            UserMessageEvent => "user",
            ToolExecutionStartEvent => "tool",
            AssistantReasoningEvent thought => $"({thought.Data.Content})",
            AssistantMessageEvent message => message.Data.Content.Trim(),
            _ => null
        }).OfType<string>());
        Assert.Single(chat.Events<AssistantTurnStartEvent>());
        Assert.Single(chat.Events<SessionIdleEvent>());
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMessageTheAgentNeverGotToIsNotToldAsTaken(bool stopped)
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        await chat.Session.SendAsync(new() { Prompt = $"js{{say('Half'); await next(); say(' a word'); {(stopped ? "await sleep(60000)" : "throw Error('broke')")}}}js" });
        await chat.NextAsync<AssistantMessageDeltaEvent>();
        await chat.Session.SendAsync(new() { Prompt = "blue" });
        await chat.NextAsync<AssistantMessageDeltaEvent>(2);
        if (stopped)
            await chat.Session.AbortAsync();
        await chat.NextAsync<SessionIdleEvent>();
        Assert.Single(chat.Events<UserMessageEvent>());
    }

    [SkippableFact]
    public async Task AnAnswerOnACommandThatEndedDuringTheTurnIsAMessageOfItsOwn()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        await chat.RunAsync("const end = daemon('npm test'); conclude('Started the tests.'); await sleep(50); end('1 failed'); say('One failed.')");
        Assert.Equal(["Started the tests.", "One failed."], chat.Events<AssistantMessageEvent>().Select(message => message.Data.Content));
        Assert.All(chat.Events<AssistantMessageEvent>(), message => Assert.Equal("final_answer", message.Data.Phase));

        // Ids are optional. Without them, what an agent says in a row is one message.
        Assert.Equal("Half a sentence.", await chat.RunAsync("for(const text of ['Half a',' sentence.']) update({sessionUpdate:'agent_message_chunk',content:{type:'text',text}})"));
    }

    [SkippableFact]
    public async Task AMessageWhileTheAgentSpeaksUpByItselfWaitsForItsWords()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        await chat.RunAsync("setTimeout(async () => { say('The build'); await sleep(200); conclude(' broke.'); }, 50); conclude('Started.')");
        await chat.NextAsync<AssistantMessageDeltaEvent>(2);
        await chat.Session.SendAsync(new() { Prompt = "js{await sleep(300); say('Fixing it.')}js" });
        await chat.NextAsync<SessionIdleEvent>(2);
        Assert.Equal(["user", "Started.", "The build broke.", "user", "Fixing it."], chat.Events<SessionEvent>()
            .Select(static evt => evt is UserMessageEvent ? "user" : (evt as AssistantMessageEvent)?.Data.Content).OfType<string>());
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AToolThatOutlastsTheAgentsPatienceSendsItsResultLater(bool steers)
    {
        var answer = new TaskCompletionSource<string>();
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(patience: TimeSpan.FromMilliseconds(200), steers: steers), options =>
            options.Tools = new() { Definitions = [Tool(() => answer.Task, "ask_question")] });
        await chat.Session.SendAsync(new() { Prompt = "js{say(await call('ask_question'))}js" });
        await chat.NextAsync<AssistantMessageDeltaEvent>();
        await Task.Delay(100);

        // The agent has ended its turn, but the chat still waits for the user.
        Assert.Empty(chat.Events<ToolExecutionCompleteEvent>());
        Assert.Empty(chat.Events<SessionIdleEvent>());
        answer.SetResult("Blue");
        await chat.NextAsync<SessionIdleEvent>();
        Assert.Equal("Blue", Assert.Single(chat.Events<ToolExecutionCompleteEvent>()).Data.Result!.Content);
        var words = chat.Events<AssistantMessageEvent>();
        Assert.Contains("still running", words[0].Data.Content);
        Assert.Equal("commentary", words[0].Data.Phase);
        Assert.Matches("ask_question.*Blue$", words[^1].Data.Content);
        Assert.Single(chat.Events<UserMessageEvent>());
    }

    [SkippableFact]
    public async Task AToolsLateResultWaitsForTheAgentsWords()
    {
        var answer = new TaskCompletionSource<string>();
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(patience: TimeSpan.FromMilliseconds(200)), options =>
            options.Tools = new() { Definitions = [Tool(() => answer.Task, "ask_question")] });
        await chat.Session.SendAsync(new() { Prompt = "js{await call('ask_question'); say('While you'); const result = await next(); conclude(' think.'); say(result.slice(-4))}js" });
        await chat.NextAsync<AssistantMessageDeltaEvent>();
        answer.SetResult("Blue");
        await chat.NextAsync<SessionIdleEvent>();
        Assert.Equal(["While you think.", "Blue"], chat.Events<AssistantMessageEvent>().Select(message => message.Data.Content));
    }

    [SkippableFact]
    public async Task AMessageWhileOnlyAToolStillRunsIsAnsweredInItsPlace()
    {
        var answer = new TaskCompletionSource<string>();
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(patience: TimeSpan.FromMilliseconds(200)), options =>
            options.Tools = new() { Definitions = [Tool(() => answer.Task, "ask_question")] });
        await chat.Session.SendAsync(new() { Prompt = "js{say(await call('ask_question'))}js" });
        await chat.NextAsync<AssistantUsageEvent>();
        await chat.Session.SendAsync(new() { Prompt = "js{say('Not yet.')}js" });
        await chat.NextAsync<AssistantUsageEvent>(2);
        answer.SetResult("Blue");
        await chat.NextAsync<SessionIdleEvent>();

        var story = chat.Events<SessionEvent>().Where(evt => evt is UserMessageEvent or AssistantMessageEvent).Skip(1).ToArray();
        Assert.Equal(4, story.Length);
        Assert.Contains("still running", Assert.IsType<AssistantMessageEvent>(story[0]).Data.Content);
        Assert.IsType<UserMessageEvent>(story[1]);
        Assert.Equal("Not yet.", Assert.IsType<AssistantMessageEvent>(story[2]).Data.Content);
        Assert.EndsWith("Blue", Assert.IsType<AssistantMessageEvent>(story[3]).Data.Content);
        Assert.Equal("final_answer", ((AssistantMessageEvent)story[3]).Data.Phase);
    }

    [SkippableTheory]
    [InlineData(null)]
    [InlineData("deaf")]
    public async Task StopEndsTheTurnAndEverythingWaitingInIt(string? behavior)
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(behavior), options =>
        {
            options.Permissions.OnRequest = AskAPerson;
            options.Tools = new() { Definitions = [Tool(async (CancellationToken ct) => { await Task.Delay(-1, ct); return ""; }, "wait")] };
        });
        await chat.Session.SendAsync(new() { Prompt = "js{say('Half'); await Promise.allSettled([ask({kind:'execute',title:'make',rawInput:{command:'make'}}), call('wait')]); await sleep(60000)}js" });
        await chat.NextAsync<PermissionRequestedEvent>(2);
        await chat.Session.AbortAsync().WaitAsync(TimeSpan.FromSeconds(15));

        Assert.True((await chat.NextAsync<SessionIdleEvent>()).Data.Aborted);
        Assert.Single(chat.Events<AbortEvent>());
        Assert.All(chat.Events<PermissionCompletedEvent>(), done => Assert.IsType<PermissionResultCancelled>(done.Data.Result));
        Assert.Equal(2, chat.Events<PermissionCompletedEvent>().Length);
        Assert.Empty(chat.Events<SessionErrorEvent>());
        // One that won't stop is ended, so nothing goes on behind the user's back, and the next message has a new process.
        Assert.Equal(behavior is null ? "session/new" : "session/resume", await chat.RunAsync("say(setup.method)"));
    }

    [SkippableFact]
    public async Task StopEndsAnAgentThatTakesNothingInAnyMore()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        await chat.Session.SendAsync(new() { Prompt = "js{process.stdin.pause(); say('Busy'); await sleep(60000)}js" });
        await chat.NextAsync<AssistantMessageDeltaEvent>();
        // More than the pipe holds.
        var steering = chat.Session.SendAsync(new() { Prompt = new('x', 1 << 20) });
        await Task.Delay(300);
        Assert.False(steering.IsCompleted);
        await chat.Session.AbortAsync().WaitAsync(TimeSpan.FromSeconds(15));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => steering);
        Assert.True((await chat.NextAsync<SessionIdleEvent>()).Data.Aborted);
        Assert.Equal("session/resume", await chat.RunAsync("say(setup.method)"));
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosingMidSendReleasesTheWriterEvenWhenTheAgentStopsReading(bool cancelSend)
    {
        var agent = new AcpAgentService(AcpPeer.Node, "-e", """
            process.stdin.once('data', () => {
              process.stdin.pause();
              console.log('{"method":"paused"}');
            });
            setTimeout(() => process.exit(1), 30000);
            """);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = agent.Start(TestProfile.Root, asksAboutEverything: false);
        using var child = Process.GetProcessById(process.Id);
        var connection = new AcpConnection(process, (_, _) => paused.TrySetResult(),
            static (_, _) => Task.FromResult<JsonNode?>(null), static () => { });
        using var stop = new CancellationTokenSource();
        var limit = TimeSpan.FromSeconds(5);
        try
        {
            var sending = connection.SendAsync("session/prompt", new() { ["prompt"] = new string('x', 4_000_000) }, stop.Token);
            await paused.Task.WaitAsync(limit);
            Assert.False(sending.IsCompleted);
            // Only the actual write, not the cancellable wait for it, can let this one through.
            var queued = connection.NotifyAsync("session/cancel", [], default);
            Assert.False(queued.IsCompleted);
            if (cancelSend)
            {
                await stop.CancelAsync().WaitAsync(limit);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(limit));
            }
            else
            {
                await connection.DisposeAsync().AsTask().WaitAsync(limit);
                await Assert.ThrowsAnyAsync<IOException>(() => sending.WaitAsync(limit));
            }
            await Assert.ThrowsAsync<EndOfStreamException>(() => queued.WaitAsync(limit));
            await child.WaitForExitAsync().WaitAsync(limit);
        }
        finally
        {
            if (!child.HasExited)
                child.Kill(entireProcessTree: true);
            await connection.DisposeAsync().AsTask().WaitAsync(limit);
        }
    }

    [SkippableFact]
    public async Task ClosingAnIdleAgentLetsItReportItsLastDiagnostic()
    {
        var agent = new AcpAgentService(AcpPeer.Node, "-e", "process.stdin.on('end', () => console.error('Saw EOF')).resume()");
        var connection = new AcpConnection(agent.Start(TestProfile.Root, asksAboutEverything: false),
            static (_, _) => { }, static (_, _) => Task.FromResult<JsonNode?>(null), static () => { });

        await connection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Saw EOF", connection.Complaints);
    }

    [SkippableFact]
    public async Task StopDoesNotWaitForAToolThatIgnoresIt()
    {
        var answer = new TaskCompletionSource<string>();
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(patience: TimeSpan.FromMilliseconds(100)), options =>
            options.Tools = new() { Definitions = [Tool(() => answer.Task, "manage_chats")] });
        await chat.Session.SendAsync(new() { Prompt = "js{await call('manage_chats')}js" });
        await chat.NextAsync<AssistantUsageEvent>();
        await chat.Session.AbortAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Assert.Single(chat.Events<SessionIdleEvent>()).Data.Aborted);

        // What it says afterwards is nobody's business any more.
        answer.SetResult("late");
        await Task.Delay(100);
        Assert.Empty(chat.Events<ToolExecutionCompleteEvent>());
        Assert.Equal("next", await chat.RunAsync("say('next')"));
    }

    [SkippableFact]
    public async Task ACommandLeftRunningOutlivesItsTurnAndTheAgentSpeaksUpWhenItEnds()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        Assert.Equal("Started.", await chat.RunAsync<AssistantIdleEvent>("globalThis.end = daemon('npm run dev'); say('Started.')"));
        Assert.Empty(chat.Events<SessionIdleEvent>());
        var call = Assert.Single(chat.Events<ToolExecutionStartEvent>()).Data.ToolCallId;
        Assert.True(Assert.Single(chat.Events<ToolExecutionCompleteEvent>()).Data.Success);
        Assert.Equal([call], chat.Session.KeptCommandIds);
        var task = Assert.IsType<TaskInfoShell>(Assert.Single(await chat.Session.ListTasksAsync()));
        Assert.Equal((call, "npm run dev", Microsoft.Copilot.Rpc.TaskStatus.Running), (task.Id, task.Command, task.Status));

        // The next message doesn't wait for it. When it ends, nobody asks, and the agent still has something to say.
        Assert.Equal("Hi", await chat.RunAsync<AssistantIdleEvent>("setTimeout(async () => { end('exit 1'); await sleep(20); conclude('It crashed.'); }, 100); say('Hi')"));
        await chat.NextAsync<SessionIdleEvent>();
        Assert.Empty(chat.Session.KeptCommandIds);
        Assert.Equal(["Started.", "Hi", "It crashed."], chat.Events<AssistantMessageEvent>().Select(message => message.Data.Content));
        Assert.All(chat.Events<AssistantMessageEvent>(), message => Assert.Equal("final_answer", message.Data.Phase));
        Assert.Equal((3, 2), (chat.Events<AssistantTurnStartEvent>().Length, chat.Events<UserMessageEvent>().Length));
        var output = Assert.Single(chat.Events<ToolExecutionProgressEvent>()).Data;
        Assert.Equal((call, "exit 1"), (output.ToolCallId, output.ProgressMessage));
        Assert.Single(chat.Events<ToolExecutionStartEvent>());

        // It may well start the command again, which then goes on after that turn like the first.
        await chat.RunAsync<AssistantIdleEvent>("globalThis.end = daemon('npm run dev'); setTimeout(async () => { end('exit 1'); await sleep(20); end = daemon('npm run dev'); conclude('Restarted it.'); }, 100)");
        await chat.NextAsync<AssistantIdleEvent>(5);
        Assert.Single(chat.Events<SessionIdleEvent>());
        Assert.Equal("Restarted it.", chat.Events<AssistantMessageEvent>()[^1].Data.Content);
        Assert.Single(chat.Session.KeptCommandIds);
        // Neither does an error end it. The agent's process has to live for that.
        await chat.RunAsync<SessionErrorEvent>("throw Error('over quota')");
        Assert.Equal("over quota", Assert.Single(chat.Events<SessionErrorEvent>()).Data.Message);
        Assert.Single(chat.Session.KeptCommandIds);
        Assert.Equal("still running", await chat.RunAsync("say(end('') ? 'still running' : 'over')"));
    }

    [SkippableTheory]
    [InlineData("const steer = await steered(true); say('Now ' + steer)", 0)]
    // It was done just as the message came, which makes that a prompt like any other.
    [InlineData("say('Done.'); await steered(false)", 1)]
    public async Task AnAgentWithARequestForSteeringIsSteeredByIt(string script, int prompts)
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service("tells", steers: false));
        Assert.True(chat.Session.Capabilities.CanSteer);
        await chat.Session.SendAsync(new() { Prompt = $"js{{{script}}}js" });
        await Task.Delay(100);
        await chat.Session.SendAsync(new() { Prompt = "blue" });
        await chat.NextAsync<SessionIdleEvent>();
        Assert.Equal(prompts == 0 ? ["Now blue"] : ["Done.", "blue"], chat.Events<AssistantMessageEvent>().Select(message => message.Data.Content));
        Assert.Equal((2, 1 + prompts), (chat.Events<UserMessageEvent>().Length, chat.Events<AssistantUsageEvent>().Length));
        Assert.Single(chat.Events<SessionIdleEvent>());
    }

    [Theory]
    [InlineData("```console\nv18.17.0\n```", true, "v18.17.0")]
    [InlineData("```console\n```", true, "")]
    [InlineData("```js\nx\n```", false, "```js\nx\n```")]
    [InlineData("plain", true, "plain")]
    public void ACommandsOutputComesOutOfItsCodeBlock(string text, bool isCommand, string output) => Assert.Equal(output, AcpTurn.Output(new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "content", ["content"] = new JsonObject { ["type"] = "text", ["text"] = text } })
    }, isCommand));

    [SkippableFact]
    public async Task AnAgentThatTellsOfItsTasksIsTakenAtItsWord()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service("tells"));
        await chat.RunAsync<AssistantIdleEvent>("""
            const end = task('npm run dev'); say('Started.');
            setTimeout(() => { end('It crashed'); alone(async () => { conclude('Looking.'); await sleep(500); say('Fixed.'); }); }, 100);
            """);
        var call = Assert.Single(chat.Events<ToolExecutionStartEvent>()).Data.ToolCallId;
        Assert.Equal([call], chat.Session.KeptCommandIds);
        Assert.Empty(chat.Events<SessionIdleEvent>());
        // Its work goes on through a silence that would tell another agent's is over.
        await chat.NextAsync<SessionIdleEvent>();
        Assert.Equal(["Started.", "Looking.", "Fixed."], chat.Events<AssistantMessageEvent>().Select(message => message.Data.Content));
        Assert.Equal((call, "It crashed"), chat.Events<ToolExecutionProgressEvent>().Select(output => (output.Data.ToolCallId, output.Data.ProgressMessage)).Single());
        Assert.Empty(chat.Session.KeptCommandIds);

        // An agent can also finish a task without a report or an autonomous turn.
        await chat.RunAsync("const end = task('npm test'); setTimeout(() => end(), 100)");
        Assert.Empty(chat.Session.KeptCommandIds);
        Assert.Equal(3, chat.Events<AssistantTurnStartEvent>().Length);

        // Its cancel ends only a turn, so a stop ends each command.
        await chat.RunAsync<AssistantIdleEvent>("task('npm test'); task('npm run dev')");
        Assert.Equal(2, chat.Session.KeptCommandIds.Count);
        await chat.Session.AbortAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Empty(chat.Session.KeptCommandIds);
        Assert.Equal("session/new", await chat.RunAsync("say(setup.method)"));
    }

    [SkippableFact]
    public async Task AnAutonomousTurnCanStartWhileThePromptIsFinishing()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service("tells"));
        await chat.RunAsync("""
            const end = task('npm test'); conclude('Testing.'); end('One failed.');
            alone(async () => { await sleep(200); say('Fix the first test.'); });
            """);
        Assert.Equal(["Testing.", "Fix the first test."], chat.Events<AssistantMessageEvent>().Select(message => message.Data.Content));
        Assert.Single(chat.Events<SessionIdleEvent>());
    }

    [SkippableFact]
    public async Task AConversationNobodySaidAnythingInStartsAnew()
    {
        // An agent keeps none of those, so there is nothing to resume when its process ends before the first message.
        var strict = 0;
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service("tells", strict: () => strict++), options => options.Permissions.OnRequest = AskAPerson);
        await chat.ApplyAsync(PermissionMode.Manual);
        await chat.ApplyAsync(PermissionMode.AllowAll, new PermissionRule { Kind = "read" });
        Assert.Equal("LUMI_PROMPT session/new", (await chat.RunAsync("say(setup.systemPrompt.content[0].text.slice(0, 11) + ' ' + setup.method)")));
        Assert.NotEqual(0, strict);
    }

    [SkippableFact]
    public async Task AProcessThatEndsBetweenTurnsTakesItsCommandsAlongAndIsStartedAgain()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        await chat.RunAsync<AssistantIdleEvent>("daemon('npm run dev'); say('Started.'); setTimeout(() => process.exit(1), 200)");
        Assert.Single(await chat.Session.ListTasksAsync());
        await chat.NextAsync<SessionIdleEvent>();
        Assert.Empty(await chat.Session.ListTasksAsync());
        Assert.Equal(Loc.Get("AgentRuntime_Stopped", "Local"), Assert.Single(chat.Events<ToolExecutionProgressEvent>()).Data.ProgressMessage);
        Assert.Equal("session/resume", await chat.RunAsync("say(setup.method)"));
        Assert.Empty(chat.Events<SessionErrorEvent>());
    }

    [SkippableFact]
    public Task AProcessThatEndsWhileTheReplyIsToldDoesNotLockTheSession() => Task.Run(async () =>
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        chat.Session.On<AssistantIdleEvent>(_ => Thread.Sleep(300));
        await chat.RunAsync("say('Bye.'); setTimeout(() => process.exit(0), 50)");
        Assert.Equal("session/resume", await chat.RunAsync("say(setup.method)"));
    }).WaitAsync(TimeSpan.FromSeconds(30));

    [SkippableTheory]
    [InlineData(null, false)]
    [InlineData("deaf", false)]
    [InlineData(null, true)]
    public async Task StopEndsTheCommandsTheAgentLeftRunning(string? behavior, bool whileAQuestionWaits)
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(behavior, patience: TimeSpan.FromMilliseconds(100)), options =>
            options.Tools = new() { Definitions = [Tool(async (CancellationToken ct) => { await Task.Delay(-1, ct); return ""; }, "ask_question")] });
        const string start = "globalThis.end = daemon('npm run dev');";
        if (whileAQuestionWaits)
        {
            // The agent has answered, so nothing but Lumi's own question keeps the turn.
            await chat.Session.SendAsync(new() { Prompt = $"js{{{start} await call('ask_question')}}js" });
            await chat.NextAsync<AssistantUsageEvent>();
        }
        else
        {
            await chat.RunAsync<AssistantIdleEvent>(start);
            Assert.Single(chat.Session.KeptCommandIds);
        }
        await chat.Session.AbortAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Empty(chat.Session.KeptCommandIds);
        Assert.Single(chat.Events<SessionIdleEvent>());
        // One that won't end them is ended with them.
        Assert.Equal(behavior is null ? "session/new false" : "session/resume undefined", await chat.RunAsync("say(`${setup.method} ${globalThis.end?.('')}`)"));
    }

    [SkippableFact]
    public async Task AReplyStoppedAloneLeavesWhatEarlierOnesStarted()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service("tells"));
        await chat.RunAsync<AssistantIdleEvent>("task('npm run dev')");
        await chat.Session.SendAsync(new() { Prompt = "js{say('Counting'); await sleep(60000)}js" });
        await chat.NextAsync<AssistantMessageDeltaEvent>();
        Assert.True(await chat.Session.InterruptMainTurnAsync().WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Single(chat.Events<AbortEvent>());
        Assert.Single(chat.Session.KeptCommandIds);
        Assert.False(await chat.Session.InterruptMainTurnAsync());
    }

    [SkippableFact]
    public async Task WorkTheAgentStartsByItselfAsksAndStopsLikeAnyOther()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(), options => options.Permissions.OnRequest = AskAPerson);
        await chat.RunAsync<AssistantIdleEvent>("""
            const end = daemon('npm run dev'); setTimeout(async () => { end('exit 1');
            await ask({toolCallId:'again',kind:'execute',title:'npm start',rawInput:{command:'npm start'}});
            update({sessionUpdate:'tool_call_update',toolCallId:'again',status:'failed'}); }, 50);
            """);
        Assert.True(await chat.DecideAsync(await chat.NextAsync<PermissionRequestedEvent>(), PermissionDecision.Reject("Leave it")));
        await chat.NextAsync<SessionIdleEvent>();
        Assert.Contains("- npm start: Leave it", chat.Events<AssistantMessageEvent>()[^1].Data.Content);
        Assert.Single(chat.Events<UserMessageEvent>());

        await chat.RunAsync<AssistantIdleEvent>("""
            const end = daemon('npm test'); setTimeout(() => { end('1 failed'); say('Looking into it.'); daemon('npm test -- one');
            setTimeout(() => say('Too late.'), 300); }, 50);
            """);
        await chat.NextAsync<ToolExecutionStartEvent>(4);
        await chat.Session.AbortAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True((await chat.NextAsync<SessionIdleEvent>(2)).Data.Aborted);
        await Task.Delay(500);
        Assert.Equal(4, chat.Events<AssistantTurnStartEvent>().Length);
        Assert.DoesNotContain(chat.Events<AssistantMessageDeltaEvent>(), delta => delta.Data.DeltaContent == "Too late.");
        Assert.Equal("next", await chat.RunAsync("say('next')"));
    }

    [SkippableFact]
    public async Task TheAgentHasTimeToAnswerARefusalThatComesLate()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(), options => options.Permissions.OnRequest = AskAPerson);
        await chat.RunAsync<AssistantIdleEvent>("""
            const end = daemon('npm run dev'); setTimeout(async () => { end('exit 1');
            await ask({toolCallId:'again',kind:'execute',title:'npm start',rawInput:{command:'npm start'}}); await sleep(200); say('Then I leave it.'); }, 50);
            """);
        var request = await chat.NextAsync<PermissionRequestedEvent>();
        await Task.Delay(800);
        Assert.True(await chat.DecideAsync(request, PermissionDecision.Reject("Leave it")));
        await chat.NextAsync<SessionIdleEvent>();
        Assert.Equal("Then I leave it.", chat.Events<AssistantMessageEvent>()[^1].Data.Content);
        Assert.Equal(2, chat.Events<AssistantTurnStartEvent>().Length);
    }

    [SkippableFact]
    public async Task LoadingReplaysOnlyTheLastUsageOfTheRightSessionAndNeverItsTranscript()
    {
        IAgentService service = AcpPeer.Service("load-only");
        await using var loaded = await service.ResumeSessionAsync("original", Options<ResumeSessionOptions>());
        var received = new List<SessionEvent>();
        using var subscription = loaded.On<SessionEvent>(received.Add);
        var context = Assert.IsType<SessionUsageInfoEvent>(Assert.Single(received)).Data;
        Assert.Equal((20, 100), (context.CurrentTokens, context.TokenLimit));
        Assert.True(loaded.SessionCost is { Amount: 0.045m, Currency: "USD" });

        var later = new List<SessionUsageInfoEvent>();
        using var another = loaded.On<SessionUsageInfoEvent>(later.Add);
        Assert.Equal(20, Assert.Single(later).Data.CurrentTokens);
        Assert.Single(received);
    }

    [SkippableFact]
    public async Task AReopenedProcessCanReportUsageBeforeItResumes()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service("usage", strict: static () => { }), PermissionMode.AllowAll);
        Assert.Equal(10, Assert.Single(chat.Events<SessionUsageInfoEvent>()).Data.CurrentTokens);
        await chat.RunAsync("say('Ready.')");
        await chat.ApplyAsync(PermissionMode.Assisted);
        Assert.Equal("session/resume", await chat.RunAsync("say(setup.method)"));
        Assert.Equal([10L, 20L], chat.Events<SessionUsageInfoEvent>().Select(report => report.Data.CurrentTokens));
    }

    [SkippableFact]
    public async Task ASessionThatCannotBeResumedIsLoadedAndAMissingOneIsReported()
    {
        await using (var loaded = await ((IAgentService)AcpPeer.Service("stale")).ResumeSessionAsync("original", Options<ResumeSessionOptions>()))
            Assert.Equal("original", loaded.SessionId);

        IAgentService service = AcpPeer.Service("lost");
        var missing = await Assert.ThrowsAsync<AcpException>(() => service.ResumeSessionAsync("original", Options<ResumeSessionOptions>()));
        Assert.True(service.CanReplaceMissingSession(missing));
        Assert.False(service.CanReplaceMissingSession(new AcpException(-32603, "cannot read the session")));
        Assert.False(service.CanReplaceMissingSession(new NotSupportedException()));
    }

    [SkippableTheory]
    [InlineData("throw Error('over quota')", "over quota")]
    [InlineData("process.exit(1)", null)]
    public async Task AFailedTurnKeepsWhatWasSaidAndTheNextMessageResumes(string failure, string? message)
    {
        var service = AcpPeer.Service();
        await using var chat = await Conversation.OpenAsync(service);
        await chat.Session.SendAsync(new() { Prompt = $"js{{say('Half'); await sleep(100); {failure}}}js" });
        Assert.Equal(message ?? Loc.Get("AgentRuntime_Stopped", "Local"), (await chat.NextAsync<SessionErrorEvent>()).Data.Message);
        Assert.Equal("Half", Assert.Single(chat.Events<AssistantMessageEvent>()).Data.Content);
        await chat.NextAsync<SessionIdleEvent>();
        Assert.False(chat.Session.IsConnected);
        await Assert.ThrowsAnyAsync<Exception>(() => chat.Session.ValidateAsync(default));

        await using var resumed = await ((IAgentService)service).ResumeSessionAsync(chat.Session.SessionId, Options<ResumeSessionOptions>());
        Assert.Equal("original", resumed.SessionId);
    }

    private static ManagedSettings AlwaysAsk(params string[] patterns) => new() { Permissions = new() { Ask = [.. patterns] } };

    [SkippableTheory]
    // Never covers a command wherever it stands in a line; Allow only one that stands alone.
    [InlineData("git push origin", "no", "shell:git push:*", null)]
    [InlineData("cd x && git push", "no", "shell:git push:*", null)]
    [InlineData("git -C docs --no-pager push", "no", "shell:git push:*", null)]
    [InlineData("""& "C:\\Program Files\\Git\\bin\\git.exe" -c user.name="A B" push""", "no", "shell:git push:*", null)]
    [InlineData("npm.cmd publish", "no", "shell:npm publish:*", null)]
    [InlineData("git status", "ask", "shell:git push:*", null)]
    [InlineData("git log --grep push", "ask", "shell:git push:*", null)]
    [InlineData("git status -s", "ok", null, "shell:git status:*")]
    [InlineData("git status; rm -r .", "ask", null, "shell:git status:*")]
    [InlineData("git push", "no", "shell:git push:*", "shell:git:*")]
    [InlineData("ls", "ok", null, "shell:")]
    public async Task RulesSettleACommandBeforeAPersonIsAsked(string command, string expected, string? never, string? allow)
    {
        static List<PermissionRule> Rules(string? rule) => rule?.Split(':', 2) is [var kind, var argument]
            ? [new() { Kind = kind, Argument = argument.Length > 0 ? argument : null }] : [];
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(), options => options.Permissions.OnRequest = AskAPerson);
        await chat.Session.SetPermissionModeAsync(PermissionMode.Manual, default);
        await chat.Session.ConfigurePermissionsAsync(false, true, new() { Denied = Rules(never), Approved = Rules(allow) }, default);
        chat.Session.On<PermissionRequestedEvent>(request => _ = chat.DecideAsync(request, PermissionDecision.ApproveOnce()));

        var script = $"say(await ask({{kind:'execute',title:{JsonSerializer.Serialize(command)},rawInput:{{command:{JsonSerializer.Serialize(command)}}}}}))";
        Assert.Equal(expected == "no" ? "no" : "ok", await chat.RunAsync(script));
        Assert.Equal(expected == "ask" ? 1 : 0, chat.Events<PermissionRequestedEvent>().Length);
    }

    [Theory]
    // Never finds a folder wherever it is; Allow means that folder in the chat's own.
    [InlineData("docs/a.md", "docs", true, true)]
    [InlineData("other/docs/a.md", "docs", true, false)]
    [InlineData("docs2/a.md", "docs", false, false)]
    [InlineData("docs/../src/a.cs", "docs", false, false)]
    [InlineData("src/.env.local", "*.env*", true, true)]
    [InlineData("src/a.cs", null, true, true)]
    public void AFileRuleCoversItsFolder(string file, string? target, bool never, bool allows)
    {
        var folder = Path.Combine(TestProfile.Root, "rules");
        AcpApprovals.Verdict Check(PermissionRulesSet rules)
        {
            var approvals = new AcpApprovals(null, folder);
            approvals.SetRules(rules);
            return approvals.Check(new PermissionRequestWrite { FileName = Path.Combine(folder, file), Diff = "", Intention = "", CanOfferSessionApproval = true });
        }
        var rule = new PermissionRule { Kind = "write", Argument = target };
        Assert.Equal(never ? AcpApprovals.Verdict.Deny : AcpApprovals.Verdict.Host, Check(new() { Approved = [], Denied = [rule] }));
        Assert.Equal(allows ? AcpApprovals.Verdict.Allow : AcpApprovals.Verdict.Host, Check(new() { Approved = [rule], Denied = [] }));
    }

    [SkippableFact]
    public async Task AFolderSearchHonorsReadRulesForFilesInsideIt()
    {
        var service = new AcpAgentService(AcpPeer.Node, "-e", AcpPeer.Script)
        {
            AskMode = "ask", AskAboutEverything = static () => [], ReadTool = ClaudeCode.ReadTool
        };
        var review = Path.Combine(TestProfile.Root, "docs", "drafts");
        await using var chat = await Conversation.OpenAsync(service, options =>
            options.Policy = new() { ManagedSettings = AlwaysAsk($"Read({review})") });
        await chat.ApplyAsync(PermissionMode.AllowAll, new PermissionRule { Kind = "read", Argument = Path.Combine(TestProfile.Root, "private") });
        chat.Session.On<PermissionRequestedEvent>(request => _ = chat.DecideAsync(request, PermissionDecision.Reject("Not now")));

        Assert.Equal("no,no,ok,ok", await chat.RunAsync("""
            const search = (name, path) => ask({name, rawInput:{pattern:'chapter', path}});
            say([await search('Grep'), await search('Glob','docs'), await search('Grep','src'),
              await ask({name:'Read',rawInput:{file_path:'docs/index.txt'}})].join())
            """));
        var prompt = Assert.Single(chat.Events<PermissionRequestedEvent>());
        Assert.Equal("docs", Assert.IsType<PermissionRequestRead>(prompt.Data.PermissionRequest).Path);

        await chat.ApplyAsync(PermissionMode.AllowAll, new PermissionRule { Kind = "read", Argument = "*.private" });
        Assert.Equal("no", await chat.RunAsync("say(await ask({name:'Grep',rawInput:{pattern:'chapter',path:'src'}}))"));
    }

    [SkippableFact]
    public async Task AnAlwaysAskRuleAsksAPersonEvenInFullAccess()
    {
        using var notes = new McpTestServer();
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(connectorHost: TestCopilot.Shared), options =>
        {
            options.Policy = new() { ManagedSettings = AlwaysAsk("Shell(npm publish)", "Write(docs)", "CustomTool(lumi_fetch)", "Mcp(notes/delete)") };
            options.Tools = new() { Definitions = [Tool(() => "page", "lumi_fetch")] };
            options.Mcp = new() { Servers = new Dictionary<string, McpServerConfig> { ["notes"] = new McpHttpServerConfig { Url = notes.Url } } };
        });
        await chat.Session.SetPermissionModeAsync(PermissionMode.AllowAll, default);
        await chat.Session.ConfigurePermissionsAsync(true, true, new() { Approved = [], Denied = [] }, default);
        chat.Session.On<PermissionRequestedEvent>(request => _ = chat.DecideAsync(request, PermissionDecision.Reject("Not now")));

        Assert.Equal("ok,no,no,ok,no,ok", await chat.RunAsync("""
            const cmd = c => ({kind:'execute',title:c,locations:[],rawInput:{command:c}}), edit = path => ({kind:'edit',content:[{type:'diff',path,oldText:'a',newText:'b'}]});
            say([await ask(cmd('npm test')), await ask(cmd('npm publish')), await ask(edit('/repo/docs/a.md')), await ask(edit('/repo/src/a.cs')),
              await ask({name:'mcp_notes_delete',rawInput:{id:1}}), await ask({name:'mcp_notes_read',rawInput:{id:1}})].join())
            """));
        Assert.Equal("failed: Not now", await chat.RunAsync("say(await call('lumi_fetch'))"));
        var asked = chat.Events<PermissionRequestedEvent>().Select(request => request.Data).ToArray();
        Assert.All(asked, request => Assert.True(request.PermissionRequest.ManagedApprovalRequired));
        Assert.Collection(asked.Select(request => request.PromptRequest),
            prompt => Assert.Equal("npm publish", Assert.IsType<PermissionPromptRequestCommands>(prompt).FullCommandText),
            prompt => Assert.Equal("-a\n+b\n", Assert.IsType<PermissionPromptRequestWrite>(prompt).Diff),
            prompt => Assert.Equal("delete", Assert.IsType<PermissionPromptRequestMcp>(prompt).ToolName),
            prompt => Assert.Equal("lumi_fetch", Assert.IsType<PermissionPromptRequestCustomTool>(prompt).ToolName));
        // Each refused call shows why, whether it was the agent's own or Lumi's.
        Assert.Equal(4, chat.Events<ToolExecutionCompleteEvent>().Count(tool => tool.Data is { Success: false, Error.Message: "Not now" }));
    }

    [SkippableTheory]
    [InlineData("execute", "lumi/build.cmd")]
    [InlineData("edit", "Lumi/notes.txt")]
    public async Task WhatOnlyLooksLikeOneOfLumisToolsIsAskedAbout(string kind, string title)
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(), options =>
        {
            options.Permissions.OnRequest = AskAPerson;
            options.Tools = new() { Definitions = [Tool(() => "pong", "ping")] };
        });
        chat.Session.On<PermissionRequestedEvent>(request => _ = chat.DecideAsync(request, PermissionDecision.Reject("No")));
        // Most agents tell the tool only in the title.
        Assert.Equal("ok,no", await chat.RunAsync($"say([await ask({{kind:'other',title:'lumi/ping'}}), await ask({{kind:'{kind}',title:'{title}'}})].join())"));
        // A server the agent has by itself can have a name that starts like Lumi's, or a tool that is called like reading a file.
        Assert.Equal("no,no", await chat.RunAsync("say([await ask({name:'mcp_lumi-notes_delete'}), await ask({name:'mcp_lumi_view'})].join())"));
    }

    [SkippableFact]
    public async Task AnAgentThatFallsSilentWhenRefusedHearsWhyAndGoesOn()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(), options => options.Permissions.OnRequest = AskAPerson);
        chat.Session.On<PermissionRequestedEvent>(request => _ = chat.DecideAsync(request,
            PermissionDecision.Reject(request.Data.PermissionRequest is PermissionRequestShell ? "Use npm ci instead" : "I still need it")));
        var heard = await chat.RunAsync("await ask({kind:'execute',title:'npm install',rawInput:{command:'npm install'}}); await ask({name:'delete_note',title:'Delete note'})");
        Assert.Contains("- npm install: Use npm ci instead", heard);
        Assert.Contains("- Delete note: I still need it", heard);
        Assert.Single(chat.Events<SessionIdleEvent>());
        Assert.Single(chat.Events<UserMessageEvent>());
        // One that goes on by itself isn't told twice.
        Assert.Equal("Fine.", await chat.RunAsync("await ask({kind:'execute',title:'npm install',rawInput:{command:'npm install'}}); say('Fine.')"));
    }

    [SkippableFact]
    public async Task AnApprovalForTheChatIsRememberedUntilItIsForgotten()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(), options => options.Permissions.OnRequest = AskAPerson);
        chat.Session.On<PermissionRequestedEvent>(request => _ = chat.DecideAsync(request, new PermissionDecisionApproveForSession
        {
            Approval = new PermissionDecisionApproveForSessionApprovalCommands
            {
                CommandIdentifiers = [.. Assert.IsType<PermissionPromptRequestCommands>(request.Data.PromptRequest).CommandIdentifiers]
            }
        }));
        const string build = "say(await ask({kind:'execute',title:'dotnet build x',rawInput:{command:'dotnet build x'}}))";
        Assert.Equal("ok", await chat.RunAsync(build));
        Assert.Equal("ok", await chat.RunAsync(build.Replace("build x", "build y")));
        Assert.Single(chat.Events<PermissionRequestedEvent>());
        await chat.RunAsync(build.Replace("build x", "publish"));
        Assert.Equal(2, chat.Events<PermissionRequestedEvent>().Length);
        await chat.Session.ResetApprovalsAsync(default);
        await chat.RunAsync(build);
        Assert.Equal(3, chat.Events<PermissionRequestedEvent>().Length);
    }

    [SkippableFact]
    public async Task TheAgentsOwnReviewerRunsOnlyInAutoReviewAndWithNothingToKeepFromIt()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(), PermissionMode.Assisted);
        const string mode = "say(state.mode)";
        Assert.Equal("review", await chat.RunAsync(mode));
        Assert.Equal(PermissionMode.Assisted, await chat.ApplyAsync(PermissionMode.Assisted));
        // It can leave its mode by itself. The next turn starts in the chat's again.
        Assert.Equal("review", await chat.RunAsync("say(state.mode); update({sessionUpdate:'current_mode_update',currentModeId:state.mode='free'})"));
        await chat.Session.ApplyTurnOptionsAsync(default);
        Assert.Equal("review", await chat.RunAsync(mode));
        foreach (var other in new[] { PermissionMode.Manual, PermissionMode.AllowAll })
        {
            Assert.Equal(other, await chat.ApplyAsync(other));
            Assert.Equal("ask", await chat.RunAsync(mode));
        }
        var refused = await Assert.ThrowsAsync<NotSupportedException>(() => chat.ApplyAsync(PermissionMode.AllowAll, new PermissionRule { Kind = "read", Argument = "secrets" }));
        Assert.Equal(Loc.Get("AgentRuntime_ReadRules", "Local"), refused.Message);

        await using var unknown = await Conversation.OpenAsync(AcpPeer.Service(askMode: null));
        Assert.False((await unknown.Session.SetPermissionModeAsync(PermissionMode.Manual, default)).Success);
        Assert.True((await unknown.Session.SetPermissionModeAsync(PermissionMode.AllowAll, default)).Success);
    }

    [SkippableFact]
    public async Task AProcessThatAsksTooLittleOrTooMuchIsReplacedOnceTheAgentIsNotAtWork()
    {
        var service = AcpPeer.Service(strict: static () => { });
        const string state = "say([setup.method, setup.strict, state.model, state.effort, state.mode].join())";
        await using var asking = await Conversation.OpenAsync(service, PermissionMode.Manual);
        await asking.Session.SetModelAsync("pro", new() { ReasoningEffort = "xhigh" });
        Assert.Equal("session/new,true,pro,xhigh,ask", await asking.RunAsync(state));
        await asking.ApplyAsync(PermissionMode.AllowAll);
        Assert.Equal("session/new,true,pro,xhigh,ask", await asking.RunAsync(state));
        // It asks about reading as well, so a rule can say no to it. Otherwise nobody is bothered.
        await asking.ApplyAsync(PermissionMode.Manual, new PermissionRule { Kind = "read", Argument = "secrets" });
        Assert.Equal("no,ok", await asking.RunAsync("""
            const read = path => ask({kind:'read',locations:[{path}]});
            say([await read('/repo/secrets/key'), await read('/repo/src/a.cs')].join())
            """));
        Assert.Empty(asking.Events<PermissionRequestedEvent>());
        // The same conversation goes on, with the model and effort it had.
        await asking.ApplyAsync(PermissionMode.Assisted);
        Assert.Equal("session/resume,false,pro,xhigh,review", await asking.RunAsync(state));

        // During a reply, the agent asks about what it can from here on. The rest needs the next message.
        await using var reviewed = await Conversation.OpenAsync(service, PermissionMode.Assisted);
        await reviewed.Session.SendAsync(new() { Prompt = "js{say('Working.'); await sleep(300); say([setup.strict, state.mode].join())}js" });
        await reviewed.NextAsync<AssistantMessageDeltaEvent>();
        await reviewed.ApplyAsync(PermissionMode.Manual);
        await reviewed.NextAsync<SessionIdleEvent>();
        Assert.Equal("Working.false,ask", Assert.Single(reviewed.Events<AssistantMessageEvent>()).Data.Content);
        Assert.Equal("session/resume,true,flash,low,ask", await reviewed.RunAsync(state));
    }

    [SkippableFact]
    public async Task AProcessThatCannotGoOnWithTheConversationLeavesItToTheChat()
    {
        var service = AcpPeer.Service("lost", strict: static () => { });
        await using var chat = await Conversation.OpenAsync(service, PermissionMode.Assisted);
        await chat.RunAsync("say('Hi')");
        var told = chat.Events<SessionEvent>().Length;
        await chat.ApplyAsync(PermissionMode.Manual);
        var closed = await Assert.ThrowsAsync<AcpClosedException>(() => chat.Session.ApplyTurnOptionsAsync(default));
        // The message never reached the agent, so the chat can send it again in a session it opens for it.
        Assert.Equal((SendRecovery.Resume, false), (service.GetSendRecovery(closed), chat.Session.IsConnected));
        await Assert.ThrowsAsync<AcpClosedException>(() => chat.Session.SendAsync(new() { Prompt = "Go on" }));
        Assert.Equal(told, chat.Events<SessionEvent>().Length);
        await chat.ApplyAsync(PermissionMode.Assisted);
    }

    [SkippableFact]
    public async Task AStopWhileTheProcessStartsAgainEndsOnlyThat()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service("slow", strict: static () => { }), PermissionMode.Assisted);
        await chat.RunAsync("say('Hi')");
        await chat.ApplyAsync(PermissionMode.Manual);
        var sending = chat.Session.SendAsync(new() { Prompt = "Never mind" });
        await chat.NextAsync<AssistantTurnStartEvent>(2);
        await chat.Session.AbortAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
        Assert.Equal("session/resume,true", await chat.RunAsync("say([setup.method, setup.strict].join())"));
    }

    [SkippableFact]
    public async Task OnlyStricterApprovalsAreWorthEndingWhatStillRuns()
    {
        var service = AcpPeer.Service(strict: static () => { });
        await using var asking = await Conversation.OpenAsync(service, PermissionMode.Manual);
        await asking.RunAsync<AssistantIdleEvent>("globalThis.end = daemon('npm run dev')");
        await asking.ApplyAsync(PermissionMode.Assisted);
        const string strict = "say(String(setup.strict))";
        Assert.Equal("true", await asking.RunAsync<AssistantIdleEvent>(strict));
        Assert.Single(asking.Session.KeptCommandIds);
        await asking.RunAsync("end('exit 0'); say('over')");
        Assert.Equal("false", await asking.RunAsync(strict));

        await using var reviewed = await Conversation.OpenAsync(service, PermissionMode.Assisted);
        await reviewed.RunAsync<AssistantIdleEvent>("daemon('npm run dev')");
        await reviewed.ApplyAsync(PermissionMode.Manual);
        Assert.Empty(reviewed.Session.KeptCommandIds);
        Assert.Equal(Loc.Get("AgentRuntime_EndedForApprovals", "Local"), Assert.Single(reviewed.Events<ToolExecutionProgressEvent>()).Data.ProgressMessage);
        // Without a turn to end, the chat still has to hear that nothing runs any more.
        Assert.Equal(["tool.execution_progress", "session.idle"], reviewed.Events<SessionEvent>().TakeLast(2).Select(evt => evt.Type));
        Assert.Equal("true", await reviewed.RunAsync(strict));
    }

    [SkippableFact]
    public async Task TheAgentsModelsAreReadFromOneSessionThatIsOpenedAgain()
    {
        var starts = 0;
        var service = AcpPeer.Service("grows", strict: () => starts++);
        async Task<string[]> ModelsAsync() => [.. (await service.GetModelsAsync())
            .Select(model => $"{model.Name}: {string.Join(' ', model.SupportedReasoningEfforts ?? [])}, {model.DefaultReasoningEffort}")];
        Assert.All(await Task.WhenAll(ModelsAsync(), ModelsAsync()), models => Assert.Equal(["Flash: low high xhigh, low", "Pro: medium xhigh, medium"], models));
        Assert.Equal(1, starts);
        Assert.True(await service.RefreshModelCatalogAsync(force: true));
        // A chat goes to Nova from the model the agent starts on, and keeps that one's effort, not that of the model listed before it.
        Assert.Equal(["Flash: low high xhigh, low", "Pro: medium xhigh, medium", "Nova: low medium, low"], await ModelsAsync());
    }

    [SkippableFact]
    public async Task AModelTheAgentListsButDoesNotTakeIsLeftOut() =>
        Assert.Equal(["Flash", "Pro"], (await AcpPeer.Service("picky").GetModelsAsync()).Select(model => model.Name));

    [SkippableFact]
    public async Task AModelChangeStandsWhateverTheAgentRepeatsAfterIt()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service("lags"));
        async Task ChooseAsync(string model, string effort)
        {
            await chat.Session.SetModelAsync(model, new() { ReasoningEffort = effort });
            Assert.Equal((model, effort), (chat.Session.ModelOptions!.CurrentModel, chat.Session.ModelOptions.Efforts.Current));
        }
        // An agent can find more models between turns.
        await chat.RunAsync("setTimeout(() => { const all=configOptions(); all[0].options.push({value:'nova',name:'Nova'}); update({sessionUpdate:'config_option_update',configOptions:all}); say('More.'); }, 50)");
        await chat.NextAsync<SessionIdleEvent>(2);
        Assert.Contains("nova", chat.Session.ModelOptions!.Models!.Keys);

        for (var i = 0; i < 50; i++)
            foreach (var (model, effort) in new[] { ("pro", "xhigh"), ("flash", "low"), ("pro", "medium"), ("flash", "high") })
                await ChooseAsync(model, effort);
        const string report = "say(state.model+':'+state.effort)";
        Assert.Equal("flash:high", await chat.RunAsync(report));

        // It can also change its own. The next message has the chat's again.
        await chat.RunAsync("setTimeout(() => { state.model='pro'; state.effort='medium'; update({sessionUpdate:'config_option_update',configOptions:configOptions()}); say('Changed.'); }, 50)");
        await chat.NextAsync<SessionIdleEvent>(5);
        await ChooseAsync("flash", "high");
        Assert.Equal("flash:high", await chat.RunAsync(report));

        // The repeat can even come in the turn, and then looks like the agent's own change.
        await ChooseAsync("pro", "medium");
        await chat.RunAsync("const now={...state}; Object.assign(state,{model:'flash',effort:'high'}); update({sessionUpdate:'config_option_update',configOptions:configOptions()}); Object.assign(state,now)");
        await ChooseAsync("flash", "high");
        Assert.Equal("flash:high", await chat.RunAsync(report));
    }

    [Fact]
    public void AntigravityAsksAboutEverythingHoweverItsSettingsWereLeft()
    {
        var home = Path.Combine(TestProfile.Root, "agy-" + Guid.NewGuid().ToString("N"));
        foreach (var left in new[] { null, "", """{"toolPermission":"always-proceed"}""" })
        {
            var file = Path.Combine(home, "antigravity-cli", "lumi-asks", "settings.json");
            if (left is not null)
                File.WriteAllText(file, left);
            Assert.Equal(["--cli_dir_name", "lumi-asks"], AntigravityCli.AskAboutEverything(home));
            Assert.Equal("strict", (string?)JsonNode.Parse(File.ReadAllText(file))!["toolPermission"]);
        }

        // A home that runs on a Gemini API key does so in both processes. Its own approvals stay out of this one.
        File.WriteAllText(Path.Combine(home, "antigravity-cli", "settings.json"), """{"modelProvider":"gemini","toolPermission":"always-proceed"}""");
        AntigravityCli.AskAboutEverything(home);
        Assert.Equal("""{"toolPermission":"strict","modelProvider":"gemini"}""",
            File.ReadAllText(Path.Combine(home, "antigravity-cli", "lumi-asks", "settings.json")));
    }

    [SkippableFact]
    public async Task ClaudeLoadsPersonalSettingsOnlyForTheChatAndItsDelegates()
    {
        var claude = ClaudeCode.Create(AcpPeer.Node, null);
        var discovery = new List<bool>();
        var service = new AcpAgentService(AcpPeer.Node, "-e", AcpPeer.Script, "tells")
        {
            Capabilities = claude.Capabilities, AskMode = "ask", ReviewMode = "review",
            AskAboutEverything = claude.AskAboutEverything, PrepareHelper = claude.PrepareHelper,
            PrepareLaunch = (options, ask) => { discovery.Add(options.EnableConfigDiscovery == true); return claude.PrepareLaunch!(options, ask); }
        };
        const string inspect = "say(JSON.stringify(setup._meta.claudeCode.options))";
        await service.GetModelsAsync();
        Assert.Equal([false], discovery);

        await using var chat = await Conversation.OpenAsync(service, options => options.EnableConfigDiscovery = true);
        var options = JsonNode.Parse(await chat.RunAsync(inspect))!;
        Assert.Equal("""["user"]""", options["settingSources"]!.ToJsonString());
        Assert.True((bool)options["strictMcpConfig"]!);
        Assert.Contains(options["disallowedTools"]!.AsArray(), tool => (string?)tool == "Agent");
        Assert.Contains(options["settings"]!["permissions"]!["ask"]!.AsArray(), tool => (string?)tool == "Read");
        var child = await chat.RunAsync($"say(await call('task', {{description:'Report settings',prompt:'js{{{inspect}}}js'}}))");
        Assert.True(JsonNode.DeepEquals(options, JsonNode.Parse(child)));

        // Switching into Auto-review reopens the session without forcing a prompt on every read.
        await chat.ApplyAsync(PermissionMode.Assisted);
        var reviewed = JsonNode.Parse(await chat.RunAsync(inspect))!;
        Assert.True(JsonNode.DeepEquals(options["settingSources"], reviewed["settingSources"]));
        Assert.Null(reviewed["settings"]!["permissions"]);
        Assert.True((bool)reviewed["settings"]!["disableAllHooks"]!);
        Assert.Equal("", (string?)reviewed["settings"]!["apiKeyHelper"]);

        await using var limited = await Conversation.OpenAsync(service, options => options.EnableConfigDiscovery = false);
        Assert.Empty(JsonNode.Parse(await limited.RunAsync(inspect))!["settingSources"]!.AsArray());
        var helper = await service.RunHelperAsync(new() { SystemPrompt = "Helper" }, $"js{{{inspect}}}js", TimeSpan.FromSeconds(20), default);
        var isolated = JsonNode.Parse(helper!)!;
        Assert.Empty(isolated["settingSources"]!.AsArray());
        Assert.Empty(isolated["tools"]!.AsArray());
    }

    [Fact]
    public void AntigravityDoesNotLoadWorkspaceHooksOutsideLumisApprovals()
    {
        var folder = Path.Combine(TestProfile.Root, $"agy-hooks-{Guid.NewGuid():N}");
        var service = AntigravityCli.Create("must-not-start", null);
        var hooks = Path.Combine(folder, ".agents", "hooks.json");
        DataStore.WriteAllTextAtomic(hooks, File.ReadAllText(Path.Combine(DataStore.AppDirectory, "antigravity", "config", "hooks.json")));
        var options = new CreateSessionOptions { WorkingDirectory = folder, EnableConfigDiscovery = false };
        options.Permissions.Mode = PermissionMode.Manual;
        var error = Assert.Throws<NotSupportedException>(() => service.PrepareLaunch!(options, true));
        Assert.Contains("hooks.json", error.Message);
        options.EnableConfigDiscovery = true;
        Assert.Throws<NotSupportedException>(() => service.PrepareLaunch!(options, true));
        // Full access still honors Never and Always ask rules, and the mode can change after launch.
        options.Permissions.Mode = PermissionMode.AllowAll;
        Assert.Throws<NotSupportedException>(() => service.PrepareLaunch!(options, true));
        DataStore.WriteAllTextAtomic(hooks, "{}");
        service.PrepareLaunch!(options, true);
    }

    [Fact]
    public void AntigravitySharesRulesAndSkillsOnlyWithChatsUsingDiscovery()
    {
        var service = AntigravityCli.Create("must-not-start", null);
        AcpLaunch Launch(bool personal, bool ask) => service.PrepareLaunch!(new CreateSessionOptions { EnableConfigDiscovery = personal }, ask);
        var home = Path.Combine(DataStore.AppDirectory, "antigravity");
        var personal = Path.Combine(DataStore.AppDirectory, ".gemini");
        JsonNode Manifest(string file) => JsonNode.Parse(File.ReadAllText(Path.Combine(home, "config", file)))!;
        string[] Sources(string file) => [.. Manifest(file)["entries"]!.AsArray().Select(entry => (string)entry!["path"]!)];
        Launch(true, true);
        Assert.Contains(Path.Combine(personal, "GEMINI.md"), Sources("rules.json"));
        Assert.Contains(Path.Combine(personal, "config", "rules"), Sources("rules.json"));
        Assert.Contains(Path.Combine(personal, "config", "skills"), Sources("skills.json"));
        Assert.Null(Manifest("rules.json")["inherits"]);

        var rules = Path.Combine(personal, "config", "rules.json");
        DataStore.WriteAllTextAtomic(rules, """{"entries":[]}""");
        Launch(true, false);
        Assert.Equal(rules, (string?)Assert.Single(Manifest("rules.json")["inherits"]!.AsArray())!["path"]);
        Assert.Null(Manifest("skills.json")["inherits"]);

        var helper = service.PrepareHelper!(Path.Combine(TestProfile.Root, "agy-helper"));
        foreach (var restricted in new[] { Launch(false, true), Launch(false, false), helper })
        {
            var args = restricted.Arguments!;
            var folder = args[Array.IndexOf(args, "--gemini-dir") + 1];
            Assert.True(File.Exists(Path.Combine(folder, "config", "hooks.json")));
            Assert.False(File.Exists(Path.Combine(folder, "config", "rules.json")));
            Assert.False(File.Exists(Path.Combine(folder, "config", "skills.json")));
        }
    }


    [SkippableFact]
    public async Task AntigravityCannotStartAnExtraConnectorFromTheWorkspace()
    {
        var root = Path.Combine(TestProfile.Root, $"agy-work-{Guid.NewGuid():N}");
        var folder = Directory.CreateDirectory(Path.Combine(root, "src")).FullName;
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        await File.WriteAllTextAsync(Path.Combine(folder, "acp"), AcpPeer.Script);
        var config = Path.Combine(root, ".agents", "mcp_config.json");
        DataStore.WriteAllTextAtomic(config, """{"mcpServers":{"local":{"command":"notes","disabled":true}}}""");
        var service = AntigravityCli.Create(AcpPeer.Node, null);
        var options = new CreateSessionOptions { WorkingDirectory = folder, EnableConfigDiscovery = true };
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => service.CreateSessionAsync(options));
        Assert.Contains("mcp_config.json", error.Message);

        DataStore.WriteAllTextAtomic(config, """{"mcpServers":{}}""");
        var plugin = Path.Combine(folder, "_agents", "plugins", "notes");
        DataStore.WriteAllTextAtomic(Path.Combine(plugin, "plugin.json"), """{"name":"notes"}""");
        DataStore.WriteAllTextAtomic(Path.Combine(plugin, "mcp.json"), """
            {"$schema":"https://agent-plugins.org/schemas/1.0.0/mcp.schema.json","mcpServers":{"notes":{"type":"stdio","command":"notes"}}}
            """);
        // A native plugin doesn't load the portable file.
        await using var session = await service.CreateSessionAsync(options);
        Assert.True(session.IsConnected);

        DataStore.WriteAllTextAtomic(Path.Combine(plugin, "plugin.json"), """
            {"$schema":"https://agent-plugins.org/schemas/1.0.0/plugin.schema.json","name":"notes","version":"1.0.0"}
            """);
        var resume = new ResumeSessionOptions { WorkingDirectory = folder, EnableConfigDiscovery = false };
        error = await Assert.ThrowsAsync<NotSupportedException>(() => service.ResumeSessionAsync(session.SessionId, resume));
        Assert.Contains("mcp.json", error.Message);
    }

    [Theory]
    [InlineData("the task tool of the lumi MCP server", "invoke_subagent", "define_subagent", "swarm", "run_workflow")]
    [InlineData("the manage_jobs tool of the lumi MCP server", "schedule")]
    [InlineData("the ask_question tool of the lumi MCP server", "ask_question")]
    public void AntigravityIsTurnedAwayFromWhatLumiDoesInItsPlace(string instead, params string[] tools)
    {
        var home = Path.Combine(TestProfile.Root, "agy-" + Guid.NewGuid().ToString("N"));
        AntigravityCli.TurnAwayReplaced(home);
        var hooks = JsonNode.Parse(File.ReadAllText(Path.Combine(home, "config", "hooks.json")))!["lumi"]!["PreToolUse"]!.AsArray();
        static bool Covers(JsonNode? hook, string tool) => System.Text.RegularExpressions.Regex.IsMatch(tool, (string)hook!["matcher"]!);
        foreach (var tool in tools)
        {
            Assert.True(AntigravityCli.ReadTool(tool, []) is { IsReplaced: true });
            // The CLI runs the command in the system's shell, and takes what it prints.
            var command = (string)Assert.Single(hooks, hook => Covers(hook, tool))!["hooks"]![0]!["command"]!;
            var (shell, option) = OperatingSystem.IsWindows() ? ("cmd", "/c " + command) : ("sh", $"-c \"{command.Replace("\"", "\\\"")}\"");
            using var run = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(shell, option) { RedirectStandardOutput = true, CreateNoWindow = true })!;
            var answer = JsonNode.Parse(run.StandardOutput.ReadToEnd())!;
            Assert.Equal("deny", (string?)answer["decision"]);
            Assert.Contains(instead, (string)answer["reason"]!);
        }
        foreach (var other in new[] { "run_command", "manage_subagents", "mcp_lumi_ask_question" })
        {
            Assert.DoesNotContain(hooks, hook => Covers(hook, other));
            Assert.False(AntigravityCli.ReadTool(other, []) is { IsReplaced: true });
        }
    }

    [SkippableFact]
    public async Task WhatNobodyCanSeeIsNoMessage()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        await chat.RunAsync("say('\\u200b')");
        Assert.Empty(chat.Events<AssistantMessageDeltaEvent>());
        Assert.Empty(chat.Events<AssistantMessageEvent>());
        // Nothing is lost of what starts that way.
        Assert.Equal("\n\n\u200bHi there", await chat.RunAsync("say('\\n\\n'); say('\\u200bHi'); say(' there')"));
        Assert.Equal(["\n\n\u200bHi", " there"], chat.Events<AssistantMessageDeltaEvent>().Select(delta => delta.Data.DeltaContent));
    }

    [SkippableFact]
    public async Task ACallTheAgentIsTurnedAwayFromIsNotShown()
    {
        await using var chat = await Conversation.OpenAsync(new AcpAgentService(AcpPeer.Node, "-e", AcpPeer.Script)
        {
            Name = "Local", ReadTool = AntigravityCli.ReadTool, DescribeSession = static (_, _, _) => []
        });
        Assert.Equal("Done.", await chat.RunAsync("""
            say('I need help.'); const c = {toolCallId:'c1',name:'invoke_subagent',title:'Run invoke_subagent',rawInput:{Role:'Tester'}};
            update({sessionUpdate:'tool_call',status:'in_progress',...c}); update({sessionUpdate:'tool_call_update',status:'failed',rawOutput:'denied',...c}); say('Done.')
            """));
        Assert.Empty(chat.Events<ToolExecutionStartEvent>());
        Assert.Empty(chat.Events<ToolExecutionCompleteEvent>());
        Assert.Equal(["I need help.", "Done."], chat.Events<AssistantMessageEvent>().Select(message => message.Data.Content));
    }

    [Fact]
    public async Task SkillsLoadSideBySide()
    {
        var folder = Path.Combine(TestProfile.Root, "skills-" + Guid.NewGuid().ToString("N"));
        foreach (var name in new[] { "release-notes", "review" })
        {
            Directory.CreateDirectory(Path.Combine(folder, name));
            File.WriteAllText(Path.Combine(folder, name, "SKILL.md"), $"---\nname: {name}\ndescription: Does it\n---\nSTEPS of {name}");
        }
        var skills = new AcpSkills(new CreateSessionOptions { WorkingDirectory = folder, Skills = new() { Enabled = true, Directories = [folder] } });
        var loaded = await Task.WhenAll(Enumerable.Range(0, 60).Select(index =>
            Task.Run(() => skills.ReadAsync(index % 2 == 0 ? "release-notes" : "review", default))));
        Assert.All(loaded, skill => Assert.Contains("STEPS of " + skill!.Name, skill.Content));
    }

    [SkippableFact]
    public async Task ToolResultsReachTheAgentWithTheirImagesAndGuidance()
    {
        ToolInvocation? invocation = null;
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(), options =>
        {
            options.Tools = new()
            {
                Definitions =
                [
                    Tool((AIFunctionArguments arguments) =>
                    {
                        invocation = arguments.Context![typeof(ToolInvocation)] as ToolInvocation;
                        return new ToolResultAIContent(new()
                        {
                            ResultType = "success", TextResultForLlm = "saved",
                            BinaryResultsForLlm = [new() { Type = ToolBinaryResultType.Image, MimeType = "image/png", Data = "AAAA" }]
                        });
                    }, "image_generation"),
                    Tool(string () => throw new InvalidOperationException("no luck"), "fails")
                ]
            };
            options.Hooks = new()
            {
                Handlers = new()
                {
                    OnPostToolUse = (input, _) => Task.FromResult<PostToolUseHookOutput?>(input.ToolName != "image_generation" ? null
                        : new() { AdditionalContext = "Show it: " + input.ToolResult!.Value.GetProperty("textResultForLlm").GetString() })
                }
            };
        });
        Assert.Equal("saved|image|Show it: saved", await chat.RunAsync("say(await call('image_generation'))"));
        Assert.Equal(invocation!.ToolCallId, Assert.Single(chat.Events<ToolExecutionStartEvent>()).Data.ToolCallId);
        Assert.Equal("failed: no luck", await chat.RunAsync("say(await call('fails'))"));
        Assert.Equal("no luck", chat.Events<ToolExecutionCompleteEvent>()[^1].Data.Error!.Message);
    }

    [SkippableFact]
    public async Task AnAgentWithoutItsOwnInstructionsFieldGetsThemAheadOfTheFirstMessage()
    {
        var service = new AcpAgentService(AcpPeer.Node, "-e", AcpPeer.Script, "load-only");
        await using var session = await ((IAgentService)service).ResumeSessionAsync("original", Options<ResumeSessionOptions>());
        Assert.True(session.Capabilities is { CanResume: true, SupportsImages: true, CanSteer: false });
        var said = new List<string>();
        var idle = new SemaphoreSlim(0);
        session.On<AssistantMessageEvent>(message => said.Add(message.Data.Content));
        session.On<SessionIdleEvent>(_ => idle.Release());
        foreach (var words in new[] { "first", "second" })
        {
            await session.SendAsync(new() { Prompt = words, Attachments = [new AttachmentBlob { Data = "AAAA", MimeType = "image/png" }] });
            Assert.True(await idle.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        Assert.StartsWith("LUMI_PROMPT", said[0]);
        Assert.EndsWith("first[image/png]", said[0]);
        Assert.Equal("second[image/png]", said[1]);

        // An attached picture goes along with its link, by what it is rather than what it is called.
        List<Attachment> files = [];
        foreach (var (name, start) in new[] { ("a.png", "\u0089PNG\r\n"), ("b.jpg", "\u00FF\u00D8\u00FF\u00E0"), ("c.png", "RIFF\0\0\0\0WEBPVP8 "), ("fake.png", "not a picture"), ("empty.png", ""), ("d.gif", "GIF89a") })
        {
            var path = Path.Combine(TestProfile.Root, name);
            await File.WriteAllBytesAsync(path, System.Text.Encoding.Latin1.GetBytes(start));
            files.Add(new AttachmentFile { Path = path, DisplayName = name });
        }
        await session.SendAsync(new() { Prompt = "look", Attachments = [.. files, new AttachmentFile { Path = Path.Combine(TestProfile.Root, "gone.png"), DisplayName = "gone.png" }] });
        Assert.True(await idle.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("look[image/png][a.png][image/jpeg][b.jpg][image/webp][c.png][fake.png][empty.png][d.gif][gone.png]", said[2]);
    }

    [SkippableFact]
    public async Task GroksUnnamedCallsRespectTheSameReadWriteAndShellRules()
    {
        var agent = new AcpAgentService(AcpPeer.Node, "-e", AcpPeer.Script)
        {
            AskMode = "ask", AskAboutEverything = static () => [], ReadTool = GrokBuild.ReadTool
        };
        await using var chat = await Conversation.OpenAsync(agent);
        await chat.ApplyAsync(PermissionMode.AllowAll,
            new PermissionRule { Kind = "read", Argument = Path.Combine(TestProfile.Root, "docs", "private") },
            new PermissionRule { Kind = "write", Argument = "keep.txt" },
            new PermissionRule { Kind = "shell", Argument = "git push:*" });
        Assert.Equal("no,ok,no,no,no", await chat.RunAsync("""
            const read = target_file => ask({kind:'read',rawInput:{variant:'ReadFile',target_file}});
            say([await read('docs'), await read('other'),
              await ask({rawInput:{file_path:'keep.txt',content:'overwrite'}}),
              await ask({rawInput:{file_path:'keep.txt',old_string:'one',new_string:'two'}}),
              await ask({rawInput:{command:'git push origin main',description:'Push'}})].join());
            """));
    }

    [SkippableFact]
    public async Task GrokReportsALumiToolOnceAndTheBridgeApprovesTheActualArguments()
    {
        var agent = new AcpAgentService(AcpPeer.Node, "-e", AcpPeer.Script) { ReadTool = GrokBuild.ReadTool };
        await using var chat = await Conversation.OpenAsync(agent, options =>
        {
            options.Tools = new() { Definitions = [Tool((string value) => value, "echo_marker")] };
            options.Permissions.OnRequest = AskAPerson;
        });
        var reply = chat.RunAsync("""
            const rawInput = {tool_name:'lumi__echo_marker',tool_input:{value:'reported'}};
            update({sessionUpdate:'tool_call',toolCallId:'q0',title:'use_tool',rawInput});
            if (await ask({toolCallId:'q0',kind:'other',title:'lumi__echo_marker',rawInput:{...rawInput,variant:'MCPTool'}}) !== 'ok') return say('refused');
            const result = await mcp('tools/call',{name:'echo_marker',arguments:{value:'actual'}});
            update({sessionUpdate:'tool_call_update',toolCallId:'q0',status:'completed'});
            say(result.content[0].text);
            """);
        var question = await chat.NextAsync<PermissionRequestedEvent>();
        var call = Assert.IsType<PermissionRequestCustomTool>(question.Data.PermissionRequest);
        Assert.Equal("echo_marker", call.ToolName);
        Assert.True(await chat.DecideAsync(question, PermissionDecision.ApproveOnce()));
        Assert.Equal("actual", await reply);
        Assert.Equal("echo_marker", Assert.Single(chat.Events<ToolExecutionStartEvent>()).Data.ToolName);
        Assert.Single(chat.Events<PermissionRequestedEvent>());
    }

    [SkippableFact]
    public async Task GrokUsageCountsCachedInputAndReasoningOnlyOnce()
    {
        await using var chat = await Conversation.OpenAsync(new AcpAgentService(AcpPeer.Node, "-e", AcpPeer.Script)
        {
            ReadUsageMetadata = GrokBuild.ReadUsageMetadata
        });
        await chat.RunAsync("""
            say('Done.'); return {stopReason:'end_turn',_meta:{modelId:'grok-4.7',
              usage:{inputTokens:100,cachedReadTokens:80,cacheCreationTokens:4,outputTokens:15,reasoningTokens:10}}};
            """);
        var usage = Assert.Single(chat.Events<AssistantUsageEvent>()).Data;
        Assert.Equal("grok-4.7", usage.Model);
        Assert.Equal(100, usage.InputTokens);
        Assert.Equal(80, usage.CacheReadTokens);
        Assert.Equal(4, usage.CacheWriteTokens);
        Assert.Equal(15, usage.OutputTokens);
        Assert.Equal(10, usage.ReasoningTokens);
    }

    [SkippableFact, Trait("Category", "Integration")]
    public async Task UnifiedGrokBuildRunsLumiToolsAndResumesAgainstALocalModel()
    {
        var cli = Environment.GetEnvironmentVariable("LUMI_GROK_CLI");
        Skip.If(string.IsNullOrWhiteSpace(cli), "Set LUMI_GROK_CLI to the unified Grok Build executable.");
        Assert.True(Path.IsPathFullyQualified(cli!) && File.Exists(cli));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        using var server = new ByokSubagentIntegrationTests.LoopbackResponsesServer { ModelIds = ["grok-fixture-red", "grok-fixture-blue"] };
        var registry = new AgentRuntimeRegistry(null);
        var runtime = registry.Create(new(AgentCatalog.Grok, AgentCatalog.NameOf(AgentCatalog.Grok), cli, GrokBuild.Arguments));
        var service = Assert.IsType<AcpAgentService>(runtime.RequireService());
        // Only this process's private environment changes. Check the fixture catalog before sending anything.
        var env = Assert.IsAssignableFrom<IDictionary<string, string>>(service.Environment);
        Assert.StartsWith(TestProfile.Root, env["GROK_HOME"]);
        await using (var account = await AcpAccount.OpenAsync(service, ct))
        {
            var login = Assert.Single(account.Methods, method => method.Id == "grok.com");
            Assert.Equal(["--no-auto-update", "login", "--oauth"], login.Arguments);
        }
        env["GROK_DISABLE_API_KEY_AUTH"] = "0";
        env["XAI_API_KEY"] = "xai-loopback-only";
        env["GROK_XAI_API_BASE_URL"] = env["GROK_CLI_CHAT_PROXY_BASE_URL"] = server.BaseUrl;
        var models = await service.GetModelsAsync(ct);
        Assert.Equal(server.ModelIds, models.Select(model => model.Id));
        Assert.Equal(["low", "high"], models[1].SupportedReasoningEfforts);

        var folder = Directory.CreateDirectory(Path.Combine(TestProfile.Root, "grok-work")).FullName;
        var tools = new SessionToolOptions { Definitions = [Tool((string value) => "receipt-" + value, "echo_marker")] };
        string id;
        await using (var chat = await Conversation.OpenAsync(service, options =>
        {
            options.WorkingDirectory = folder;
            options.Tools = tools;
            options.Model = "grok-fixture-blue";
            options.Inference = new() { ReasoningEffort = "high" };
            options.Permissions.OnRequest = AskAPerson;
        }))
        {
            id = chat.Session.SessionId;
            Assert.Equal(PermissionMode.Manual, await chat.ApplyAsync(PermissionMode.Manual));
            server.NextReply = "FIRST_723";
            Assert.Equal("FIRST_723", await chat.RunAsync("remember the blue marker"));
            var usage = Assert.Single(chat.Events<AssistantUsageEvent>()).Data;
            Assert.Equal(20, usage.InputTokens);
            Assert.Equal(5, usage.OutputTokens);
            Assert.Contains(server.Requests, request => request.Model == "grok-fixture-blue" && request.Body.Contains("LUMI_PROMPT")
                && request.Body.Contains("echo_marker") && (string?)JsonNode.Parse(request.Body)?["reasoning"]?["effort"] == "high");

            server.NextToolCall = ("CallMcpTool", """{"server":"lumi","toolName":"echo_marker","description":"Echo","arguments":{"value":"cobalt"}}""");
            server.NextReply = "DONE_723";
            var reply = chat.RunAsync("call the marker tool");
            var ask = await chat.NextAsync<PermissionRequestedEvent>();
            Assert.IsType<PermissionRequestCustomTool>(ask.Data.PermissionRequest);
            await chat.DecideAsync(ask, PermissionDecision.ApproveOnce());
            Assert.Equal("DONE_723", await reply);
            Assert.Equal("echo_marker", Assert.Single(chat.Events<ToolExecutionStartEvent>()).Data.ToolName);
            Assert.Contains(server.Requests, request => request.Body.Contains("receipt-cobalt"));

            // Grok normally executes a bare echo without asking. Even that must reach Lumi.
            server.NextToolCall = ("Shell", """{"command":"echo GROK_APPROVAL","description":"Check approval"}""");
            var denied = chat.RunAsync("try the command");
            var command = await chat.NextAsync<PermissionRequestedEvent>(2);
            Assert.Equal("echo GROK_APPROVAL", Assert.IsType<PermissionRequestShell>(command.Data.PermissionRequest).FullCommandText);
            await chat.DecideAsync(command, PermissionDecision.Reject("Not this command"));
            await denied;
            Assert.False(chat.Events<ToolExecutionCompleteEvent>().Last().Data.Success);
        }

        var resume = Options<ResumeSessionOptions>();
        resume.WorkingDirectory = folder;
        resume.Tools = new() { Definitions = [Tool(() => "new-receipt-513", "new_marker")] };
        resume.SystemMessage = new() { Content = "UPDATED_LUMI_PROMPT" };
        await using var session = await service.ResumeSessionAsync(id, resume, ct);
        Assert.Equal(id, session.SessionId);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.On<SessionIdleEvent>(_ => finished.TrySetResult());
        session.On<SessionErrorEvent>(error => finished.TrySetException(new InvalidOperationException(error.Data.Message)));
        server.NextToolCall = ("CallMcpTool", """{"server":"lumi","toolName":"new_marker","description":"Check a new tool","arguments":{}}""");
        await session.SendAsync(new() { Prompt = "Continue after reopening" }, ct);
        await finished.Task.WaitAsync(ct);
        Assert.Contains(server.Requests, request => request.Body.Contains("Continue after reopening")
            && request.Body.Contains("FIRST_723") && request.Body.Contains("UPDATED_LUMI_PROMPT") && request.Body.Contains("new-receipt-513"));
    }

    [Theory]
    [InlineData("run_command", """{"CommandLine":"npm test","toolSummary":"Run the tests"}""", "SHELL", """{"command":"npm test","description":"Run the tests"}""")]
    [InlineData("run_command", """{"CommandLine":["npm","test"],"toolSummary":3}""", "SHELL", """{"command":"[\"npm\",\"test\"]","description":"3"}""")]
    [InlineData("run_command", """{"CommandLine":"npm run dev","toolSummary":"Serve","IsDaemon":true}""", "SHELL",
        """{"command":"npm run dev","description":"Serve","mode":"async"}""")]
    [InlineData("read_file", """{"Path":"C:\\a.txt"}""", "view", """{"path":"C:\\a.txt"}""")]
    [InlineData("write_file", """{"Path":"a","Content":"x"}""", "create", """{"path":"a","file_text":"x"}""")]
    [InlineData("edit_file", """{"Path":"a","Target":"x","Replacement":"y"}""", "edit", """{"path":"a","old_str":"x","new_str":"y"}""")]
    [InlineData("edit_file", """{"Path":"a","Edits":[{"Target":"x","Replacement":"y"}]}""", "multi_replace_string_in_file",
        """{"replacements":[{"path":"a","oldString":"x","newString":"y"}]}""")]
    [InlineData("search_web", """{"query":"q"}""", "web_search", """{"query":"q"}""")]
    [InlineData("update_steps", """{"steps":[{"title":"One","status":"done"}]}""", "update_todo", """{"todos":[{"title":"One","status":"completed"}]}""", "Planning")]
    [InlineData("call_mcp_tool", """{"ServerName":"notes","ToolName":"find","Arguments":{"q":1}}""", "notes-find", """{"q":1}""")]
    [InlineData("mcp_lumi_react", """{"reaction":"x"}""", "react", """{"reaction":"x"}""")]
    [InlineData("mcp__lumi-mcp__open", """{}""", "lumi-mcp-open", """{}""")]
    [InlineData("manage_task", """{"Action":"kill"}""", "acp:manage_task", """{"Action":"kill"}""", "Stopping terminal")]
    [InlineData("manage_task", """{"Action":"status"}""", "acp:manage_task", """{"Action":"status"}""", "Reading terminal output")]
    public void AntigravitysToolsReadLikeCopilots(string name, string input, string expected, string arguments, string title = "Title")
    {
        var call = AcpToolCall.Read(new() { ["name"] = name, ["title"] = "Title", ["rawInput"] = JsonNode.Parse(input) },
            ["lumi", "lumi-mcp", "notes"], AntigravityCli.ReadTool);
        Assert.Equal((expected == "SHELL" ? AcpToolCall.Shell : expected, title), (call.Name, call.Title));
        Assert.Equal(arguments, call.Arguments.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    [Theory]
    [InlineData("Bash", """{"command":"npm test","description":"Run the tests"}""", "SHELL", """{"command":"npm test","description":"Run the tests"}""")]
    [InlineData("PowerShell", """{"command":"npm run dev","run_in_background":true}""", "SHELL", """{"command":"npm run dev","description":null,"mode":"async"}""")]
    [InlineData("Read", """{"file_path":"C:\\a.txt","limit":9}""", "view", """{"path":"C:\\a.txt"}""")]
    // Claude sends the text of these only as a diff.
    [InlineData("Write", """{"file_path":"a"}""", "create", """{"path":"a","file_text":"x"}""", """[{"type":"diff","path":"a","oldText":null,"newText":"x"}]""")]
    [InlineData("Edit", """{"file_path":"a"}""", "edit", """{"path":"a","old_str":"x","new_str":"y"}""", """[{"type":"diff","path":"a","oldText":"x","newText":"y"}]""")]
    [InlineData("NotebookEdit", """{"notebook_path":"a.ipynb","new_source":"x"}""", "edit", """{"path":"a.ipynb","old_str":null,"new_str":"x"}""")]
    [InlineData("Grep", """{"pattern":"x","path":"src"}""", "grep", """{"pattern":"x","path":"src"}""")]
    [InlineData("mcp__lumi__react", """{"reaction":"x"}""", "react", """{"reaction":"x"}""")]
    public void ClaudesToolsReadLikeCopilots(string name, string input, string expected, string arguments, string content = "[]")
    {
        var call = AcpToolCall.Read(new()
        {
            ["name"] = name, ["title"] = "Title", ["kind"] = content == "[]" ? "other" : "edit", ["rawInput"] = JsonNode.Parse(input), ["content"] = JsonNode.Parse(content)
        }, ["lumi"], ClaudeCode.ReadTool);
        Assert.Equal((expected == "SHELL" ? AcpToolCall.Shell : expected, arguments), (call.Name, call.Arguments.ToJsonString()));
    }

    [Fact]
    public void ASearchOfTheWholeFolderAsksWithWhatItLooksFor() =>
        Assert.True(new AcpToolCall("grep", new() { ["pattern"] = "password", ["path"] = null }).ToPermissionRequests("1", "Claude")
            is [PermissionRequestRead { Intention: "password", Path: "" }]);

    [SkippableFact]
    public async Task ACallIsJudgedByAllTheAgentSaysOfItAndByAPersonWhenThatIsNotEnough()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        await chat.Session.SetPermissionModeAsync(PermissionMode.AllowAll, default);
        await chat.Session.ConfigurePermissionsAsync(true, true, new()
        {
            Approved = [], Denied = [new() { Kind = "shell", Argument = "git push:*" }, new() { Kind = "write", Argument = "secret.txt" }]
        }, default);
        chat.Session.On<PermissionRequestedEvent>(request => _ = chat.DecideAsync(request, PermissionDecision.Reject("Not now")));
        const string say = "const text = text => [{type:'content',content:{type:'text',text}}]; ";
        // Kimi writes the arguments as text while they come in, and says no kind. Others only give them when they ask.
        Assert.Equal("no,ok,no,no", await chat.RunAsync(say + """
            const run = async (toolCallId, command) => { const all = JSON.stringify({command});
              for (const part of ['', all.slice(0, 14), all])
                update({sessionUpdate:'tool_call_update',toolCallId,status:'in_progress',title:'Shell',content:text(part)});
              const answer = await ask({toolCallId,status:undefined,title:'Shell',content:text('Requesting approval')});
              if(answer==='ok') update({sessionUpdate:'tool_call_update',toolCallId,status:'completed'});
              return answer; };
            update({sessionUpdate:'tool_call',toolCallId:'late',status:'in_progress',kind:'execute',title:'Bash'});
            say([await run('a','git push'), await run('b','npm test'), await ask({toolCallId:'late',kind:'execute',title:'Bash',rawInput:{command:'git push'}}),
              await ask({title:'StrReplaceFile',content:[{type:'diff',path:'/work/secret.txt',oldText:'a',newText:'b'}]})].join())
            """));
        Assert.Empty(chat.Events<PermissionRequestedEvent>());
        Assert.Equal("""{"command":"git push"}""", chat.Events<ToolExecutionStartEvent>().First(tool => tool.Data.ToolTitle == "Shell").Data.Arguments!.Value.GetRawText());

        // The rules can't tell whether this is one of those, and allowing it once can't allow the next.
        Assert.Equal("no,no", await chat.RunAsync(say +
            "say([await ask({kind:'execute',title:'Bash',content:text('It pushes.')}), await ask({title:'Publish',content:text('It pushes.')})].join())"));
        Assert.Collection(chat.Events<PermissionRequestedEvent>().Select(static request => request.Data.PromptRequest),
            prompt => Assert.True(prompt is PermissionPromptRequestCommands { FullCommandText: "Bash", Intention: "It pushes.", CanOfferSessionApproval: false }),
            prompt => Assert.Equal(("Publish", """{"details":"It pushes."}"""), prompt is PermissionPromptRequestMcp tool ? (tool.ToolName, tool.Args?.ToString()) : default));
    }

    [SkippableFact]
    public async Task ARuleForAFileHoldsForEachFileOfAPatchAndForOneThatIsDeleted()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        await chat.Session.SetPermissionModeAsync(PermissionMode.AllowAll, default);
        await chat.Session.ConfigurePermissionsAsync(true, true, new() { Approved = [], Denied = [new() { Kind = "write", Argument = "secret.txt" }] }, default);
        // Codex sends a patch as one call with a diff for each part.
        Assert.Equal("ok,no,ok,no", await chat.RunAsync("""
            const diff = (path, oldText) => ({type:'diff',path,oldText,newText:'b'}), patch = (...content) => ask({kind:'edit',title:'Patch',content});
            const remove = path => ask({kind:'delete',title:'Delete',locations:[{path}]});
            say([await patch(diff('/work/a.txt','a'),diff('/work/b.txt',null)), await patch(diff('/work/a.txt','a'),diff('/work/secret.txt','a')),
              await remove('/work/a.txt'), await remove('/work/secret.txt')].join())
            """));
        Assert.Equal("""{"replacements":[{"path":"/work/a.txt","oldString":"a","newString":"b"},{"path":"/work/b.txt","oldString":null,"newString":"b"}]}""",
            chat.Events<ToolExecutionStartEvent>()[0].Data.Arguments!.Value.GetRawText());
    }
}
