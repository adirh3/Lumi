using System.Text.Json.Nodes;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Capabilities;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Xunit;
using static Lumi.Tests.AcpSessionTests;

namespace Lumi.Tests;

/// <summary>Connectors that Lumi's own runtime opens and lends to an ACP agent.</summary>
public sealed class AcpConnectorTests
{
    private static McpHttpServerConfig At(McpTestServer server, params string[] tools) => new() { Url = server.Url, Tools = tools is [] ? ["*"] : tools };

    // A sign-in would stay in the computer's own credential store, for whichever test gets the same port later.
    private static Task<Conversation> OpenAsync(IAgentService host, Dictionary<string, McpServerConfig> connectors, string? behavior = null) =>
        Conversation.OpenAsync(AcpPeer.Service(behavior, connectorHost: host),
            options => options.Mcp = new() { Servers = connectors, OauthTokenStorage = McpOAuthTokenStorageMode.InMemory });

    /// <summary>A connector as the user added it in Lumi, or as Copilot's runtime discovered it.</summary>
    private static SessionServers Notes(McpTestServer server, bool isDiscovered)
    {
        var servers = new SessionServers { ["notes"] = At(server) };
        if (isDiscovered)
            servers.Definitions["notes"] = $$"""{"type":"http","url":"{{server.Url}}","tools":["*"]}""";
        return servers;
    }

    private const string Offered = "say(`${setup.method} ${setup.sessionId ?? ''} ${offered.notes ?? ''}`)";

    /// <summary>Sends as the chat does: the session gets ready for a turn first.</summary>
    private static async Task<string> SendAsync(Conversation chat, string script)
    {
        await chat.Session.ApplyTurnOptionsAsync(default);
        return await chat.RunAsync(script);
    }

    private static async Task<McpServerStatus> StatusAsync(Conversation chat, string name) =>
        (await chat.Session.ListMcpServersAsync(default)).Servers.Single(server => server.Name == name).Status;

    [SkippableFact]
    public async Task AnAgentBorrowsTheToolsAndNeverTheKeys()
    {
        using var notes = new McpTestServer();
        using var limited = new McpTestServer();
        await using var chat = await OpenAsync(TestCopilot.Shared, new()
        {
            ["notes"] = new McpHttpServerConfig { Url = notes.Url, Tools = ["*"], Headers = new Dictionary<string, string> { ["X-Key"] = "PRIVATE_KEY" } },
            ["limited"] = At(limited, "add"),
            ["Lumi"] = At(limited),
            ["broken"] = new McpStdioServerConfig { Command = "no-such-server", Args = [], Env = new Dictionary<string, string> { ["TOKEN"] = "PRIVATE_TOKEN" }, Tools = ["*"] }
        });

        var seen = JsonNode.Parse(await SendAsync(chat, "say(JSON.stringify({setup, offered, listed: (await mcp('tools/list',{},'limited')).tools}))"))!;
        var given = seen["setup"]!["mcpServers"]!;
        // A CLI can keep what it hears of a connector for its other chats, so it isn't told of one that has no tools now.
        Assert.Equal(["lumi", "notes", "limited"], given.AsArray().Select(server => (string)server!["name"]!));
        Assert.DoesNotContain("PRIVATE", given.ToJsonString());
        Assert.DoesNotContain(new Uri(notes.Url).Authority, given.ToJsonString());
        Assert.Equal(["add", "draw"], seen["offered"]!["notes"]!.AsArray().Select(tool => (string)tool!));
        Assert.Equal("""["add"]""", seen["offered"]!["limited"]!.ToJsonString());

        var listed = Assert.Single(seen["listed"]!.AsArray())!;
        Assert.Equal("""{"readOnlyHint":true}""", listed["annotations"]!.ToJsonString());
        // The agent's model may say what a call is for, but the connector doesn't know that argument.
        Assert.Equal(["a", "b", "note"], listed["inputSchema"]!["properties"]!.AsObject().Select(argument => argument.Key));
        Assert.Equal((McpServerStatus.Connected, McpServerStatus.Failed), (await StatusAsync(chat, "limited"), await StatusAsync(chat, "broken")));

        Assert.Equal("5 image", await SendAsync(chat, "say(await call('add',{a:2,b:3,note:'Add them'},'notes') + ' ' + await call('draw',{},'notes'))"));
        Assert.Equal(["""add {"a":2,"b":3}""", "draw {}"], notes.Calls);
        // Its own title says more than the agent's, and without one the chat goes by its name.
        Assert.Equal([("notes-add", "notes", "add", "Add numbers"), ("notes-draw", "notes", "draw", null)],
            chat.Events<ToolExecutionStartEvent>().Select(tool => (tool.Data.ToolName, tool.Data.McpServerName!, tool.Data.McpToolName!, tool.Data.ToolTitle)));
        // Whatever the agent knows of it, a tool the user switched off isn't run.
        Assert.StartsWith("failed: ", await SendAsync(chat, "say(await call('draw',{},'limited'))"));
        Assert.Empty(limited.Calls);
    }

