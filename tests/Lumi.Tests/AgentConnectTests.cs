using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Acp;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

/// <summary>Connecting an agent that chats can run on with an account of its own.</summary>
[Collection("Headless UI")]
public sealed class AgentConnectTests
{
    // Asks for a sign-in, which lasts beyond its process and its version.
    private const string Agent = """
        const fs = require('node:fs'), flag = require('node:path').join(__dirname, '..', 'signed-in');
        const out = message => console.log(JSON.stringify({jsonrpc:'2.0',...message}));
        let model = 'big';
        const configOptions = () => [{id:'model',category:'model',type:'select',currentValue:model,options:[{value:'big',name:'Big'},{value:'small',name:'Small'}]}];
        require('node:readline').createInterface({input:process.stdin}).on('line', line => {
          const {id,method,params} = JSON.parse(line), signedIn = fs.existsSync(flag);
          if(method==='initialize') out({id,result:{protocolVersion:1,agentCapabilities:{mcpCapabilities:{http:true},...(fs.existsSync(flag+'-quiet')?{}:{auth:{logout:{},status:{}}})},
            authMethods:[{id:'page',name:'Continue with Maker',description:'Use your plan '},{id:'key',type:'env_var',name:'Key'},{id:'console',type:'terminal',name:'Console',args:['login']}]}});
          if(method==='auth/status') out({id,result:signedIn?{state:'authenticated',accounts:[{label:'Max plan',email:'ada@example.test'}]}:{state:'unauthenticated'}});
          if(method==='authenticate') { fs.writeFileSync(flag,''); out({id,result:{}}); }
          if(method==='logout') { fs.rmSync(flag); out({id,result:{}}); }
          if(method==='session/new') out(signedIn?{id,result:{sessionId:'s',configOptions:configOptions()}}:{id,error:{code:-32000,message:'sign in'}});
          if(method==='session/set_config_option') { model=params.value; out({id,result:{configOptions:configOptions()}}); }
        });
        """;

    /// <summary>The registry, with one agent to download, and the download.</summary>
    private sealed class Registry : HttpMessageHandler
    {
        private readonly byte[] _archive;
        public string Version { get; set; } = "1.0.0";
        public string? Checksum { get; set; }
        public string Id { get; } = "test-" + Guid.NewGuid().ToString("N")[..8];

