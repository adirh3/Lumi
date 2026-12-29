using System.Text.Json;
using System.Text.Json.Nodes;
using Lumi.Services;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Xunit;
using static Lumi.Tests.AcpSessionTests;
using TaskStatus = Microsoft.Copilot.Rpc.TaskStatus;

namespace Lumi.Tests;

/// <summary>Sub-agents that Lumi runs for an ACP agent, each in a session of its own.</summary>
public sealed class AcpSubagentTests
{
    /// <summary>The call with which an agent has a sub-agent run a script.</summary>
    private static string Task(string script, string more = "", string description = "Count the tests") =>
        $"await call('task', {{description:'{description}', prompt:{JsonSerializer.Serialize($"js{{{script}}}js")}{more}}})";

    private static string[] Said(Conversation chat) =>
        [.. chat.Events<AssistantMessageEvent>().Where(message => message.AgentId is null).Select(message => message.Data.Content)];

    [SkippableFact]
    public async Task WhatASubagentDoesIsToldAsItsOwn()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(), options => options.Tools = new() { Definitions = [Tool(() => "pong", "ping")] });
        Assert.Equal("It says Twelve.", await chat.RunAsync("say('I will ask.'); const report = "
            + Task("think('Hm'); say('Looking.'); await call('ping'); update({sessionUpdate:'usage_update',used:7,size:9}); say('Twelve.')")
            + "; say('It says ' + report)"));

        var started = Assert.Single(chat.Events<SubagentStartedEvent>());
        var call = Assert.Single(chat.Events<ToolExecutionStartEvent>(), tool => tool.Data.ToolName == "task");
        Assert.Equal((call.Data.ToolCallId, "general-purpose", null), (started.Data.ToolCallId, started.Data.AgentName, call.AgentId));
        Assert.Equal(["subagent.started", "assistant.reasoning_delta", "assistant.reasoning", "assistant.message_delta", "assistant.message",
                "tool.execution_start", "tool.execution_complete", "assistant.message_delta", "assistant.usage", "assistant.message", "subagent.completed"],
            chat.Events<SessionEvent>().Where(evt => evt.AgentId == started.AgentId).Select(evt => evt.Type));
        // The chat's own turn, and what it shows of the context, stay the agent's.
        Assert.Equal(["I will ask.", "It says Twelve."], Said(chat));
        Assert.Single(chat.Events<UserMessageEvent>());
        Assert.Empty(chat.Events<SessionUsageInfoEvent>());
        Assert.Single(chat.Events<SessionIdleEvent>());
        Assert.Empty(await chat.Session.ListTasksAsync());
    }

    [SkippableFact]
    public async Task ASubagentHasTheChatsConfigurationAndAPersonaOfItsOwn()
    {
        using var notes = new McpTestServer();
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(connectorHost: TestCopilot.Shared), options =>
        {
            options.Model = "pro";
            options.Inference = new() { ReasoningEffort = "xhigh" };
            options.Tools = new() { Definitions = [Tool(() => "pong", "ping")] };
            options.Mcp = new() { Servers = new Dictionary<string, McpServerConfig> { ["notes"] = new McpHttpServerConfig { Url = notes.Url, Tools = ["*"] } } };
            options.Agents = new()
            {
                Definitions =
                [
                    new() { Name = "Code reviewer", Description = "Finds bugs", Prompt = "REVIEW_PERSONA", Model = "flash" },
                    new() { Name = "Planner", Description = "Plans", Prompt = "PLAN_PERSONA", Model = "gpt-9" },
                    new() { Name = "Reader", Description = "Only reads", Prompt = "READER_PERSONA", Tools = ["read"] }
                ]
            };
        });
        var described = await chat.RunAsync("say((await mcp('tools/list')).tools.find(t => t.name === 'task').description)");
        Assert.Contains("- Code reviewer: Finds bugs", described);
        Assert.DoesNotContain("Reader", described);

        async Task<JsonNode> AskAsync(string more) => JsonNode.Parse(await chat.RunAsync(
            $"say({Task("say(JSON.stringify({instructions:setup._meta.instructions, offered, state, cwd:setup.cwd}))", more)})"))!;
        var plain = await AskAsync("");
        var instructions = (string)plain["instructions"]!;
        Assert.Contains("You are a sub-agent", instructions);
        Assert.DoesNotContain("LUMI_PROMPT", instructions);
        Assert.DoesNotContain("REVIEW_PERSONA", instructions);
        Assert.Equal(TestProfile.Root, (string)plain["cwd"]!);
        Assert.Equal("""{"model":"pro","effort":"xhigh","mode":"ask"}""", plain["state"]!.ToJsonString());
        // It can't hand its work on, and uses the connections the chat has.
        Assert.Equal("""{"lumi":["ping"],"notes":["add","draw"]}""", plain["offered"]!.ToJsonString());
        // Lumi's picker writes a model's id in its own way, a CLI may tell its model only what it is called or the maker's id, and what an agent was
        // written for may not be here.
        foreach (var name in new[] { "agent:local:flash", "Flash", "flash (High)", "maker-flash" })
            Assert.Equal("flash", (string?)(await AskAsync($", model:'{name}'"))["state"]!["model"]);
        Assert.Equal(plain["state"]!.ToJsonString(), (await AskAsync(", agent_type:'Planner'"))["state"]!.ToJsonString());

        var reviewer = await AskAsync(", agent_type:'code-reviewer'");
        Assert.Contains("REVIEW_PERSONA", (string)reviewer["instructions"]!);
        Assert.Equal("""{"model":"flash","effort":"low","mode":"ask"}""", reviewer["state"]!.ToJsonString());
        Assert.Equal("Code reviewer", chat.Events<SubagentStartedEvent>()[^1].Data.AgentName);

        Assert.Equal("failed: There is no agent called \"reader\". Available: general-purpose, Code reviewer, Planner.",
            await chat.RunAsync($"say({Task("say('Read.')", ", agent_type:'reader'")})"));
        Assert.Equal("failed: There is no model called \"gpt-9\". Leave it out to use yours, or take one of these: flash, pro.",
            await chat.RunAsync($"say({Task("say('Read.')", ", model:'gpt-9'")})"));
        Assert.Equal(7, chat.Events<SubagentStartedEvent>().Length);
    }

    [SkippableFact]
    public async Task SubagentsInTheBackgroundWorkSideBySideAndReportWhenTheyAreDone()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        const string background = ", mode:'background'";
        await chat.Session.SendAsync(new()
        {
            Prompt = $"js{{{Task("await sleep(1500); say('Slow is done')", background, "slow")}; {Task("await sleep(300); say('Quick is done')", background, "quick")}; say('Started.')}}js"
        });
        await chat.NextAsync<AssistantIdleEvent>();
        // The user can write again, while the chat still shows what runs.
        Assert.Empty(chat.Events<SessionIdleEvent>());
        var running = (await chat.Session.ListTasksAsync()).Cast<TaskInfoAgent>().ToArray();
        Assert.Equal([("slow", TaskStatus.Running), ("quick", TaskStatus.Running)], running.Select(agent => (agent.Description, agent.Status)));
        Assert.Equal(running.Select(agent => agent.ToolCallId), chat.Events<SubagentStartedEvent>().Select(agent => agent.Data.ToolCallId));

        await chat.NextAsync<SessionIdleEvent>();
        // This agent repeats what it is told.
        var said = Said(chat);
        Assert.Equal(3, said.Length);
        Assert.StartsWith("[Lumi] The agent you started for \"quick\" is done. Its report:\n\nQuick is done\n\nYour agents still at work: 1.", said[1]);
        Assert.Equal("[Lumi] The agent you started for \"slow\" is done. Its report:\n\nSlow is done", said[2]);
        Assert.Single(chat.Events<SessionIdleEvent>());
        Assert.Single(chat.Events<UserMessageEvent>());
        Assert.Equal(3, chat.Events<AssistantTurnStartEvent>().Length);
        Assert.Empty(await chat.Session.ListTasksAsync());
    }

    [SkippableTheory]
    [InlineData("sync")]
    [InlineData("background")]
    public async Task StopEndsSubagents(string mode)
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        await chat.Session.SendAsync(new() { Prompt = $"js{{{Task("say('Waiting.'); await sleep(60000)", $", mode:'{mode}'")}; say('Started.')}}js" });
        await chat.NextAsync<AssistantMessageDeltaEvent>(mode == "sync" ? 1 : 2);
        await chat.Session.AbortAsync();
        Assert.True((await chat.NextAsync<SubagentCompletedEvent>()).Data.Cancelled);
        Assert.True((await chat.NextAsync<SessionIdleEvent>()).Data.Aborted);
        Assert.Empty(await chat.Session.ListTasksAsync());
        // Nothing of it reaches the agent later.
        Assert.Equal("On we go.", await chat.RunAsync("say('On we go.')"));
        Assert.DoesNotContain(Said(chat), words => words.Contains("[Lumi]"));
        Assert.Equal(2, chat.Events<SessionIdleEvent>().Length);
    }

    [SkippableFact]
    public async Task StopReachesASubagentStillReceivingItsPrompt()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service("blocked-subagent"));
        await chat.Session.SendAsync(new()
        {
            Prompt = "js{await call('task',{description:'Read',mode:'background',prompt:'x'.repeat(1<<20)})}js"
        });
        await chat.NextAsync<AssistantIdleEvent>();
        var paused = await chat.NextAsync<AssistantMessageDeltaEvent>();
        Assert.Equal(Assert.Single(chat.Events<SubagentStartedEvent>()).AgentId, paused.AgentId);
        Assert.Equal("Paused.", paused.Data.DeltaContent);

        await chat.Session.AbortAsync();
        Assert.True((await chat.NextAsync<SessionIdleEvent>().WaitAsync(TimeSpan.FromSeconds(5))).Data.Aborted);
        Assert.True(Assert.Single(chat.Events<SubagentCompletedEvent>()).Data.Cancelled);
        Assert.Empty(await chat.Session.ListTasksAsync());
    }

    [SkippableFact]
    public async Task NoSubagentStartsOnceTheChatIsStopped()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        chat.Session.On<ToolExecutionStartEvent>(started => _ = chat.Session.AbortAsync());
        await chat.Session.SendAsync(new() { Prompt = $"js{{{Task("say('Unseen.')", ", mode:'background'")}; say('Started.')}}js" });
        Assert.True((await chat.NextAsync<SessionIdleEvent>()).Data.Aborted);
        Assert.Empty(chat.Events<SubagentStartedEvent>());
        Assert.Empty(await chat.Session.ListTasksAsync());
    }

    [SkippableFact]
    public async Task AnAgentWhoseProcessEndsWhileASubagentWorksStillHearsTheReport()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        await chat.RunAsync($"{Task("await sleep(1000); say('Found it')", ", mode:'background'")}; say('Started.'); setTimeout(() => process.exit(1), 200)");
        Assert.Equal("[Lumi] The agent you started for \"Count the tests\" is done. Its report:\n\nFound it", Said(chat)[^1]);
        Assert.Empty(chat.Events<SessionErrorEvent>());
    }

    [SkippableFact]
    public async Task SubagentsEndWithTheReplyThatFails()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        await chat.RunAsync($"{Task("await sleep(60000)", ", mode:'background'")}; throw Error('over quota')");
        Assert.Equal("over quota", Assert.Single(chat.Events<SessionErrorEvent>()).Data.Message);
        Assert.True(Assert.Single(chat.Events<SubagentCompletedEvent>()).Data.Cancelled);
        // The chat ignores an end the user didn't ask for, so this one mustn't look like that.
        Assert.Null(Assert.Single(chat.Events<SessionIdleEvent>()).Data.Aborted);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASubagentGoesOnWhileItsAgentTakesOnStricterApprovals(bool stopped)
    {
        var strict = 0;
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(strict: () => strict++), PermissionMode.Assisted);
        await chat.Session.SendAsync(new() { Prompt = $"js{{{Task("await sleep(500); say('Now ' + state.mode)", ", mode:'background'")}; say('Started.')}}js" });
        await chat.NextAsync<AssistantIdleEvent>();
        await chat.ApplyAsync(PermissionMode.Manual);
        if (stopped)
            Assert.True(await chat.Session.CancelTaskAsync(Assert.Single(await chat.Session.ListTasksAsync()) is TaskInfoAgent agent ? agent.Id : ""));
        await chat.NextAsync<SessionIdleEvent>();
        Assert.EndsWith(stopped ? "Started." : "\n\nNow ask", Said(chat)[^1]);
        // The agent hears the report in a process that asks about everything. Without one, nothing had to start.
        Assert.Equal(stopped ? 0 : 1, strict);
    }

    [SkippableFact]
    public async Task TheAgentAnswersAndTakesInChangesWhileASubagentWorks()
    {
        using var notes = new McpTestServer();
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(connectorHost: TestCopilot.Shared), options =>
            options.Mcp = new() { Servers = new Dictionary<string, McpServerConfig> { ["notes"] = new McpHttpServerConfig { Url = notes.Url, Tools = ["*"] } } });
        await chat.RunAsync("say(`${setup.method} ${offered.notes ?? ''}`)");
        await chat.Session.SendAsync(new() { Prompt = $"js{{{Task("await sleep(3000); say('Found it')", ", mode:'background'")}; say('Started.')}}js" });
        await chat.NextAsync<AssistantIdleEvent>(2);
        await chat.Session.SetMcpServerEnabledAsync("notes", false);
        await chat.Session.ApplyTurnOptionsAsync(default);
        await chat.Session.SendAsync(new() { Prompt = "js{say(`${setup.method} ${offered.notes ?? ''}`)}js" });
        await chat.NextAsync<AssistantIdleEvent>(3);
        Assert.Equal(["session/new add,draw", "Started.", "session/resume "], Said(chat));
        Assert.Single(await chat.Session.ListTasksAsync());

        await chat.NextAsync<SessionIdleEvent>(2);
        Assert.Equal("[Lumi] The agent you started for \"Count the tests\" is done. Its report:\n\nFound it", Said(chat)[^1]);
    }

    [SkippableFact]
    public async Task OneSubagentCanBeStoppedAndTheAgentHearsOfIt()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        chat.Session.On<SubagentStartedEvent>(started => _ = chat.Session.CancelTaskAsync(started.AgentId!));
        Assert.Equal("failed: The user stopped this agent.", await chat.RunAsync($"say({Task("await sleep(60000)")})"));
        Assert.True(Assert.Single(chat.Events<SubagentCompletedEvent>()).Data.Cancelled);
        Assert.False(await chat.Session.CancelTaskAsync("gone"));
    }

    [SkippableFact]
    public async Task ASubagentFollowsTheChatsApprovals()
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
        Assert.Equal("ok", await chat.RunAsync($"say({Task(build)})"));
        Assert.Equal(Assert.Single(chat.Events<SubagentStartedEvent>()).AgentId, Assert.Single(chat.Events<PermissionRequestedEvent>()).AgentId);
        // What was allowed for the chat holds for all who work in it.
        Assert.Equal("ok", await chat.RunAsync(build));
        Assert.Single(chat.Events<PermissionRequestedEvent>());

        // And so does a mode the user picks while it works.
        await chat.ApplyAsync(PermissionMode.Assisted);
        chat.Session.On<ToolExecutionStartEvent>(tool =>
        {
            if (tool is { AgentId: not null, Data.ToolName: "acp:look" })
                _ = chat.ApplyAsync(PermissionMode.Manual);
        });
        Assert.Equal("review,ask", await chat.RunAsync($"say({Task("""
            const before = state.mode; update({sessionUpdate:'tool_call',status:'in_progress',toolCallId:'l',name:'look',rawInput:{}});
            while (state.mode === before) await sleep(20); say([before, state.mode].join())
            """)})"));
    }

    [SkippableFact]
    public async Task ASubagentThatFailsSaysWhy()
    {
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service());
        Assert.Equal("failed: no luck", await chat.RunAsync($"say({Task("throw Error('no luck')")})"));
        Assert.Equal("no luck", Assert.Single(chat.Events<SubagentFailedEvent>()).Data.Error);
        Assert.Empty(chat.Events<SessionErrorEvent>());

        await chat.RunAsync($"{Task("throw Error('no luck')", ", mode:'background'", "Try")}; say('Started.')");
        Assert.Contains("[Lumi] The agent you started for \"Try\" failed: no luck", Said(chat));
        Assert.Equal("Half\n\n(It was cut short: max_tokens.)", await chat.RunAsync($"say({Task("say('Half'); return {stopReason:'max_tokens'}")})"));
    }
}