    [SkippableFact]
    public async Task AConnectorCallNeedsOneDecisionEvenWhenTheAgentDoesNotAsk()
    {
        using var notes = new McpTestServer();
        await using var chat = await Conversation.OpenAsync(AcpPeer.Service(connectorHost: TestCopilot.Shared), options =>
        {
            options.Mcp = new() { Servers = Notes(notes, false) };
            options.Permissions.OnRequest = AskAPerson;
        });
        await chat.ApplyAsync(PermissionMode.Manual);
        chat.Session.On<PermissionRequestedEvent>(request => _ = chat.DecideAsync(request, PermissionDecision.ApproveOnce()));
        const string direct = "const result = await mcp('tools/call',{name:'draw',arguments:{}},'notes'); say(result.isError?'denied':'ran')";
        Assert.Equal("ran", await SendAsync(chat, direct));
        Assert.Single(chat.Events<PermissionRequestedEvent>());
        Assert.Equal("image", await SendAsync(chat, "say(await call('draw',{},'notes'))"));
        Assert.Equal(2, chat.Events<PermissionRequestedEvent>().Length);
        await chat.ApplyAsync(PermissionMode.AllowAll, new PermissionRule { Kind = "notes", Argument = "draw" });
        Assert.Equal("denied", await SendAsync(chat, direct));
        Assert.Equal(["draw {}", "draw {}"], notes.Calls);
    }