        public Registry()
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                void Add(string name, string text)
                {
                    using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                    writer.Write(text);
                }
                Add("agent.cjs", Agent);
                Add("bin/agent.cmd", $"@\"{AcpPeer.Node}\" \"%~dp0..\\agent.cjs\" %*\r\n");
                Add("bin/agent.sh", $"#!/bin/sh\nexec \"{AcpPeer.Node}\" \"$(dirname \"$0\")/../agent.cjs\" \"$@\"\n");
            }
            _archive = stream.ToArray();
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".zip", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_archive) });
            var files = new JsonObject
            {
                ["archive"] = "https://maker.test/agent.zip", ["cmd"] = OperatingSystem.IsWindows() ? "./bin/agent.cmd" : "./bin/agent.sh",
                ["sha256"] = Checksum ?? Convert.ToHexStringLower(SHA256.HashData(_archive))
            };
            var platforms = new JsonObject();
            foreach (var platform in new[] { "windows-x86_64", "windows-aarch64", "darwin-x86_64", "darwin-aarch64", "linux-x86_64", "linux-aarch64" })
                platforms[platform] = files.DeepClone();
            var registry = new JsonObject
            {
                ["agents"] = new JsonArray(
                    new JsonObject
                    {
                        ["id"] = Id, ["name"] = "Test Agent", ["description"] = "Made for tests", ["version"] = Version, ["license_url"] = "https://maker.test/terms",
                        ["distribution"] = new JsonObject { ["binary"] = platforms }
                    },
                    new JsonObject { ["id"] = "needy", ["name"] = "Needy", ["version"] = "1", ["distribution"] = new JsonObject { ["uvx"] = new JsonObject { ["package"] = "needy" } } })
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(registry.ToJsonString()) });
        }
    }

    private static async Task WithConnectAsync(Func<AgentConnectViewModel, Registry, DataStore, AgentRuntimeRegistry, Task> exercise, bool hasDefault = true)
    {
        var registry = new Registry();
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var store = new DataStore(new AppData());
            var agents = new AgentRuntimeRegistry(null, store.Data.Settings);
            using var connect = new AgentConnectViewModel(store, agents, new AgentCatalog(new HttpClient(registry)))
            {
                SetDefault = model => store.Data.Settings.DefaultAgentModel = model, HasUsableDefault = () => hasDefault
            };
            await exercise(connect, registry, store, agents);
        }, CancellationToken.None);
    }

    private static string FolderOf(Registry registry) => Path.Combine(DataStore.AppDirectory, "agents", registry.Id);
    private static IEnumerable<string?> VersionsOf(Registry registry) => Directory.GetDirectories(FolderOf(registry)).Select(Path.GetFileName);

    private static async Task ConnectAsync(AgentConnectViewModel connect, Registry registry)
    {
        await connect.LoadOffersAsync();
        connect.Open(registry.Id);
        await connect.ConnectCommand.ExecuteAsync(null);
        Assert.Equal(("", AgentStage.SignIn), (connect.Error, connect.Stage));
        await connect.Methods[0].SignInCommand.ExecuteAsync(null);
        Assert.Equal(("", AgentStage.Ready), (connect.Error, connect.Stage));
    }

    private static async Task WaitFor(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!ready())
            await Task.Delay(20, timeout.Token);
    }

    [SkippableFact]
    public Task AnAgentIsDownloadedSignedInToAndThenChatsCanRunOnIt() => WithConnectAsync(async (connect, registry, store, agents) =>
    {
        Assert.Equal(["Claude", "Gemini", "Grok Build (Cursor)"], connect.Rows.Select(row => row.Name));
        await connect.LoadOffersAsync();
        connect.Open(registry.Id);
        Assert.Equal((AgentStage.Offer, "Test Agent", "Made for tests", true, null), (connect.Stage, connect.Name, connect.About, connect.HasTerms, connect.Obstacle));
        await connect.ConnectCommand.ExecuteAsync(null);

        // The one for a key in the environment is nothing the user can do here. Until someone is signed in nothing is kept.
        Assert.Equal(("", AgentStage.SignIn, true, false), (connect.Error, connect.Stage, connect.CanGoBack, connect.CanRemove));
        Assert.Equal([("Continue with Maker", "Use your plan", true), ("Console", "", false)], connect.Methods.Select(method => (method.Name, method.Description, method.IsFirst)));
        Assert.Empty(store.Data.Settings.Agents);
        await connect.Methods[0].SignInCommand.ExecuteAsync(null);

        Assert.Equal(("", AgentStage.Ready, true, "ada@example.test · Max plan"), (connect.Error, connect.Stage, connect.IsNew, connect.AccountText));
        var connection = Assert.Single(store.Data.Settings.Agents);
        Assert.Equal((registry.Id, "Test Agent", "1.0.0"), (connection.Id, connection.Name, connection.Version));
        Assert.StartsWith(FolderOf(registry), connection.Command);
        Assert.Equal([$"agent:{registry.Id}:big", $"agent:{registry.Id}:small"], Assert.Single(agents.Available).DraftSelections());
        Assert.Contains(connect.Rows, row => row is { Name: "Test Agent", IsConnected: true, IsDefault: false });
        Assert.Null(store.Data.Settings.DefaultAgentModel);

        connect.StartsNewChats = true;
        Assert.Equal($"agent:{registry.Id}:big", store.Data.Settings.NewChatModel);
        await connect.SignOutCommand.ExecuteAsync(null);
        Assert.Equal((AgentStage.SignIn, true), (connect.Stage, connect.CanRemove));
    });

    private sealed class GrokFeed : HttpMessageHandler
    {
        public string Version { get; set; } = "2.0.31";
        public string Digest { get; set; } = new('0', 64);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var marker = OperatingSystem.IsWindows() ? "latest-windows" : "latest";
            var body = request.RequestUri.Host == "cdn.agentclientprotocol.com"
                ? """{"agents":[{"id":"grok-build","name":"Grok Build","version":"1.0.124"},{"id":"cursor","name":"Cursor"}]}"""
                : path == $"/cli/unified/{marker}" ? Version
                : path.EndsWith(".sha256", StringComparison.Ordinal) ? $"{Digest}  {Path.GetFileNameWithoutExtension(path)}\n"
                : "not the published binary";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task GrokAndCursorShareOnePlanOfferWithoutTakingOverOlderChats()
    {
        using var http = new HttpClient(new GrokFeed());
        var store = new DataStore(new AppData());
        using var connect = new AgentConnectViewModel(store, new AgentRuntimeRegistry(null), new AgentCatalog(http));
        await connect.LoadOffersAsync();
        var offer = Assert.Single(connect.Profiles(isSearching: true), profile => profile.Name.Contains("Grok") || profile.Name.Contains("Cursor"));
        Assert.Equal("agent:grok", offer.Id);
        Assert.Contains("plan", offer.Description);
        try
        {
            Loc.Load("he");
            var localized = Assert.Single(connect.Profiles(isSearching: false), profile => profile.Id == offer.Id);
            Assert.Equal(offer.Name, localized.Name);
            Assert.Contains("מינוי", localized.Description);
        }
        finally
        {
            Loc.Load("en");
        }

        store.Data.Chats.Add(new Chat { AgentRuntimeId = "cursor", AgentSessionId = "earlier" });
        await connect.LoadOffersAsync(again: true);
        Assert.Contains(connect.Profiles(isSearching: true), profile => profile.Id == "agent:cursor");
    }

    [Fact]
    public async Task GrokRejectsTheWrongBinaryAndDoesNotSaveAnAccount()
    {
        using var http = new HttpClient(new GrokFeed());
        var store = new DataStore(new AppData());
        var agents = new AgentRuntimeRegistry(null);
        using var connect = new AgentConnectViewModel(store, agents, new AgentCatalog(http));
        connect.Open(AgentCatalog.Grok);
        await connect.ConnectCommand.ExecuteAsync(null);
        Assert.Equal((Loc.Get("AgentConnect_WrongChecksum"), AgentStage.Offer), (connect.Error, connect.Stage));
        Assert.Empty(store.Data.Settings.Agents);
        Assert.Empty(agents.Available);
    }

    [Fact]
    public async Task GrokUsesOnlyAUnifiedReleaseWithAPublishedChecksum()
    {
        var feed = new GrokFeed();
        using var http = new HttpClient(feed);
        var catalog = new AgentCatalog(http);
        var offer = await catalog.ReadGrokAsync(default);
        var platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64
            ? "aarch64" : "x86_64";
        var suffix = OperatingSystem.IsWindows() ? ".exe" : "";
        Assert.Equal($"https://x.ai/cli/unified/agent-host-2.0.31-{platform}-{arch}{suffix}", offer.Package!.Archive!.AbsoluteUri);
        Assert.Equal(feed.Digest, offer.Package.Checksum);
        feed.Digest = "";
        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.ReadGrokAsync(default));
        feed.Version = "1.0.124";
        feed.Digest = new('a', 64);
        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.ReadGrokAsync(default));
    }

    [SkippableFact]
    public Task SomeoneWithNothingElseStartsNewChatsOnIt() => WithConnectAsync(async (connect, registry, store, agents) =>
    {
        await ConnectAsync(connect, registry);
        Assert.True(connect.StartsNewChats);
        Assert.Equal($"agent:{registry.Id}:big", store.Data.Settings.NewChatModel);

        // It is there again the next time Lumi starts, which doesn't read the registry for it.
        var next = new AgentRuntimeRegistry(null, store.Data.Settings);
        Assert.Equal(registry.Id, Assert.Single(next.Available).Id);
        using var later = new AgentConnectViewModel(store, next, new AgentCatalog(new HttpClient(registry)));
        Assert.Equal(Loc.Get("AgentConnect_Method"), later.Rows.Single(row => row.Name == "Test Agent").Caption);

        await connect.RemoveCommand.ExecuteAsync(null);
        Assert.Empty(store.Data.Settings.Agents);
        Assert.Equal("", store.Data.Settings.NewChatModel);
        Assert.Empty(agents.Available);
        Assert.Equal(Loc.Get("AgentRuntime_NotConnected", "Test Agent"), agents.ForId(registry.Id).UnavailableMessage);
        // A chat may still finish on it. What it leaves goes when Lumi starts again.
        Assert.Equal(["1.0.0"], VersionsOf(registry));
        AgentCatalog.DeleteUnused([.. store.Data.Settings.Agents]);
        Assert.Empty(VersionsOf(registry));
    }, hasDefault: false);

    [SkippableFact]
    public Task AnAgentAloneIsEnoughForTheWelcomeTour() => WithConnectAsync(async (connect, registry, store, _) =>
    {
        using var accounts = new EasyConnectViewModel(store, TestCopilot.Shared, new FakeSecureKeyStore(), () => { }) { Agents = connect };
        var tour = new OnboardingViewModel(store, TestCopilot.Shared) { EasyConnect = accounts, UserName = "Ada", Pacing = TimeSpan.Zero };
        for (var step = 0; step < 3; step++)
            await tour.ContinueCommand.ExecuteAsync(null);
        Assert.Equal((OnboardingStep.Connect, Loc.Onboarding_ConnectMissing), (tour.Step, tour.ConnectStatus));
        await ConnectAsync(connect, registry);

        // A generic chat agent doesn't promise isolated helpers.
        Assert.Equal((true, false, Loc.Onboarding_ConnectReady), (tour.CanChat, tour.CanLearn, tour.ConnectStatus));
        await tour.ContinueCommand.ExecuteAsync(null);
        tour.SecondaryCommand.Execute(null);
        tour.SecondaryCommand.Execute(null);
        Assert.Equal((OnboardingStep.Ready, Loc.Onboarding_ReadyAiReady, true), (tour.Step, tour.AiStatus, tour.HasStarters));
        Assert.Equal($"agent:{registry.Id}:big", store.Data.Settings.NewChatModel);
    });

    [SkippableFact]
    public Task ANewerVersionReplacesTheOneThatIsConnected() => WithConnectAsync(async (connect, registry, store, agents) =>
    {
        await ConnectAsync(connect, registry);
        var before = Assert.Single(agents.Available);
        Assert.Null(connect.Update);
        connect.Close();

        registry.Version = "1.1.0";
        connect.Open(registry.Id);
        await WaitFor(() => connect.CanSignOut && connect.Update is not null);
        Assert.Equal(Loc.Get("AgentConnect_Update", "1.1.0"), connect.Update);
        await connect.ConnectCommand.ExecuteAsync(null);
        Assert.Equal(("", AgentStage.Ready, false, "1.1.0"), (connect.Error, connect.Stage, connect.IsNew, connect.Version));
        Assert.Equal("1.1.0", Assert.Single(store.Data.Settings.Agents).Version);
        Assert.NotSame(before.Service, Assert.Single(agents.Available).Service);
        AgentCatalog.DeleteUnused([.. store.Data.Settings.Agents]);
        Assert.Equal(["1.1.0"], VersionsOf(registry));
    });

    [SkippableFact]
    public Task SomeoneWhoseSignInRanOutCanSignInAgainThoughTheAgentDoesNotTell() => WithConnectAsync(async (connect, registry, store, _) =>
    {
        await ConnectAsync(connect, registry);
        connect.Close();
        await File.WriteAllTextAsync(Path.Combine(FolderOf(registry), "signed-in-quiet"), "");
        connect.Open(registry.Id);
        await WaitFor(() => connect.AccountName is not null);
        Assert.Equal((AgentStage.Ready, Loc.Get("AgentConnect_SignedIn")), (connect.Stage, connect.AccountText));
        connect.Close();

        File.Delete(Path.Combine(FolderOf(registry), "signed-in"));
        connect.Open(registry.Id);
        await WaitFor(() => connect.Stage == AgentStage.SignIn);
        await connect.Methods[0].SignInCommand.ExecuteAsync(null);
        Assert.Equal(("", AgentStage.Ready, false), (connect.Error, connect.Stage, connect.IsNew));
    });

    [SkippableFact]
    public Task WhatBecameOfASetupIsToldOnceTheDialogOpensAgain() => WithConnectAsync(async (connect, registry, store, _) =>
    {
        await connect.LoadOffersAsync();
        connect.Open(registry.Id);
        var signIn = connect.ConnectCommand.ExecuteAsync(null);
        connect.Close();
        await signIn;
        connect.Open(registry.Id);
        Assert.Equal((AgentStage.SignIn, ""), (connect.Stage, connect.Error));
        await connect.Methods[0].SignInCommand.ExecuteAsync(null);
        Assert.Equal(AgentStage.Ready, connect.Stage);
        connect.Close();

        (registry.Version, registry.Checksum) = ("1.1.0", new('0', 64));
        connect.Open(registry.Id);
        var update = connect.ConnectCommand.ExecuteAsync(null);
        connect.Close();
        await update;
        connect.Open(registry.Id);
        Assert.Equal((Loc.Get("AgentConnect_WrongChecksum"), "1.0.0"), (connect.Error, connect.Version));
        // It is told once.
        connect.Close();
        connect.Open(registry.Id);
        Assert.Equal("", connect.Error);
    });

    [SkippableFact]
    public Task ADownloadThatIsNotWhatItsMakerPublishedIsThrownAway() => WithConnectAsync(async (connect, registry, store, _) =>
    {
        registry.Checksum = new('0', 64);
        await connect.LoadOffersAsync();
        connect.Open(registry.Id);
        await connect.ConnectCommand.ExecuteAsync(null);
        Assert.Equal((Loc.Get("AgentConnect_WrongChecksum"), AgentStage.Offer), (connect.Error, connect.Stage));
        Assert.False(Directory.Exists(FolderOf(registry)));
        Assert.Empty(store.Data.Settings.Agents);

        connect.Open("needy");
        Skip.If(connect.Obstacle is null, "This computer has uv.");
        Assert.Equal((Loc.Get("AgentConnect_Needs", "Needy", "uv"), false), (connect.Obstacle, connect.CanConnect));
    });

    [SkippableFact]
    public Task ACommandOfTheUsersOwnIsConnectedOnlyIfItIsAnAgent() => WithConnectAsync(async (connect, _, store, agents) =>
    {
        async Task<string> TryAsync(string command)
        {
            connect.Open("own");
            (connect.OwnName, connect.OwnCommand) = ("Mine", command);
            await connect.ConnectCommand.ExecuteAsync(null);
            return connect.Error;
        }
        Assert.Equal(Loc.Get("AgentConnect_NotFound", "no-such-agent"), await TryAsync("no-such-agent --acp"));
        Assert.Equal(Loc.Get("AgentConnect_Unsupported"), await TryAsync($"\"{AcpPeer.Node}\" -e \"console.log('Hello')\""));
        Assert.Equal(AgentStage.Command, connect.Stage);
        var stopped = await TryAsync($"\"{AcpPeer.Node}\" --not-an-option");
        Assert.StartsWith(Loc.Get("AgentConnect_Stopped", "Mine"), stopped);
        Assert.Contains("--not-an-option", stopped);
        // As npx runs one that prints its error in red.
        var broken = Path.Combine(TestProfile.Root, "broken.cjs");
        await File.WriteAllTextAsync(broken, """console.error('\x1b[31mNo database\x1b[0m'); for (const n of [1,2,3,4]) console.error('npm notice '+n); process.exit(1)""");
        Assert.Equal($"{Loc.Get("AgentConnect_Stopped", "Mine")}\nNo database", await TryAsync($"\"{AcpPeer.Node}\" \"{broken}\""));
        Assert.Empty(store.Data.Settings.Agents);

        var script = Path.Combine(TestProfile.Root, "own agent.cjs");
        await File.WriteAllTextAsync(script, AcpPeer.Script);
        Assert.Equal("", await TryAsync($"\"{AcpPeer.Node}\" \"{script}\""));
        Assert.Equal((AgentStage.Ready, "Mine", null, Loc.Get("AgentConnect_SignedIn")), (connect.Stage, connect.Name, connect.Version, connect.AccountText));
        Assert.Equal(["flash", "pro"], Assert.Single(agents.Available).Models.Select(model => model.Id));
        Assert.Equal([script], Assert.Single(store.Data.Settings.Agents).Arguments);
        Assert.Equal($"{Path.GetFileName(AcpPeer.Node)} {script}", connect.Rows.Single(row => row.Name == "Mine").Caption);
    });

    [Theory]
    [InlineData("agent --acp", "agent", "--acp")]
    [InlineData("\"C:\\Program Files\\a b.exe\" 'two words' x\"y z\"", "C:\\Program Files\\a b.exe", "two words", "xy z")]
    [InlineData("  ")]
    public void ACommandLineIsTakenApartAsInATerminal(string line, params string[] parts) => Assert.Equal(parts, AgentConnectViewModel.SplitCommand(line));

    [SkippableFact]
    public Task TerminalSignInPassesLoginSettingsOnlyToTheTerminalAndChecksAFreshAgent() => WithConnectAsync(async (connect, _, store, _) =>
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Requires a directly launched terminal process, not a desktop terminal emulator.");
        var script = Path.Combine(TestProfile.Root, "terminal agent.cjs");
        await File.WriteAllTextAsync(script, """
            const fs = require('node:fs'), flag = __filename + '.ready';
            const login = process.env.ACP_INTERACTIVE_LOGIN;
            if (process.argv[2] === 'terminal login') {
              if (login !== 'only for login') process.exit(1);
              fs.writeFileSync(flag, 'ready');
              process.exit(0);
            }
            const ready = !login && fs.existsSync(flag);
            require('node:readline').createInterface({input:process.stdin}).on('line', line => {
              const {id,method} = JSON.parse(line);
              const result = method === 'initialize' ? {
                protocolVersion:1,agentCapabilities:{mcpCapabilities:{http:true},auth:{status:{}}},
                authMethods:[{id:'other',type:'terminal',name:'Other',args:[],env:{Path:'other'}},
                  {id:'terminal',type:'terminal',name:'Sign in',args:['terminal login'],env:{ACP_INTERACTIVE_LOGIN:'only for login'}}]
              } : method === 'auth/status' ? {state:ready?'authenticated':'unauthenticated'} : {sessionId:'test'};
              console.log(JSON.stringify({jsonrpc:'2.0',id,result}));
            });
            """);
        connect.Open("own");
        connect.OwnCommand = $"\"{AcpPeer.Node}\" \"{script}\"";
        await connect.ConnectCommand.ExecuteAsync(null);
        Assert.Equal(AgentStage.SignIn, connect.Stage);
        await Assert.Single(connect.Methods).SignInCommand.ExecuteAsync(null);
        Assert.Equal(("", AgentStage.Ready), (connect.Error, connect.Stage));
        Assert.Null(Assert.Single(store.Data.Settings.Agents).Environment);
    });

    [SkippableFact]
    public Task ReconnectingTheSameCommandRestoresItsChats() => WithConnectAsync(async (connect, _, store, agents) =>
    {
        var script = Path.Combine(TestProfile.Root, "reconnect agent.cjs");
        await File.WriteAllTextAsync(script, AcpPeer.Script);
        async Task AddAsync(string name, string arguments)
        {
            connect.Open("own");
            (connect.OwnName, connect.OwnCommand) = (name, $"\"{AcpPeer.Node}\" \"{script}\" {arguments}");
            await connect.ConnectCommand.ExecuteAsync(null);
            Assert.Equal(("", AgentStage.Ready), (connect.Error, connect.Stage));
        }

        await AddAsync("First", "\"one two\"");
        var owner = Assert.Single(agents.Available);
        var chat = new Chat { AgentRuntimeId = owner.Id, AgentSessionId = "original", LastModelUsed = owner.Selection("flash") };
        store.Data.Chats.Add(chat);
        await connect.RemoveCommand.ExecuteAsync(null);
        await AddAsync("Other arguments", "one two");
        Assert.Null(agents.ForChat(chat).Service);
        await AddAsync("Renamed", "'one two'");
        var restored = new AgentRuntimeRegistry(null, store.Data.Settings);
        Assert.Equal("Renamed", restored.ForChat(chat).Name);
        using var vm = new ChatViewModel(new VoiceInputService(), store, null, agentRuntimes: restored);
        await vm.LoadChatAsync(chat);
        vm.PromptText = "js{say(setup.method)}js";
        await vm.SendMessageCommand.ExecuteAsync(null);
        await WaitFor(() => !vm.IsBusy);
        Assert.Equal("session/resume", chat.Messages.Last().Content);
    });

    [Fact]
    public void ClaudesWindowsBuildIsFoundThoughTheRegistryLeavesItOut()
    {
        var offer = AgentCatalog.Read(JsonNode.Parse("""
            {"id":"claude-acp","name":"Claude Agent","version":"0.119.2","distribution":{"npx":{"package":"p@1"},"binary":{
              "darwin-x86_64":{"archive":"https://github.com/o/r/releases/download/v1/claude-agent-acp-darwin-x64.zip","cmd":"./claude-agent-acp","sha256":"1"},
              "darwin-aarch64":{"archive":"https://github.com/o/r/releases/download/v1/claude-agent-acp-darwin-arm64.zip","cmd":"./claude-agent-acp","sha256":"1"},
              "linux-x86_64":{"archive":"https://github.com/o/r/releases/download/v1/claude-agent-acp-linux-x64.tar.gz","cmd":"./claude-agent-acp","sha256":"1"},
              "linux-aarch64":{"archive":"https://github.com/o/r/releases/download/v1/claude-agent-acp-linux-arm64.tar.gz","cmd":"./claude-agent-acp","sha256":"1"}}}}
            """)!);
        Assert.Equal(("claude", "Claude"), (offer.Id, offer.Name));
        Assert.Contains(OperatingSystem.IsWindows() ? "windows-" : OperatingSystem.IsMacOS() ? "darwin-" : "linux-", offer.Package!.Archive!.AbsoluteUri);
        Assert.Equal(!OperatingSystem.IsWindows(), offer.Package.Checksum is not null);
    }
}