    [SkippableFact]
    public async Task AConnectorJoinsTheConversationOnceTheUserSignedIn()
    {
        using var notes = new McpTestServer(isOpen: false);
        await using var copilot = new CopilotService();
        await using var chat = await OpenAsync(copilot, new() { ["notes"] = At(notes) });
        Assert.Equal("session/new  ", await SendAsync(chat, Offered));
        Assert.Equal(McpServerStatus.NeedsAuth, await StatusAsync(chat, "notes"));

        using var browser = new HttpClient();
        copilot.OpenSignInPage = page => _ = browser.GetAsync(page);
        Assert.NotEmpty(await chat.Session.StartMcpOAuthLoginAsync("notes", static () => { }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (chat.Events<SessionMcpServerStatusChangedEvent>().LastOrDefault()?.Data.Status != McpServerStatus.Connected)
            await Task.Delay(20, timeout.Token);

        // The same conversation goes on, with the model and effort it had.
        await chat.Session.SetModelAsync("pro", new() { ReasoningEffort = "xhigh" });
        Assert.Equal("session/resume original add,draw", await SendAsync(chat, Offered));
        Assert.Equal("pro xhigh ask 9", await SendAsync(chat, "say(`${state.model} ${state.effort} ${state.mode} ${await call('add',{a:4,b:5},'notes')}`)"));
    }

    [SkippableTheory]
    [InlineData(null, "session/resume", false)]
    [InlineData(null, "session/resume", true)]
    [InlineData("load-only", "session/load", false)]
    public async Task AConnectorSwitchedOffIsGoneWithTheNextMessageAndComesBack(string? behavior, string opens, bool isDiscovered)
    {
        using var notes = new McpTestServer();
        await using var chat = await OpenAsync(TestCopilot.Shared, Notes(notes, isDiscovered), behavior);
        Assert.Equal("session/new  add,draw", await SendAsync(chat, Offered));

        await chat.Session.SetMcpServerEnabledAsync("notes", false);
        Assert.Equal($"{opens} original ", await SendAsync(chat, Offered));
        await chat.Session.SetMcpServerEnabledAsync("notes", true);
        Assert.Equal($"{opens} original add,draw", await SendAsync(chat, Offered));
        // An agent that repeats the conversation then isn't saying it again.
        Assert.Equal(3, chat.Events<AssistantTurnStartEvent>().Length);
        // Nothing changed since, so the agent isn't started again.
        await chat.RunAsync("state.kept = true; say('Noted.')");
        Assert.Equal("true", await SendAsync(chat, "say(String(state.kept))"));

        // The chat gives another connector to a new session.
        await Assert.ThrowsAsync<NotSupportedException>(() => chat.Session.SetMcpServerEnabledAsync("other", true));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMessageWaitsForASlowConnectorUnlessTheUserSkipsIt(bool isDiscovered)
    {
        var ready = new TaskCompletionSource();
        using var notes = new McpTestServer { Ready = ready.Task };
        await using var chat = await OpenAsync(TestCopilot.Shared, Notes(notes, isDiscovered));
        var sending = SendAsync(chat, Offered);
        Assert.NotEqual(sending, await Task.WhenAny(sending, Task.Delay(300)));
        var skipping = chat.Session.SetMcpServerEnabledAsync("notes", false);
        Assert.True(await chat.Session.MoveMcpLoadingToBackgroundAsync(default));
        Assert.Equal("session/new  ", await sending);

        ready.SetResult();
        await skipping;
        await chat.Session.SetMcpServerEnabledAsync("notes", true);
        Assert.Equal("session/resume original add,draw", await SendAsync(chat, Offered));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectorsOutliveARestartOfTheirRuntime(bool isDiscovered)
    {
        using var notes = new McpTestServer();
        await using var copilot = new CopilotService();
        await using var chat = await OpenAsync(copilot, Notes(notes, isDiscovered));
        Assert.Equal("5", await SendAsync(chat, "state.kept = true; say(await call('add',{a:2,b:3},'notes'))"));
        await copilot.ForceReconnectAsync();
        Assert.Equal("true 7", await SendAsync(chat, "say(`${state.kept} ${await call('add',{a:3,b:4},'notes')}`)"));

        // One the user switched off stays off.
        await chat.Session.SetMcpServerEnabledAsync("notes", false);
        await copilot.ForceReconnectAsync();
        Assert.Equal("session/resume original ", await SendAsync(chat, Offered));
        Assert.Equal(McpServerStatus.Disabled, await StatusAsync(chat, "notes"));
        await chat.Session.SetMcpServerEnabledAsync("notes", true);
        Assert.Equal("session/resume original add,draw", await SendAsync(chat, Offered));

        // They don't outlive their chat.
        await chat.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => chat.Session.ListMcpServersAsync(default));
    }

    [SkippableFact]
    public async Task WithoutTheUsersGitHubAccountOnlyGitHubsConnectorIsMissing()
    {
        using var notes = new McpTestServer();
        await using var copilot = new CopilotService();
        copilot.SetSettingsProvider(static () => new() { CopilotPrimaryAccount = new("https://github.com:signed-out", "signed-out", "https://github.com") });
        await using var chat = await OpenAsync(copilot, new()
        {
            ["GitHub"] = new McpHttpServerConfig { Url = "https://api.githubcopilot.com/mcp/", Tools = ["*"] }, ["notes"] = At(notes)
        });
        Assert.Equal("session/new  add,draw", await SendAsync(chat, Offered));
        Assert.Equal((McpServerStatus.Failed, McpServerStatus.Connected), (await StatusAsync(chat, "GitHub"), await StatusAsync(chat, "notes")));
    }

    [SkippableFact]
    public async Task OnesTheRuntimeDiscoversAreOpenedFromItsOwnDefinition()
    {
        using var notes = new McpTestServer(isOpen: false);
        var home = Directory.CreateDirectory(Path.Combine(TestProfile.Root, "home-" + Guid.NewGuid().ToString("N"))).FullName;
        using (var free = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            free.Start();
            var port = ((System.Net.IPEndPoint)free.LocalEndpoint).Port;
            const string where = """
                require('node:readline').createInterface({input:process.stdin}).on('line', line => { const {id, method} = JSON.parse(line); if(id === undefined) return;
                  const result = method === 'initialize' ? {protocolVersion:'2025-06-18',capabilities:{tools:{}},serverInfo:{name:'where',version:'1'}}
                    : method === 'tools/list' ? {tools:[{name:'where',inputSchema:{type:'object',properties:{}}}]} : {content:[{type:'text',text:process.cwd() + ' ' + process.env.TEAM}]};
                  console.log(JSON.stringify({jsonrpc:'2.0',id,result})); });
                """;
            File.WriteAllText(Path.Combine(home, "mcp-config.json"), new JsonObject
            {
                ["mcpServers"] = new JsonObject
                {
                    // Its sign-in only returns to one port, as Slack's does. The SDK's types have no place for that.
                    ["Team notes"] = JsonNode.Parse($$"""{"type":"http","url":"{{notes.Url}}","oauthClientId":"team-client","oauthPublicClient":true,"auth":{"redirectPort":{{port}}},"tools":["add"]}"""),
                    ["local"] = new JsonObject
                    {
                        ["command"] = AcpPeer.Node, ["args"] = new JsonArray("-e", where), ["cwd"] = home, ["env"] = new JsonObject { ["TEAM"] = "${NO_SUCH_TEAM:-blue}" }, ["tools"] = new JsonArray("*")
                    },
                    ["broken"] = JsonNode.Parse("""{"command":"no-such-server","args":[],"tools":["*"]}"""),
                    ["off"] = JsonNode.Parse("""{"command":"no-such-server","args":[],"tools":["*"]}""")
                }
            }.ToJsonString());
        }

        var runtime = RuntimeConnection.ForSpawnedStdio(TestCopilot.BundledRuntimePath);
        runtime.BaseDirectory = home;
        await using var client = new CopilotClient(new() { Mode = CopilotClientMode.CodingAgent, Runtime = runtime, GitHub = new() { UseLoggedInUser = false } });
        await client.StartAsync();
        var query = new CapabilityQuery([home]);
        async Task<CapabilityDescriptor[]> DiscoverAsync() => [.. (await new CopilotSdkCapabilityProvider(() => client).LoadAsync(query, default)).Capabilities
            .Where(static capability => capability.Kind == CapabilityKind.McpServer)];
        var found = await DiscoverAsync();
        // The Connectors page keeps what it shows as long as nothing changed.
        Assert.Equal(found, await DiscoverAsync());
        var chosen = new Chat { ActiveMcpServerNames = ["Team notes", "local", "broken"], HasExplicitMcpServerSelection = true };
        McpSessionPlan Plan(bool runtimeDiscovers) => McpSessionPlanner.Build(
            new AppData(), home, new(query, found, isComplete: true), chosen, null, null, runtimeDiscovers: runtimeDiscovers);
        using var forCopilot = Plan(runtimeDiscovers: true);
        Assert.DoesNotContain("local", forCopilot.Servers.Keys);

        using var plan = Plan(runtimeDiscovers: false);
        await using var copilot = new CopilotService();
        await using var chat = await OpenAsync(copilot, plan.Servers);
        Assert.Equal($"{home} blue", await SendAsync(chat, "say(await call('where',{},'local'))"));
        Assert.Equal(["broken", "local", "Team_notes"], (await chat.Session.ListMcpServersAsync(default)).Servers.Select(server => server.Name).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(McpServerStatus.NeedsAuth, await StatusAsync(chat, "Team_notes"));
        var failed = (await chat.Session.ListMcpServersAsync(default)).Servers.Single(server => server.Name == "broken");
        Assert.Equal(McpServerStatus.Failed, failed.Status);
        Assert.Contains("no-such-server", failed.Error);
        // Trying it again holds nothing up.
        await chat.Session.SetMcpServerEnabledAsync("broken", false);
        await chat.Session.SetMcpServerEnabledAsync("broken", true);
        Assert.Equal("Fine.", await SendAsync(chat, "say('Fine.')").WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(McpServerStatus.Failed, await StatusAsync(chat, "broken"));

        using var browser = new HttpClient();
        string? page = null;
        copilot.OpenSignInPage = url => _ = browser.GetAsync(page = url);
        await chat.Session.StartMcpOAuthLoginAsync("Team_notes", static () => { });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (await StatusAsync(chat, "Team_notes") != McpServerStatus.Connected)
            await Task.Delay(50, timeout.Token);
        Assert.Contains("client_id=team-client", page);
        Assert.Contains($"\"redirectPort\":{new Uri(System.Web.HttpUtility.ParseQueryString(new Uri(page!).Query)["redirect_uri"]!).Port}", found.Single(server => server.Name == "Team notes").McpConfiguration);
        Assert.Equal("add", await SendAsync(chat, "say(String(offered.Team_notes))"));
    }

    [Fact]
    public void CopilotsOwnGitHubServerIsNotOneOfTheUsersConnectors()
    {
        // The runtime lists it for a signed-in user, once it is asked how it starts them.
        Assert.Null(CopilotSdkCapabilityProvider.Describe(new() { Name = "github-mcp-server", Source = McpServerSource.Builtin, Enabled = true }, "C:\\repo"));
        Assert.Equal("notes", CopilotSdkCapabilityProvider.Describe(new() { Name = "notes", Source = McpServerSource.User, Enabled = true }, "C:\\repo")!.Name);
    }

    [Fact]
    public async Task NothingStaysOfTheSessionThatHoldsThem()
    {
        using var notes = new McpTestServer();
        await using var copilot = new CopilotService();
        IAgentService host = copilot;
        var connectors = new SessionMcpOptions { Servers = new Dictionary<string, McpServerConfig> { ["notes"] = At(notes) } };
        // Those its runtime has open.
        string[] Sessions() => Directory.GetFiles(Path.Combine(DataStore.CopilotConfigDir, "session-state"), $"inuse.{copilot.RuntimeProcessId}.lock", SearchOption.AllDirectories);

        var session = await host.OpenConnectorsAsync(connectors, TestProfile.Root, default);
        Assert.Equal(McpServerStatus.Connected, Assert.Single((await session.ListMcpServersAsync(default)).Servers).Status);
        var folder = Path.GetDirectoryName(Assert.Single(Sessions()));
        await session.DisposeAsync();
        Assert.False(Directory.Exists(folder));

        // Nor of one that is still opening when the user stops.
        using var stopped = new CancellationTokenSource();
        var opening = host.OpenConnectorsAsync(connectors, TestProfile.Root, stopped.Token);
        stopped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        // Once a later one has come and gone, it would be there.
        await (await host.OpenConnectorsAsync(connectors, TestProfile.Root, default)).DisposeAsync();
        Assert.Empty(Sessions());
    }
}
